using System;
using JacBlack.Infrastructure.Logging;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using JacBlack.Infrastructure.Persistence;
using JacBlack.Infrastructure.Networking;
using JacBlack.Infrastructure.Parsing;
using JacBlack.Models.Details;
using JacBlack.Models.tParse;
using Microsoft.Extensions.Caching.Memory;
using Newtonsoft.Json;
using IO = System.IO;

namespace JacBlack.Infrastructure.Trackers.Rutracker
{
    public class RutrackerSyncService
    {
        const string TrackerName = "rutracker";

        readonly IMemoryCache _memoryCache;

        static Dictionary<string, List<TaskParse>> taskParse = new Dictionary<string, List<TaskParse>>();

        static string Cookie;

        static readonly TrackerParseLock _parseLock = new TrackerParseLock();
        static readonly TrackerWorkFlag _parseAllTaskWork = new TrackerWorkFlag();
        static readonly TrackerLatestParseLock _parseLatestLock = new TrackerLatestParseLock();

        static RutrackerSyncService()
        {
            if (IO.File.Exists("Data/temp/rutracker_taskParse.json"))
                taskParse = JsonConvert.DeserializeObject<Dictionary<string, List<TaskParse>>>(IO.File.ReadAllText("Data/temp/rutracker_taskParse.json"));
        }

        public RutrackerSyncService(IMemoryCache memoryCache)
        {
            _memoryCache = memoryCache;
        }

        async ValueTask<bool> TakeLogin()
        {
            string authKey = "rutracker:TakeLogin()";
            if (_memoryCache.TryGetValue(authKey, out _))
                return false;

            _memoryCache.Set(authKey, 0, TimeSpan.FromMinutes(2));

            try
            {
                var clientHandler = new System.Net.Http.HttpClientHandler()
                {
                    AllowAutoRedirect = false
                };

                clientHandler.ServerCertificateCustomValidationCallback += (sender, cert, chain, sslPolicyErrors) => true;
                using (var client = new System.Net.Http.HttpClient(clientHandler))
                {
                    client.Timeout = TimeSpan.FromSeconds(10);
                    client.MaxResponseContentBufferSize = 2000000; // 2MB
                    client.DefaultRequestHeaders.Add("user-agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/75.0.3770.100 Safari/537.36");

                    var postParams = new Dictionary<string, string>
                    {
                        { "login_username", AppInit.conf.Rutracker.login.u },
                        { "login_password", AppInit.conf.Rutracker.login.p },
                        { "login", "Вход" }
                    };

                    using (var postContent = new System.Net.Http.FormUrlEncodedContent(postParams))
                    {
                        using (var response = await client.PostAsync($"{AppInit.conf.Rutracker.host}/forum/login.php", postContent))
                        {
                            if (response.Headers.TryGetValues("Set-Cookie", out var cook))
                            {
                                string session = null;
                                foreach (string line in cook)
                                {
                                    if (string.IsNullOrWhiteSpace(line))
                                        continue;

                                    if (line.Contains("bb_session="))
                                        session = new Regex("bb_session=([^;]+)(;|$)").Match(line).Groups[1].Value;
                                }

                                if (!string.IsNullOrWhiteSpace(session))
                                {
                                    Cookie = $"bb_ssl=1; bb_session={session};";
                                    return true;
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                // Вход не удался — обход пойдёт гостем и не увидит закрытые
                // разделы. Раньше это выглядело как обычная работа.
                JacBlackLog.Swallowed(JacBlackLogCategories.Parser, "rutracker: вход не выполнен", ex);
            }

            return false;
        }

        public async Task<string> ParseAsync(int page)
        {
            if (FeedMode) return await FeedLatestAsync();

            return await TrackerSyncHelpers.RunParseAsync(TrackerName, _parseLock, checkDisabled: false, async () =>
            {
                string log = "";

                try
                {
                    var sw = Stopwatch.StartNew();
                    string baseUrl = $"{AppInit.conf.Rutracker.rqHost()}/forum/viewforum.php";
                    ParserLog.Write(TrackerName, $"Starting parse page={page}, base: {baseUrl}");
                    foreach (string cat in RutrackerCategories.QuickParseIds)
                    {
                        string pageUrl = page == 0 ? $"{baseUrl}?f={cat}" : $"{baseUrl}?f={cat}&start={page * 50}";
                        ParserLog.Write(TrackerName, $"Category {cat}: {pageUrl}");
                        bool result = await parsePage(cat, page);
                        log += $"{cat} - {page} - {result}\n";
                    }
                    ParserLog.Write(TrackerName, $"Parse completed successfully (took {sw.Elapsed.TotalSeconds:F1}s)");
                }
                catch (Exception ex)
                {
                    ParserLog.Write(TrackerName, $"Error: {ex.Message}");
                }

                return string.IsNullOrWhiteSpace(log) ? "ok" : log;
            });
        }

        public async Task<string> UpdateTasksParseAsync()
        {
            if (FeedMode) return "feed: очередь страниц не нужна";

            foreach (string cat in RutrackerCategories.Ids)
            {
                try
                {
                    // Получаем html
                    string html = await HttpClient.Get($"{AppInit.conf.Rutracker.rqHost()}/forum/viewforum.php?f={cat}", useproxy: AppInit.conf.Rutracker.useproxy);
                    if (html == null)
                        continue;

                    // Максимальное количиство страниц
                    int.TryParse(Regex.Match(html, "Страница <b>1</b> из <b>([0-9]+)</b>").Groups[1].Value, out int maxpages);

                    if (maxpages > 0)
                    {
                        // Загружаем список страниц в список задач
                        for (int page = 0; page <= maxpages; page++)
                        {
                            if (!taskParse.ContainsKey(cat))
                                taskParse.Add(cat, new List<TaskParse>());

                            var val = taskParse[cat];
                            if (val.FirstOrDefault(i => i.page == page) == null)
                                val.Add(new TaskParse(page));
                        }
                    }
                    else
                    {
                        if (!taskParse.ContainsKey(cat))
                            taskParse.Add(cat, new List<TaskParse>());

                        var val = taskParse[cat];
                        if (val.FirstOrDefault(i => i.page == 1) == null)
                            val.Add(new TaskParse(1));
                    }
                }
                catch (Exception ex)
                {
                    // Категория не попала в очередь обхода: раздачи из неё
                    // просто не будут собраны, и заметить это было бы нечем.
                    JacBlackLog.Swallowed(JacBlackLogCategories.Parser, $"rutracker: очередь для категории {cat} не построена", ex);
                }
            }

            IO.File.WriteAllText("Data/temp/rutracker_taskParse.json", JsonConvert.SerializeObject(taskParse));
            return "ok";
        }

        /// <summary>Записывает очередь на диск: без этого ход обхода теряется при перезапуске.</summary>
        static void SaveTaskParse()
            => IO.File.WriteAllText("Data/temp/rutracker_taskParse.json", JsonConvert.SerializeObject(taskParse));

        public async Task<string> ParseAllTaskAsync()
        {
            if (FeedMode) return await FeedLatestAsync();

            return await TrackerSyncHelpers.RunParseAllTaskAsync(TrackerName, _parseAllTaskWork, checkDisabled: false, async () =>
            {
                var progress = new TrackerQueueProgress(TrackerName, SaveTaskParse,
                    taskParse.Sum(i => i.Value.Count));

                foreach (var task in taskParse.ToArray())
                {
                    foreach (var val in task.Value.ToArray())
                    {
                        // У остальных трекеров разобранная сегодня страница
                        // пропускается, а здесь этой проверки не было — обход
                        // ходил бы по кругу за одно и то же.
                        if (DateTime.Today == val.updateTime)
                            continue;

                        await Task.Delay(AppInit.conf.Rutracker.parseDelay);

                        bool res = await parsePage(task.Key, val.page);
                        if (res)
                            val.updateTime = DateTime.Today;

                        progress.PageDone(res, async () =>
                        {
                            await Task.Delay(AppInit.conf.Rutracker.parseDelay);

                            bool again = await parsePage(task.Key, val.page);
                            if (again)
                                val.updateTime = DateTime.Today;

                            return again;
                        });
                    }
                }

                await progress.RetryFailedAsync();
                progress.Finish();
            });
        }

        public async Task<string> ParseLatestAsync(int pages = 5)
        {
            if (FeedMode) return await FeedLatestAsync();

            return await TrackerSyncHelpers.RunParseLatestAsync(TrackerName, _parseLatestLock, checkDisabled: false, async () =>
            {
                var log = new StringBuilder();

                try
                {
                    var sw = Stopwatch.StartNew();
                    ParserLog.Write(TrackerName, $"Starting ParseLatest pages={pages}");

                    foreach (var task in taskParse.ToArray())
                    {
                        var pagesToParse = task.Value.OrderBy(x => x.page).Take(pages).ToArray();

                        foreach (var val in pagesToParse)
                        {
                            await Task.Delay(AppInit.conf.Rutracker.parseDelay);

                            bool res = await parsePage(task.Key, val.page);
                            if (res)
                            {
                                val.updateTime = DateTime.Today;
                                log.AppendLine($"{task.Key} - {val.page}");
                            }
                        }
                    }

                    ParserLog.Write(TrackerName, $"ParseLatest completed successfully (took {sw.Elapsed.TotalSeconds:F1}s)");
                }
                catch (Exception ex)
                {
                    ParserLog.Write(TrackerName, $"ParseLatest Error: {ex.Message}");
                }

                return log.ToString();
            });
        }

        /// <summary>source=feed: открываем новые раздачи из Atom-фида без браузера (ADR 0008).</summary>
        static bool FeedMode => string.Equals(AppInit.conf.Rutracker.source, "feed", StringComparison.OrdinalIgnoreCase);

        /// <summary>
        /// Забирает глобальный Atom-фид rutracker (f/0 — 150 новейших по всему трекеру,
        /// одна лёгкая выборка), оставляет раздачи наших форумов с магнетом и пишет в базу.
        /// Заменяет рекуррентный браузерный обход «свежего»: магнет и название уже в фиде,
        /// страницу темы тянуть не нужно. Полноту истории фид не даёт — начальный сбор
        /// остаётся html-обходом (см. ADR, инкремент-3).
        /// </summary>
        async Task<string> FeedLatestAsync()
        {
            string host = string.IsNullOrWhiteSpace(AppInit.conf.Rutracker.feedHost)
                ? RutrackerApiClient.DefaultFeedHost
                : AppInit.conf.Rutracker.feedHost.TrimEnd('/');

            string xml = await HttpClient.Get($"{host}/atom/f/0.atom", useproxy: AppInit.conf.Rutracker.useproxy);
            if (string.IsNullOrWhiteSpace(xml))
            {
                ParserLog.Write(TrackerName, "feed: пустой ответ f/0");
                return "feed: нет ответа";
            }

            var entries = RutrackerApiClient.ParseAtomFeed(xml);

            var torrents = new List<TorrentDetails>();
            foreach (var e in entries)
            {
                var t = RutrackerParser.BuildFromFeedEntry(e);
                if (t != null)
                    torrents.Add(t);
            }

            // Отбор по TMDB/типу и склейка — внутри AddOrUpdate, как у html-обхода.
            await FileDB.AddOrUpdate(torrents, null);

            ParserLog.Write(TrackerName, $"feed: записей {entries.Count}, наших с магнетом {torrents.Count}");
            return $"feed ok: {torrents.Count}/{entries.Count}";
        }

        async Task<bool> parsePage(string cat, int page)
        {
            #region Авторизация
            //if (Cookie == null)
            //{
            //    if (await TakeLogin() == false)
            //        return false;
            //}
            #endregion

            string html = await HttpClient.Get($"{AppInit.conf.Rutracker.rqHost()}/forum/viewforum.php?f={cat}{(page == 0 ? "" : $"&start={page * 50}")}", /*cookie: Cookie, */useproxy: AppInit.conf.Rutracker.useproxy);
            if (html == null /*|| !html.Contains("id=\"logged-in-username\"")*/)
                return false;

            var torrents = RutrackerParser.ParseTorrentsFromPage(html, cat);

            await FileDB.AddOrUpdate(torrents, async (t, db) =>
            {
                if (db.TryGetValue(t.url, out TorrentDetails _tcache) && _tcache.title == t.title)
                    return true;

                var fullNews = await HttpClient.Get(t.url, useproxy: AppInit.conf.Rutracker.useproxy);
                return RutrackerParser.ApplyTopicPageDetails(t, fullNews);
            });

            return torrents.Count > 0;
        }
    }
}
