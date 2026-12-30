using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using JacBlack.Infrastructure.Networking;
using JacBlack.Infrastructure.Parsing;

namespace JacBlack.Infrastructure.Trackers.Rutracker
{
    /// <summary>
    /// Сиды rutracker БЕЗ браузера — из дампов keepers-API (ADR 0008). Нужен, чтобы при
    /// `source=feed` снять rutracker с паузы (disable_trackers) и вернуть его в поиск:
    /// живые сиды иначе берутся поиском под входом ЧЕРЕЗ БРАУЗЕР
    /// (<see cref="RutrackerSearchSeeders"/>), а он за CF-челленджем и сейчас не решается.
    ///
    /// Дамп форума `static/pvc/f/&lt;id&gt;` отдаёт seeders/leechers по topic_id без логина и
    /// без clearance. Здесь собираем общую карту `topic_id → (сиды, пиры)` по нашим форумам
    /// и держим её в памяти; путь сидов смотрит в неё по topicId раздачи.
    /// </summary>
    public static class RutrackerDumpSeeds
    {
        static volatile Dictionary<int, (int sid, int pir)> _map = new Dictionary<int, (int, int)>();
        static DateTime _at = DateTime.MinValue;
        static readonly SemaphoreSlim _lock = new SemaphoreSlim(1, 1);

        // Кэш разобранных дампов по форуму + их ETag. Дамп меняется медленно, поэтому
        // шлём условный запрос (If-None-Match): на 304 переиспользуем разобранное, не
        // качая и не разбирая мегабайты заново. Разбор 227 дампов — главная цена обновления.
        static readonly Dictionary<string, (string etag, IReadOnlyList<RutrackerApiClient.DumpTopic> topics)> _forumCache
            = new Dictionary<string, (string, IReadOnlyList<RutrackerApiClient.DumpTopic>)>();

        /// <summary>Сколько минут считать карту свежей (дамп keepers обновляется не быстро).</summary>
        const int FreshMinutes = 60;

        public static int Count => _map.Count;
        public static DateTime UpdatedAt => _at;

        public static bool TryGet(int topicId, out (int sid, int pir) v) => _map.TryGetValue(topicId, out v);

        /// <summary>
        /// Чистая сборка карты из разобранных дампов: последний дамп по теме побеждает.
        /// Вынесено отдельно, чтобы тестировать без сети.
        /// </summary>
        public static Dictionary<int, (int sid, int pir)> BuildMap(IEnumerable<IReadOnlyList<RutrackerApiClient.DumpTopic>> dumps)
        {
            var m = new Dictionary<int, (int, int)>();
            foreach (var dump in dumps)
                if (dump != null)
                    foreach (var t in dump)
                        m[t.TopicId] = (t.Seeders, t.Leechers);
            return m;
        }

        /// <summary>
        /// Докачивает дампы наших форумов и пересобирает карту, но не чаще раза в час.
        /// Пустой результат карту не затирает (сеть могла лечь).
        /// </summary>
        public static async Task<string> RefreshAsync()
        {
            if (_map.Count > 0 && DateTime.UtcNow - _at < TimeSpan.FromMinutes(FreshMinutes))
                return $"дамп-сиды свежи: тем {_map.Count}";

            if (!await _lock.WaitAsync(0))
                return "дамп-сиды уже обновляются";

            try
            {
                string host = string.IsNullOrWhiteSpace(AppInit.conf.Rutracker.apiHost)
                    ? RutrackerApiClient.DefaultApiHost
                    : AppInit.conf.Rutracker.apiHost.TrimEnd('/');

                var dumps = new List<IReadOnlyList<RutrackerApiClient.DumpTopic>>();
                int fetched = 0, unchanged = 0;

                foreach (string f in RutrackerCategories.Ids)
                {
                    bool cached = _forumCache.TryGetValue(f, out var prev);
                    var headers = cached && !string.IsNullOrEmpty(prev.etag)
                        ? new List<(string name, string val)> { ("If-None-Match", prev.etag) }
                        : null;

                    var (content, resp) = await HttpClient.BaseGetAsync(
                        $"{host}/static/pvc/f/{f}", addHeaders: headers, useproxy: AppInit.conf.Rutracker.useproxy);

                    if (resp != null && resp.StatusCode == System.Net.HttpStatusCode.NotModified && cached)
                    {
                        dumps.Add(prev.topics);           // не изменилось — своё
                        unchanged++;
                    }
                    else if (!string.IsNullOrWhiteSpace(content))
                    {
                        var topics = RutrackerApiClient.ParseForumDump(content);
                        // .ToString() сохраняет слабый префикс W/ и кавычки — сервер шлёт weak ETag
                        // (W/"..."), а .Tag его теряет и 304 бы не сработал.
                        _forumCache[f] = (resp?.Headers?.ETag?.ToString(), topics);
                        dumps.Add(topics);
                        fetched++;
                    }
                    else if (cached)
                    {
                        dumps.Add(prev.topics);           // сеть не дала — остаёмся на прежнем
                    }
                }

                var nm = BuildMap(dumps);
                if (nm.Count > 0)
                {
                    _map = nm;
                    _at = DateTime.UtcNow;
                }

                ParserLog.Write("rutracker", $"дамп-сиды: форумов {dumps.Count} (новых {fetched}, без изменений {unchanged}), тем {_map.Count}");
                return $"дамп-сиды: тем {_map.Count} (новых {fetched}, без изм {unchanged})";
            }
            finally
            {
                _lock.Release();
            }
        }
    }
}
