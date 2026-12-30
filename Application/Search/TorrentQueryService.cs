using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using JacBlack.Infrastructure.Persistence;
using JacBlack.Infrastructure.Tracks;
using JacBlack.Infrastructure.Utils;
using JacBlack.Models.Details;
using JacBlack.Models;
using Microsoft.Extensions.Caching.Memory;

namespace JacBlack.Application.Search
{
    public class TorrentQueryService : ITorrentQueryService
    {
        readonly ILiveSeeders _liveSeeders;
        readonly JacBlack.Application.Index.IFastDbIndex _fastDbIndex;
        readonly ClosedTrackerSeeders _closedTrackers;

        public TorrentQueryService(
            ILiveSeeders liveSeeders,
            JacBlack.Application.Index.IFastDbIndex fastDbIndex,
            Infrastructure.Trackers.Toloka.TolokaSyncService toloka = null,
            Infrastructure.Trackers.Bitru.BitruApiSyncService bitru = null)
        {
            _liveSeeders = liveSeeders;
            _fastDbIndex = fastDbIndex;
            _closedTrackers = new ClosedTrackerSeeders(toloka, bitru);
        }

        /// <summary>
        /// Ключи базы, у которых одна из половин точно равна искомому имени.
        ///
        /// Индекс FastDb хранит обе половины ключа отдельно, поэтому здесь
        /// достаточно двух обращений по словарю вместо обхода всех ключей.
        /// Если индекс почему-то пуст — откатываемся на обход, но уже с
        /// побайтовым сравнением и без лишних строк на каждый ключ.
        /// </summary>
        IEnumerable<string> ExactKeys(string search, string altsearch)
        {
            var index = _fastDbIndex?.Get();

            if (index != null && index.Count > 0)
            {
                var seen = new HashSet<string>(StringComparer.Ordinal);

                foreach (string name in new[] { search, altsearch })
                {
                    if (string.IsNullOrEmpty(name) || !index.TryGetValue(name, out var keys))
                        continue;

                    foreach (string key in keys)
                    {
                        if (seen.Add(key))
                            yield return key;
                    }
                }

                yield break;
            }

            string prefix = search == null ? null : search + ":";
            string suffix = search == null ? null : ":" + search;

            foreach (var item in FileDB.masterDb)
            {
                bool hit =
                    (prefix != null && (item.Key.StartsWith(prefix, StringComparison.Ordinal) ||
                                        item.Key.EndsWith(suffix, StringComparison.Ordinal))) ||
                    (altsearch != null && item.Key.Contains(altsearch, StringComparison.Ordinal));

                if (hit)
                    yield return item.Key;
            }
        }

        public async Task<object> QueryTorrentsAsync(string search, string altname, bool exact, string type, string sort, string tracker, string voice, string videotype, long relased, long quality, long season, IMemoryCache memoryCache)
        {
            #region search kp/imdb
            (search, altname) = await TitleResolver.ResolveAsync(search, altname, memoryCache);
            #endregion

            // Если второе название не прислали, подставляем его из словаря.
            // Индекс ищет подстроку по склейке «имя : оригинальное имя»: у
            // русских трекеров там оба языка, а у yts, eztv и piratebay оба
            // поля английские — запрос «Веном» с ними не совпадёт физически.
            // Замер 31.07.2026: «Веном» — 196 раздач и ни одной от yts,
            // «Venom» — 213, из них 35 от yts.
            if (string.IsNullOrWhiteSpace(altname))
            {
                var counterparts = ImdbIndex.Counterparts(search);
                if (counterparts.Count > 0)
                    altname = counterparts[0];
            }

            #region Выборка
            var torrents = new Dictionary<string, TorrentDetails>();

            #region AddTorrents
            void AddTorrents(TorrentDetails t)
            {
                if (AppInit.conf.synctrackers != null && !AppInit.conf.synctrackers.Contains(t.trackerName))
                    return;

                if (AppInit.conf.disable_trackers != null && AppInit.conf.disable_trackers.Contains(t.trackerName))
                    return;

                if (torrents.TryGetValue(t.url, out TorrentDetails val))
                {
                    if (t.updateTime > val.updateTime)
                        torrents[t.url] = t;
                }
                else
                {
                    torrents.TryAdd(t.url, t);
                }
            }
            #endregion

            if (string.IsNullOrWhiteSpace(search) || search.Length == 1)
                return (torrents);

            string _s = StringConvert.SearchName(search);
            string _altsearch = StringConvert.SearchName(altname);

            if (string.IsNullOrEmpty(_s) && string.IsNullOrEmpty(_altsearch))
                return (torrents);

            if (exact)
            {
                #region Точный поиск
                // Ключ базы это «имя:оригинальноеимя», и индекс FastDb как раз
                // хранит обе половины отдельно. Раньше здесь шёл перебор всех
                // 296 тысяч ключей, причём внутри проверки на КАЖДЫЙ ключ
                // строились две новые строки ($"{_s}:") и сравнение шло с учётом
                // культуры. Замер 29.07.2026: пустой точный запрос занимал
                // 1401 мс против 184 мс у нечёткого. Теперь это выборка по
                // индексу — сразу нужные ключи, без обхода.
                foreach (string key in ExactKeys(_s, _altsearch))
                {
                    foreach (var t in FileDB.OpenRead(key, true).Values)
                    {
                        if (t.types == null)
                            continue;

                        if (string.IsNullOrWhiteSpace(type) || t.types.Contains(type))
                        {
                            string _n = t._sn ?? StringConvert.SearchName(t.name);
                            string _o = t._so ?? StringConvert.SearchName(t.originalname);

                            if (_n == _s || _o == _s || (_altsearch != null && (_n == _altsearch || _o == _altsearch)))
                                AddTorrents(t);
                        }
                    }

                }
                #endregion
            }
            else
            {
                #region Поиск по совпадению ключа в имени
                // Здесь обход неизбежен: ищем подстроку, а индекс хранит целые
                // половины ключа. Но сравнение — побайтовое: по умолчанию
                // Contains у строк учитывает культуру и работает заметно дольше.
                //
                // Перебираем ГОТОВЫЙ массив ключей (FastDbIndex собирает его
                // вместе с индексом), а не ConcurrentDictionary через LINQ:
                // массив строк перебирается в разы дешевле. Поведение то же —
                // та же подстрока Ordinal, тот же Take, та же проверка границы
                // слова ниже. Массив ещё не собран (ранний запрос на старте) —
                // откатываемся на ключи базы.
                //
                // shortcut: массив — СНИМОК с последней пересборки индекса (раз
                // в 10 мин), поэтому раздача, добавленная за эти минуты, попадёт
                // в нечёткий поиск после ближайшей пересборки. Точный поиск выше
                // работает с тем же снимком (_fastDbIndex.Get()), так что это не
                // новая задержка, а выравнивание с ним. Снять — когда появится
                // индекс по словам и перебор уйдёт совсем.
                // Триграммный префильтр: вместо перебора всех ~900k ключей берём
                // надмножество-кандидаты по редкой триграмме иглы. Проверка
                // Contains ниже остаётся — семантика та же подстрока. null значит
                // «префильтр неприменим» (индекс не построен или игла короче трёх)
                // — тогда честный полный перебор, как раньше.
                IReadOnlyList<string> candidates = _fastDbIndex?.SubstringCandidates(_s, _altsearch);
                IEnumerable<string> keysSource;
                if (candidates != null)
                {
                    keysSource = candidates;
                }
                else
                {
                    string[] keysSnapshot = _fastDbIndex?.Keys();
                    keysSource = keysSnapshot != null && keysSnapshot.Length > 0
                        ? (IEnumerable<string>)keysSnapshot
                        : FileDB.masterDb.Keys;
                }

                var mdb = keysSource.Where(k =>
                    (_s != null && k.Contains(_s, StringComparison.Ordinal)) ||
                    (_altsearch != null && k.Contains(_altsearch, StringComparison.Ordinal)));
                if (!AppInit.conf.evercache.enable || AppInit.conf.evercache.validHour > 0)
                    mdb = mdb.Take(AppInit.conf.maxreadfile);

                foreach (var key in mdb)
                {
                    foreach (var t in FileDB.OpenRead(key, true).Values)
                    {
                        if (t.types == null)
                            continue;

                        if (!string.IsNullOrWhiteSpace(type) && !t.types.Contains(type))
                            continue;

                        // Ключ шарда отобрал кандидатов подстрокой, но пробелов
                        // в нём нет — потому «Веном» и попадал внутрь
                        // «Стиве|ном|Хокингом». Здесь исходные названия под
                        // рукой, и совпадение проверяется по границе слова.
                        if (!TitleMatch.Matches(t.name, t.originalname, _s, _altsearch))
                            continue;

                        AddTorrents(t);
                    }

                }
                #endregion
            }

            if (torrents.Count == 0)
                return (torrents);

            // Одна и та же тема трекера может лежать под двумя доменами —
            // адрес это ключ записи, а домены меняются. Для человека это
            // просто повтор в списке.
            var deduped = DuplicateFilter.RemoveSameTrackerDuplicates(torrents.Values, t => t);

            // Сиды из базы могут быть годовалой давности. Опрашиваем трекеры
            // и подменяем на живые — раньше это делалось только для выдачи
            // индексаторов, а Лампа ходит сюда.
            // Набор проверенных живым опросом url: без него seedersLive ниже видел
            // бы только проверку закрытых трекеров, и всё, что подтвердил анонс,
            // показывалось бы серым (замер 04.08.2026: 158 из 493 при живом опросе,
            // отвечающем про все за десятые доли секунды).
            var liveVerified = new HashSet<string>(System.StringComparer.OrdinalIgnoreCase);
            if (_liveSeeders != null)
                deduped = await _liveSeeders.ApplyAsync(deduped, liveVerified);

            // Закрытые трекеры анонсом не опрашиваются, у них свои пути —
            // общий слой знает какие. До 02.08.2026 он висел только на выдаче
            // индексаторов, и сайт из-за этого показывал числа из базы:
            // удалённая раздача «Кода 8» стояла у него первой строкой с 96
            // раздающими, когда в Лампе она уже была исправлена.
            var targets = deduped
                .Select(t => new SeedTarget
                {
                    Key = t.url,
                    Tracker = t.trackerName,
                    Urls = t.url,
                    Apply = (sid, pir) => { t.sid = sid; t.pir = pir; }
                })
                .ToList();

            // Оригинальное название берём из самих найденных записей, а не
            // только из словаря. Сайт шлёт одну строку запроса, и словарь на
            // неё отвечает не всегда — из-за этого на сайте проверенными были
            // 39% раздач против 89–97% в Лампе, которая присылает оба названия.
            // А в выдаче оригинал лежит прямо в записях: берём самый частый.
            string dominantOriginal = altname;
            if (string.IsNullOrWhiteSpace(dominantOriginal))
            {
                dominantOriginal = deduped
                    .Where(t => !string.IsNullOrWhiteSpace(t.originalname))
                    .GroupBy(t => t.originalname, StringComparer.OrdinalIgnoreCase)
                    .OrderByDescending(g => g.Count())
                    .Select(g => g.Key)
                    .FirstOrDefault();
            }

            var verified = await _closedTrackers.ApplyAsync(targets, dominantOriginal, search);

            // Раздачи, которых на трекере уже нет, не показываем: скачать их
            // нельзя, а число сидов у них — прошлогодний снимок.
            IEnumerable<TorrentDetails> query = deduped
                .Where(t => !ClosedTrackerSeeders.IsDead(t.trackerName, t.url));

            // Сортировка перенесена ниже, за склейку копий: до неё порядок
            // относился бы к отдельным копиям одного файла, а человеку нужен
            // порядок файлов. Правило «проверенные числа выше непроверенных»
            // сохранено — непроверенное это снимок неизвестной давности, и
            // прошлогодние 96 раздающих не должны стоять над сегодняшними 44.

            if (!string.IsNullOrWhiteSpace(tracker))
                query = query.Where(i => i.trackerName == tracker);

            if (relased > 0)
                query = query.Where(i => i.relased == relased);

            if (quality > 0)
                query = query.Where(i => i.quality == quality);

            if (!string.IsNullOrWhiteSpace(videotype))
                query = query.Where(i => i.videotype == videotype);

            if (!string.IsNullOrWhiteSpace(voice))
                query = query.Where(i => i.voices.Contains(voice));

            if (season > 0)
                query = query.Where(i => i.seasons.Contains((int)season));
            #endregion

            // Копии одного файла на разных трекерах — в одну строку.
            //
            // Склейка идёт ПОСЛЕ фильтров: у склеенной записи имя трекера
            // составное («rutracker, kinozal»), и фильтр по трекеру перестал
            // бы совпадать. И ПОСЛЕ живого опроса — иначе максимум считался
            // бы по снимкам из базы, а не по свежим числам.
            //
            // Сортировка ниже пересобирается заново: до склейки её порядок
            // относился к отдельным копиям, а после — к файлам.
            var mergedItems = DuplicateFilter.MergeAcrossTrackers(query);

            // Проверенным считаем файл, у которого проверена ХОТЬ ОДНА копия:
            // раздающих мы показываем по ней же, максимумом.
            bool Проверен(DuplicateFilter.Merged m) =>
                m.Sources.Any(u => verified.Contains(u) || liveVerified.Contains(u));

            IEnumerable<DuplicateFilter.Merged> merged = mergedItems;

            merged = (sort ?? string.Empty) switch
            {
                "sid" => merged.OrderByDescending(Проверен).ThenByDescending(m => m.Item.sid),
                "pir" => merged.OrderByDescending(m => m.Item.pir),
                "size" => merged.OrderByDescending(m => m.Item.size),
                "create" => merged.OrderByDescending(m => m.Item.createTime),
                "update" => merged.OrderByDescending(m => m.Item.updateTime),
                _ => merged
            };

            var sourcesOf = mergedItems.ToDictionary(m => m.Item, m => m.Sources);

            return (merged.Select(m => m.Item).Take(2_000).Select(i => new
            {
                tracker = i.trackerName,
                url = i.url != null && i.url.StartsWith("http") ? TrackerUrlHygiene.Canonical(i.url) : null,
                i.title,
                i.size,
                i.sizeName,
                i.createTime,
                i.updateTime,
                i.sid,
                i.pir,
                magnet = MagnetHygiene.Clean(i.magnet),
                i.name,
                i.originalname,
                i.relased,
                i.videotype,
                // Dolby Vision отдельным полем: videotype знает только «sdr» и
                // «hdr», и DV-раздача в нём неотличима от обычной — хотя именно
                // от профиля зависит, покажет ли устройство верные цвета.
                // Выводим из заголовка, а не храним: признак нужен и старым
                // записям, а считается он за микросекунды.
                dv = Infrastructure.Parsing.DolbyVisionTag.Value(i.title),
                i.quality,
                i.voices,
                i.seasons,
                i.types,
                // Сводку дорожек считаем здесь, а не на стороне интерфейса:
                // разбор кодека из заголовка — та же логика, что в выдаче
                // Jackett, и вторая её копия на TypeScript неминуемо разошлась
                // бы с этой. Расхождения между копиями одной логики у нас уже
                // оборачивались потерянными записями.
                media = MediaSummary(i.ffprobe, i.title),
                i.imdb,
                // Проверено ли число раздающих прямо сейчас — живым опросом
                // либо свежим обходом. Ложь означает снимок из базы, который
                // может быть сделан хоть полгода назад.
                //
                // У склеенной записи достаточно одной проверенной копии:
                // именно её число мы и показываем, максимумом.
                seedersLive = sourcesOf[i].Any(u => verified.Contains(u) || liveVerified.Contains(u))
                    || Infrastructure.Indexers.SeedersFreshness.IsFresh(i.updateTime),
                // Трекер не сообщает числа вовсе: у lostfilm счётчиков нет,
                // и единица в записи проставлена разбором, а не данными.
                // У склейки берём по всем копиям: если хоть один трекер числа
                // публикует, показанное число настоящее.
                seedersUnknown = sourcesOf[i].Count == 1
                    && Infrastructure.Indexers.SeedersFreshness.TrackerHidesSeeders(i.trackerName),
                // Адреса всех копий этого файла. Раньше сайт показывал каждую
                // отдельной строкой (по «Дому дракона» 289 строк на 149
                // файлов), теперь копии свёрнуты, а ссылки остались — можно
                // выбрать трекер, с которого качать.
                sources = sourcesOf[i].Count > 1
                    ? sourcesOf[i].Select(u => u != null && u.StartsWith("http") ? TrackerUrlHygiene.Canonical(u) : u).ToList()
                    : null
            }));
        }
        /// <summary>Пустую сводку не отдаём: пустые плашки на карточке лишние.</summary>
        static Infrastructure.Parsing.MediaTracks.Summary MediaSummary(System.Collections.Generic.List<JacBlack.Models.Tracks.ffStream> ffprobe, string title)
        {
            var summary = Infrastructure.Parsing.MediaTracks.Build(ffprobe, title);
            return summary.IsEmpty ? null : summary;
        }

        public object QueryQualitys(string name, string originalname, string type, int page = 1, int take = 1000)
        {
            string _s = StringConvert.SearchName(name);
            string _so = StringConvert.SearchName(originalname);

            if (string.IsNullOrEmpty(_s) && string.IsNullOrEmpty(_so))
                return (new Dictionary<string, Dictionary<int, Models.TorrentQuality>>());

            var torrents = new Dictionary<string, Dictionary<int, Models.TorrentQuality>>();

            #region AddTorrents
            void AddTorrents(TorrentDetails t)
            {
                if (t?.types == null || t.types.Contains("sport") || t.relased == 0)
                    return;

                if (!string.IsNullOrEmpty(type) && !t.types.Contains(type))
                    return;

                string key = $"{StringConvert.SearchName(t.name)}:{StringConvert.SearchName(t.originalname)}";

                HashSet<string> langs;
                if (t.ffprobe != null || !AppInit.conf.tracks)
                    langs = TracksDB.Languages(t, t.ffprobe);
                else
                {
                    var streams = TracksDB.Get(t.magnet, t.types);
                    langs = TracksDB.Languages(t, streams ?? t.ffprobe);
                }

                var model = new Models.TorrentQuality()
                {
                    types = t.types.ToHashSet(),
                    createTime = t.createTime,
                    updateTime = t.updateTime,
                    languages = langs ?? new HashSet<string>(),
                    qualitys = new HashSet<int>() { t.quality }
                };

                if (torrents.TryGetValue(key, out Dictionary<int, Models.TorrentQuality> val))
                {
                    if (val.TryGetValue(t.relased, out Models.TorrentQuality _md))
                    {
                        if (langs != null)
                        {
                            foreach (var item in langs)
                                _md.languages.Add(item);
                        }

                        if (t.types != null)
                        {
                            foreach (var item in t.types)
                                _md.types.Add(item);
                        }

                        _md.qualitys.Add(t.quality);

                        if (_md.createTime > t.createTime)
                            _md.createTime = t.createTime;

                        if (t.updateTime > _md.updateTime)
                            _md.updateTime = t.updateTime;

                        val[t.relased] = _md;
                    }
                    else
                    {
                        val.TryAdd(t.relased, model);
                    }

                    torrents[key] = val;
                }
                else
                {
                    torrents.TryAdd(key, new Dictionary<int, Models.TorrentQuality>() { [t.relased] = model });
                }
            }
            #endregion

            IEnumerable<KeyValuePair<string, MasterDbShard>> mdb = FileDB.masterDb;

            if (!string.IsNullOrEmpty(_s) && !string.IsNullOrEmpty(_so))
            {
                mdb = mdb.Where(i => i.Key.Contains(_s) || i.Key.Contains(_so));
            }
            else if (!string.IsNullOrEmpty(_s))
            {
                mdb = mdb.Where(i => i.Key.Contains(_s));
            }
            else if (!string.IsNullOrEmpty(_so))
            {
                mdb = mdb.Where(i => i.Key.Contains(_so));
            }

            mdb = mdb.OrderByDescending(i => i.Value.updateTime);

            if (!AppInit.conf.evercache.enable || AppInit.conf.evercache.validHour > 0)
                mdb = mdb.Take(AppInit.conf.maxreadfile);

            var mdbList = mdb.ToList();

            foreach (var val in mdbList)
            {
                foreach (var t in FileDB.OpenRead(val.Key, true).Values)
                    AddTorrents(t);
            }

            if (take == -1)
                return (torrents);
            var orderedTorrents = torrents.OrderByDescending(kvp =>
                kvp.Value.Values.Max(v => v.updateTime)).ToList();

            int skip = (page - 1) * take;
            if (skip < 0) skip = 0;

            var paginated = orderedTorrents.Skip(skip).Take(take);
            var result = paginated.ToDictionary(kvp => kvp.Key, kvp => kvp.Value);

            return (result);
        }
    }
}
