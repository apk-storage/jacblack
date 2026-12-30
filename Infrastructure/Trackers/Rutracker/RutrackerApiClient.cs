using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.RegularExpressions;
using System.Xml.Linq;
using Newtonsoft.Json.Linq;

namespace JacBlack.Infrastructure.Trackers.Rutracker
{
    /// <summary>
    /// Разбор источников rutracker БЕЗ браузера (ADR 0008, Pavel Pikta 30.12.2026):
    ///   - keepers-API: дамп форума static/pvc/f/&lt;id&gt; — infohash, сиды, пиры,
    ///     размер и reg_time по topic_id; названия в нём НЕТ;
    ///   - Atom-фид feed.rutracker.cc/atom/f/&lt;id&gt;.atom — название и магнет
    ///     новых/изменённых тем, обновляется раз в ~6 минут.
    ///
    /// Здесь только РАЗБОР (чистые функции, тестируются на фикстурах). Сетевой слой
    /// и запись в базу — отдельно (воркеры Dump/Feed, инкремент-2). Поля дампа читаем
    /// ПО ИМЕНИ из блока "format", а не по позиции: порядок столбцов может смениться.
    /// </summary>
    public static class RutrackerApiClient
    {
        public const string DefaultApiHost = "https://api.rutracker.cc/v1";
        public const string DefaultFeedHost = "https://feed.rutracker.cc";

        public sealed class DumpTopic
        {
            public int TopicId;
            public int Status;
            public int Seeders;
            public int Leechers;
            public long RegTime;
            public long SizeBytes;
            public string InfoHash;
        }

        public sealed class FeedEntry
        {
            public int TopicId;
            public string ForumId;
            /// <summary>Сырое название как на форуме, вместе с хвостом размера [34.6 GB] и префиксом [Обновлено].</summary>
            public string Title;
            public string Magnet;
            public string InfoHash;
            public DateTime Updated;
        }

        #region Дамп форума (static/pvc/f/<id>)
        /// <summary>
        /// Разбирает дамп форума. Пустой список — если это не дамп (конверт ошибки
        /// {"error":...}, пустой ответ) или в нём нет "result"/"format".
        /// </summary>
        public static IReadOnlyList<DumpTopic> ParseForumDump(string json)
        {
            var list = new List<DumpTopic>();
            if (string.IsNullOrWhiteSpace(json))
                return list;

            JObject root;
            try { root = JObject.Parse(json); }
            catch { return list; }

            if (!(root["format"]?["topic_id"] is JArray fmt) || !(root["result"] is JObject result))
                return list; // конверт ошибки или пусто

            var idx = new Dictionary<string, int>();
            for (int i = 0; i < fmt.Count; i++)
                idx[fmt[i].ToString()] = i;

            int Col(string name) => idx.TryGetValue(name, out int i) ? i : -1;
            int cStatus = Col("tor_status"), cSid = Col("seeders"), cPir = Col("leechers"),
                cReg = Col("reg_time"), cSize = Col("tor_size_bytes"), cHash = Col("info_hash");

            foreach (var prop in result.Properties())
            {
                if (!(prop.Value is JArray row) || !int.TryParse(prop.Name, out int topicId))
                    continue;

                JToken At(int c) => (c >= 0 && c < row.Count) ? row[c] : null;
                int Int(int c) => (At(c)?.Type == JTokenType.Integer) ? At(c).Value<int>() : 0;
                long Long(int c) => (At(c)?.Type == JTokenType.Integer) ? At(c).Value<long>() : 0;

                list.Add(new DumpTopic
                {
                    TopicId = topicId,
                    Status = Int(cStatus),
                    Seeders = Int(cSid),
                    Leechers = Int(cPir),
                    RegTime = Long(cReg),
                    SizeBytes = Long(cSize),
                    InfoHash = At(cHash)?.Type == JTokenType.String ? At(cHash).ToString() : null
                });
            }

            return list;
        }
        #endregion

        #region Atom-фид
        static readonly XNamespace Atom = "http://www.w3.org/2005/Atom";
        static readonly Regex TopicIdRx = new Regex(@"viewtopic\.php\?t=(\d+)", RegexOptions.Compiled);
        static readonly Regex HashRx = new Regex(@"btih:([0-9a-fA-F]+)", RegexOptions.Compiled | RegexOptions.IgnoreCase);
        static readonly Regex ForumRx = new Regex(@"^f-(\d+)$", RegexOptions.Compiled);

        /// <summary>
        /// Разбирает Atom-фид в записи. Запись без магнета (обычная тема-обсуждение)
        /// возвращается с InfoHash/Magnet = null — отбор на стороне вызова. Названия
        /// сырые (с хвостом размера и возможным префиксом [Обновлено]).
        /// </summary>
        public static IReadOnlyList<FeedEntry> ParseAtomFeed(string xml)
        {
            var list = new List<FeedEntry>();
            if (string.IsNullOrWhiteSpace(xml))
                return list;

            XDocument doc;
            try { doc = XDocument.Parse(xml); }
            catch { return list; }

            foreach (var e in doc.Descendants(Atom + "entry"))
            {
                var entry = new FeedEntry { Title = (string)e.Element(Atom + "title") ?? "" };

                foreach (var link in e.Elements(Atom + "link"))
                {
                    string href = (string)link.Attribute("href") ?? "";
                    if (href.StartsWith("magnet:", StringComparison.OrdinalIgnoreCase))
                    {
                        entry.Magnet = href;
                        var hm = HashRx.Match(href);
                        if (hm.Success)
                            entry.InfoHash = hm.Groups[1].Value;
                    }
                    else if (entry.TopicId == 0)
                    {
                        var tm = TopicIdRx.Match(href);
                        if (tm.Success)
                            int.TryParse(tm.Groups[1].Value, out entry.TopicId);
                    }
                }

                foreach (var cat in e.Elements(Atom + "category"))
                {
                    var fm = ForumRx.Match((string)cat.Attribute("term") ?? "");
                    if (fm.Success) { entry.ForumId = fm.Groups[1].Value; break; }
                }

                if (DateTime.TryParse((string)e.Element(Atom + "updated"), CultureInfo.InvariantCulture,
                        DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var upd))
                    entry.Updated = upd;

                list.Add(entry);
            }

            return list;
        }
        #endregion
    }
}
