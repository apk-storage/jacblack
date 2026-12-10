using System;
using JacBlack.Infrastructure.Logging;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using JacBlack.Infrastructure.Persistence;
using JacBlack.Infrastructure.Networking;
using JacBlack.Infrastructure.Parsing;
using JacBlack.Models.Details;
using JacBlack.Models.tParse;
using Microsoft.Extensions.Caching.Memory;
using Newtonsoft.Json;
using HttpClientHandler = System.Net.Http.HttpClientHandler;
using HttpResponseMessage = System.Net.Http.HttpResponseMessage;
using FormUrlEncodedContent = System.Net.Http.FormUrlEncodedContent;
using NetHttpClient = System.Net.Http.HttpClient;
using IO = System.IO;

namespace JacBlack.Infrastructure.Trackers.Kinozal
{
    public class KinozalSyncService
    {
        const string TrackerName = "kinozal";

        readonly IMemoryCache _memoryCache;

        static Dictionary<string, Dictionary<string, List<TaskParse>>> taskParse = new Dictionary<string, Dictionary<string, List<TaskParse>>>();

        string _cookie;

        /// <summary>До какого времени входить сразу браузером, минуя прямой POST.</summary>
        DateTime _browserLoginOnlyUntil = DateTime.MinValue;

        /// <summary>
        /// Сколько помнить, что прямой вход закрыт. Шесть часов: бан Cloudflare
        /// длится сутками, а раз в несколько часов проверить, не сняли ли его,
        /// ничего не стоит.
        /// </summary>
        static readonly TimeSpan BrowserLoginOnlyFor = TimeSpan.FromHours(6);

        string _lastLoginError;

        static readonly Encoding PageEncoding = Encoding.GetEncoding(1251);
        static readonly SemaphoreSlim _loginSemaphore = new SemaphoreSlim(1, 1);
        static readonly Regex RegexCookieValue = new Regex("([^;]+)(;|$)", RegexOptions.Compiled);

        static readonly TrackerParseLock _parseLock = new TrackerParseLock();
        static readonly TrackerWorkFlag _parseAllTaskWork = new TrackerWorkFlag();
        static readonly TrackerLatestParseLock _parseLatestLock = new TrackerLatestParseLock();

        static KinozalSyncService()
        {
            if (IO.File.Exists("Data/temp/kinozal_taskParse.json"))
                taskParse = JsonConvert.DeserializeObject<Dictionary<string, Dictionary<string, List<TaskParse>>>>(IO.File.ReadAllText("Data/temp/kinozal_taskParse.json"));
        }

        public KinozalSyncService(IMemoryCache memoryCache)
        {
            _memoryCache = memoryCache;
        }

        static bool IsValidBrowsePage(string html) =>
            !string.IsNullOrWhiteSpace(html)
            && html.Contains("t_peer")
            && html.Contains("details.php?id=")
            && (html.Contains("Кинозал.GURU</title>") || html.Contains("Кинозал.ТВ</title>") || html.Contains("::"));

        /// <summary>
        /// Заглушка kinozal «Сервер находится под высокой нагрузкой, очевидно в
        /// связи с очередной атакой». Приходит с кодом 200 вместо листинга,
        /// когда трекер перегружен, — и видят её все, не только мы: 15.09.2026
        /// её же отдавали и наш выход, и Contabo1, который kinozal не обходит.
        /// Cookie входа при этом целы (uid и pass в браузере на месте).
        /// </summary>
        internal static bool IsOverloadPage(string html) =>
            !string.IsNullOrEmpty(html) && html.Contains("под высокой нагрузкой");

        /// <summary>Страница «войдите на сайт» вместо листинга.</summary>
        internal static bool IsLoginPage(string html) =>
            !string.IsNullOrEmpty(html) && !html.Contains(">Выход</a>")
            && (html.Contains("takelogin.php") || html.Contains("<title>Вход"));

        const int LoginBouncesToReset = 3;
        static int _loginBounces;

        /// <summary>
        /// Сколько обход готов ждать, пока трекер просит тишины. Потолок паузы
        /// у HostThrottle — десять минут, ждём его целиком: пропущенная страница
        /// глубокого обхода вернётся только на следующий день.
        /// </summary>
        static readonly TimeSpan OverloadWaitBudget = TimeSpan.FromMinutes(10);

        string CookieHeader()
        {
            if (!string.IsNullOrWhiteSpace(AppInit.conf.Kinozal.cookie))
                return AppInit.conf.Kinozal.cookie;

            return _cookie;
        }

        static string ExtractCookieValue(IEnumerable<string> cookieHeaders, string cookieName)
        {
            string cookieKey = $"{cookieName}=";
            foreach (string line in cookieHeaders ?? Enumerable.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(line) || !line.Contains(cookieKey))
                    continue;

                int start = line.IndexOf(cookieKey, StringComparison.Ordinal) + cookieKey.Length;
                var match = RegexCookieValue.Match(line.Substring(start));
                if (match.Success)
                    return match.Groups[1].Value;
            }

            return null;
        }

        static bool TryBuildCookieFromContainer(CookieContainer cookieJar, Uri hostUri, out string cookieHeader)
        {
            cookieHeader = null;
            if (cookieJar == null || hostUri == null)
                return false;

            string uid = null, pass = null;
            foreach (Cookie cookie in cookieJar.GetCookies(hostUri))
            {
                if (cookie.Name == "uid")
                    uid = cookie.Value;
                if (cookie.Name == "pass")
                    pass = cookie.Value;
            }

            if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(pass))
                return false;

            cookieHeader = $"uid={uid}; pass={pass};";
            return true;
        }

        static bool TryBuildCookieFromResponse(HttpResponseMessage response, out string cookieHeader)
        {
            cookieHeader = null;
            if (response == null)
                return false;

            IEnumerable<string> setCookies = null;
            if (response.Headers.TryGetValues("Set-Cookie", out var headerValues))
                setCookies = headerValues;
            else if (response.Headers.NonValidated.TryGetValues("Set-Cookie", out var nonValidatedValues))
                setCookies = nonValidatedValues;

            if (setCookies == null)
                return false;

            string uid = ExtractCookieValue(setCookies, "uid");
            string pass = ExtractCookieValue(setCookies, "pass");
            if (string.IsNullOrWhiteSpace(uid) || string.IsNullOrWhiteSpace(pass))
                return false;

            cookieHeader = $"uid={uid}; pass={pass};";
            return true;
        }

        async Task<bool> TakeLogin()
        {
            if (!string.IsNullOrWhiteSpace(CookieHeader()))
                return true;

            await _loginSemaphore.WaitAsync();
            try
            {
                if (!string.IsNullOrWhiteSpace(CookieHeader()))
                    return true;

                if (string.IsNullOrWhiteSpace(AppInit.conf.Kinozal.login?.u) ||
                    string.IsNullOrWhiteSpace(AppInit.conf.Kinozal.login?.p))
                {
                    _lastLoginError = "credentials not configured (set Kinozal.login.u/p or Kinozal.cookie)";
                    ParserLog.Write(TrackerName, $"TakeLogin failed: {_lastLoginError}");
                    return false;
                }

                string host = AppInit.conf.Kinozal.host?.TrimEnd('/');
                if (string.IsNullOrWhiteSpace(host))
                {
                    _lastLoginError = "host is not configured";
                    ParserLog.Write(TrackerName, $"TakeLogin failed: {_lastLoginError}");
                    return false;
                }

                // Прямой вход недавно не прошёл, а браузером прошёл — идём сразу
                // браузером. Иначе на каждый вход уходит заведомо отбитый POST
                // с логином и паролем с того самого адреса, который Cloudflare
                // забанил, — это только продлевает бан.
                if (DateTime.UtcNow < _browserLoginOnlyUntil)
                    return await TakeLoginViaBrowser();

                var cookieJar = new CookieContainer();

                try
                {
                    var hostUri = new Uri(host + "/");
                    var clientHandler = new HttpClientHandler()
                    {
                        AllowAutoRedirect = false,
                        UseCookies = true,
                        CookieContainer = cookieJar
                    };

                    clientHandler.ServerCertificateCustomValidationCallback += (sender, cert, chain, sslPolicyErrors) => true;
                    using (var client = new NetHttpClient(clientHandler))
                    {
                        client.Timeout = TimeSpan.FromSeconds(10);
                        client.MaxResponseContentBufferSize = 2000000; // 2MB
                        client.DefaultRequestHeaders.Add("user-agent", "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/111.0.0.0 Safari/537.36");
                        client.DefaultRequestHeaders.Add("cache-control", "no-cache");
                        client.DefaultRequestHeaders.Add("dnt", "1");
                        client.DefaultRequestHeaders.Add("origin", host);
                        client.DefaultRequestHeaders.Add("pragma", "no-cache");
                        client.DefaultRequestHeaders.Add("referer", $"{host}/");
                        client.DefaultRequestHeaders.Add("upgrade-insecure-requests", "1");

                        var postParams = new Dictionary<string, string>
                        {
                            { "username", AppInit.conf.Kinozal.login.u },
                            { "password", AppInit.conf.Kinozal.login.p },
                            { "returnto", "" }
                        };

                        using (var postContent = new FormUrlEncodedContent(postParams))
                        using (var response = await client.PostAsync($"{host}/takelogin.php", postContent))
                        {
                            string cookieHeader = null;
                            if (!TryBuildCookieFromContainer(cookieJar, hostUri, out cookieHeader))
                                TryBuildCookieFromResponse(response, out cookieHeader);

                            if (!string.IsNullOrWhiteSpace(cookieHeader))
                            {
                                _cookie = cookieHeader;
                                _lastLoginError = null;
                                // Раньше сюда писалась сама cookie целиком — то есть
                                // логин и пароль сессии ложились в файл лога открытым
                                // текстом. Полезного в этом ничего: важен лишь факт входа.
                                ParserLog.Write(TrackerName, "TakeLogin OK");
                                return true;
                            }

                            _lastLoginError = $"no uid/pass cookies in response, status={(int)response.StatusCode}";
                            ParserLog.Write(TrackerName, $"TakeLogin failed: {_lastLoginError}");
                        }
                    }
                }
                catch (Exception ex) when (ex is System.Net.Http.HttpRequestException or TaskCanceledException or UriFormatException or CookieException)
                {
                    _lastLoginError = ex.Message;
                    ParserLog.Write(TrackerName, $"TakeLogin error: {ex.Message}");
                }

                // Вход своим клиентом не прошёл — пробуем браузером.
                //
                // 11.09.2026 Cloudflare закрыл у kinozal и `takelogin.php`:
                // обычный клиент получает 403, cookie входа взять неоткуда, и
                // обход встал с «добавлено=0 обновлено=0» — при том, что сами
                // страницы браузером берутся исправно. Этот путь идёт формой
                // через тот же браузер и забирает его cookie.
                if (await TakeLoginViaBrowser())
                {
                    _browserLoginOnlyUntil = DateTime.UtcNow + BrowserLoginOnlyFor;
                    return true;
                }

                return false;
            }
            finally
            {
                _loginSemaphore.Release();
            }
        }

        /// <summary>
        /// Вход через браузер: отправляем ту же форму и забираем cookie,
        /// которые он получил. Годными считаем только те, где есть `uid` и
        /// `pass` — остальное трекер выдаёт и гостю.
        /// </summary>
        async Task<bool> TakeLoginViaBrowser()
        {
            string cookies = await LoginViaBrowser(AppInit.conf.Kinozal.login);
            if (cookies == null)
                return false;

            _cookie = cookies;
            return true;
        }

        /// <summary>Cookie входа учётки или null; основную учётку не трогает.</summary>
        async Task<string> LoginViaBrowser(Models.AppConf.LoginSettings login)
        {
            try
            {
                string host = AppInit.conf.Kinozal.host;
                string form =
                    $"username={Uri.EscapeDataString(login?.u ?? "")}" +
                    $"&password={Uri.EscapeDataString(login?.p ?? "")}" +
                    "&returnto=";

                var (html, cookies) = await Infrastructure.Networking.CloudflareClearance
                    .PostFormWithCookiesAsync($"{host}/takelogin.php", form);

                if (html == null)
                {
                    // Молчать тут нельзя: именно так вход и «пропал» 11.09.2026 —
                    // браузер запрос получал, а в журнале трекера не было ни строки.
                    _lastLoginError = "браузер форму входа не отправил";
                    ParserLog.Write(TrackerName, $"TakeLogin failed: {_lastLoginError}");
                    return null;
                }

                if (string.IsNullOrWhiteSpace(cookies))
                {
                    _lastLoginError = "браузер отработал, но cookie не вернул";
                    ParserLog.Write(TrackerName, $"TakeLogin failed: {_lastLoginError}");
                    return null;
                }

                bool есть(string имя) =>
                    Regex.IsMatch(cookies, $@"(^|;\s*){Regex.Escape(имя)}=[^;]+");

                if (!есть("uid") || !есть("pass"))
                {
                    _lastLoginError = "браузер вошёл, но uid/pass в cookie нет";
                    ParserLog.Write(TrackerName, $"TakeLogin failed: {_lastLoginError}");
                    return null;
                }

                _lastLoginError = null;
                ParserLog.Write(TrackerName, "TakeLogin OK (через браузер)");
                return cookies;
            }
            catch (Exception ex)
            {
                _lastLoginError = ex.Message;
                ParserLog.Write(TrackerName, $"TakeLogin via browser error: {ex.Message}");
                return null;
            }
        }

        async Task<bool> EnsureLoggedIn()
        {
            if (!string.IsNullOrWhiteSpace(CookieHeader()))
                return true;

            return await TakeLogin();
        }

        async Task<string> GetBrowseHtml(string browseUrl)
        {
            return await HttpClient.Get(
                browseUrl,
                encoding: PageEncoding,
                cookie: CookieHeader(),
                referer: $"{AppInit.conf.Kinozal.host}/",
                useproxy: AppInit.conf.Kinozal.useproxy);
        }

        public async Task<string> ParseAsync(int page)
        {
            return await TrackerSyncHelpers.RunParseAsync(TrackerName, _parseLock, checkDisabled: false, async () =>
            {
                string log = "";

                try
                {
                    var sw = Stopwatch.StartNew();
                    string baseUrl = $"{AppInit.conf.Kinozal.host}/browse.php";
                    ParserLog.Write(TrackerName, $"Starting parse page={page}, base: {baseUrl}");
                    foreach (string cat in KinozalCategories.Ids)
                    {
                        string pageUrl = $"{baseUrl}?c={cat}&page={page}";
                        ParserLog.Write(TrackerName, $"Category {cat}: {pageUrl}");
                        await parsePage(cat, page);
                        log += $"{cat} - {page}\n";
                    }

                    if (page == 0 && await EnsureLoggedIn())
                    {
                        await TakeRss();
                        await DrainBacklog();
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
            if (!await EnsureLoggedIn())
                return string.IsNullOrWhiteSpace(_lastLoginError) ? "login failed" : $"login failed: {_lastLoginError}";

            foreach (string cat in KinozalCategories.Ids)
            {
                for (int year = DateTime.Today.Year; year >= 1990; year--)
                {
                    // Получаем html
                    string html = await GetBrowseHtml($"{AppInit.conf.Kinozal.host}/browse.php?c={cat}&d={year}&t=1");
                    if (!IsValidBrowsePage(html))
                        continue;

                    // Максимальное количиство страниц
                    int.TryParse(Regex.Match(html, ">([0-9]+)</a></li><li><a rel=\"next\"").Groups[1].Value, out int maxpages);

                    // Загружаем список страниц в список задач
                    for (int page = 0; page <= maxpages; page++)
                    {
                        try
                        {
                            if (!taskParse.ContainsKey(cat))
                                taskParse.Add(cat, new Dictionary<string, List<TaskParse>>());

                            string arg = $"&d={year}&t=1";
                            var catVal = taskParse[cat];
                            if (!catVal.ContainsKey(arg))
                                catVal.Add(arg, new List<TaskParse>());

                            var val = catVal[arg];
                            if (val.FirstOrDefault(i => i.page == page) == null)
                                val.Add(new TaskParse(page));
                        }
                        catch (Exception ex)
                        {
                            JacBlackLog.Swallowed(JacBlackLogCategories.Parser, $"kinozal: очередь для категории {cat}, год {year}, страница {page} не построена", ex);
                        }
                    }
                }
            }

            IO.File.WriteAllText("Data/temp/kinozal_taskParse.json", JsonConvert.SerializeObject(taskParse));
            return "ok";
        }

        /// <summary>Записывает очередь на диск: без этого ход обхода теряется при перезапуске.</summary>
        static void SaveTaskParse()
            => IO.File.WriteAllText("Data/temp/kinozal_taskParse.json", JsonConvert.SerializeObject(taskParse));

        public async Task<string> ParseAllTaskAsync()
        {
            return await TrackerSyncHelpers.RunParseAllTaskAsync(TrackerName, _parseAllTaskWork, checkDisabled: false, async () =>
            {
                var progress = new TrackerQueueProgress(TrackerName, SaveTaskParse,
                    taskParse.Sum(c => c.Value.Sum(a => a.Value.Count)));

                foreach (var cat in taskParse.ToArray())
                {
                    foreach (var arg in cat.Value.ToArray())
                    {
                        foreach (var val in arg.Value.ToArray())
                        {
                            if (DateTime.Today == val.updateTime)
                                continue;

                            await Task.Delay(AppInit.conf.Kinozal.parseDelay);

                            bool res = await parsePage(cat.Key, val.page, arg.Key);
                            if (res)
                                val.updateTime = DateTime.Today;

                            progress.PageDone(res, async () =>
                            {
                                await Task.Delay(AppInit.conf.Kinozal.parseDelay);

                                bool again = await parsePage(cat.Key, val.page, arg.Key);
                                if (again)
                                    val.updateTime = DateTime.Today;

                                return again;
                            });
                        }
                    }
                }

                await progress.RetryFailedAsync();
                progress.Finish();
            });
        }

        public async Task<string> ParseLatestAsync(int pages = 5)
        {
            return await TrackerSyncHelpers.RunParseLatestAsync(TrackerName, _parseLatestLock, checkDisabled: false, async () =>
            {
                var log = new StringBuilder();

                try
                {
                    var sw = Stopwatch.StartNew();
                    ParserLog.Write(TrackerName, $"Starting ParseLatest pages={pages}");

                    foreach (var cat in taskParse.ToArray())
                    {
                        foreach (var arg in cat.Value.ToArray())
                        {
                            var pagesToParse = arg.Value.OrderBy(x => x.page).Take(pages).ToArray();

                            foreach (var val in pagesToParse)
                            {
                                await Task.Delay(AppInit.conf.Kinozal.parseDelay);

                                bool res = await parsePage(cat.Key, val.page, arg.Key);
                                if (res)
                                {
                                    val.updateTime = DateTime.Today;
                                    log.AppendLine($"{cat.Key} - {arg.Key} - {val.page}");
                                }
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

        /// <summary>
        /// Достаёт код Кинопоиска со страницы раздачи.
        ///
        /// Почему только отсюда. Ссылка на Кинопоиск есть ТОЛЬКО на
        /// индивидуальной странице раздачи: массовый обход читает `browse.php`
        /// и добирает хеш отдельным запросом, а опрос сидов идёт через scrape —
        /// ни там, ни там страницы раздачи нет. Значит за кодом надо сходить
        /// отдельно, и делать это стоит бережно: kinozal ограничивает частоту.
        ///
        /// Возвращает null, если страница не открылась или ссылки на ней нет, —
        /// чтобы вызывающий отличил «нет кода» от «не знаю».
        /// </summary>
        public async Task<string> GetKinopoiskIdAsync(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return null;

            if (!await EnsureLoggedIn())
                return null;

            string html = await GetBrowseHtml($"{AppInit.conf.Kinozal.host}/details.php?id={id}");
            if (string.IsNullOrWhiteSpace(html))
                return null;

            var m = KinopoiskLink.Match(html);
            return m.Success ? m.Groups[1].Value : null;
        }

        /// <summary>
        /// Ссылка вида `kinopoisk.ru/film/1234567/` или `/series/…`. Берём
        /// только число: оно и есть код.
        /// </summary>
        static readonly System.Text.RegularExpressions.Regex KinopoiskLink =
            new System.Text.RegularExpressions.Regex(
                @"kinopoisk\.ru/(?:film|series)/(\d{2,})",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase
                | System.Text.RegularExpressions.RegexOptions.Compiled);

        async Task<bool> parsePage(string cat, int page, string arg = null)
        {
            if (!await EnsureLoggedIn())
                return false;

            string browseUrl = $"{AppInit.conf.Kinozal.host}/browse.php?c={cat}&page={page}" + arg;
            string host = new Uri(browseUrl).Host;

            // Трекер недавно отдал заглушку — ждём, а не стучимся в неё снова.
            if (!await HostThrottle.WaitAsync(host, OverloadWaitBudget))
                return false;

            string html = await GetBrowseHtml(browseUrl);

            if (IsOverloadPage(html))
            {
                // Трекер перегружен, а не выкинул нас из аккаунта. Раньше
                // заглушку принимали за потерю входа и входили заново —
                // 15.09.2026 восемь входов за 25 минут, и каждый только добавлял
                // запросов лежащему трекеру. Пережидаем с нарастающей паузой.
                HostThrottle.Throttled(host, null, "страница «высокая нагрузка»");
                return false;
            }

            HostThrottle.Ok(host);

            if (!IsValidBrowsePage(html) || !html.Contains(">Выход</a>"))
            {
                _cookie = null;
                if (!await TakeLogin())
                    return false;

                html = await GetBrowseHtml(browseUrl);
                if (!IsValidBrowsePage(html))
                {
                    // Вход «прошёл», а трекер снова показывает страницу входа:
                    // залипла сессия браузера. 10.12.2026 так стояли 3,5 часа
                    // при 290 «успешных» входах в час — лечится чистым браузером.
                    if (IsLoginPage(html) && Interlocked.Increment(ref _loginBounces) >= LoginBouncesToReset)
                    {
                        Interlocked.Exchange(ref _loginBounces, 0);
                        _cookie = null;
                        ParserLog.Write(TrackerName, "вход проходит, а страницы просят войти — сбрасываю сессию браузера");
                        await CloudflareClearance.ResetSessionAsync(browseUrl);
                    }

                    return false;
                }
            }

            Interlocked.Exchange(ref _loginBounces, 0);

            var torrents = KinozalParser.ParseTorrentsFromPage(html, cat);

            // Глубокий обход (arg задан) хеш у незнакомой раздачи не просит, а
            // ставит её в очередь догона: иначе суточный лимит уходит в порядке
            // страниц, а не на то, что люди ищут.
            if (arg == null)
                await FileDB.AddOrUpdate(torrents, FetchHash);
            else
                await FileDB.AddOrUpdate(torrents, (t, db) =>
                {
                    if (db.ContainsKey(t.url))
                        return FetchHash(t, db);

                    _backlog[t.url] = t;
                    return Task.FromResult(false);
                });

            return torrents.Count > 0;
        }

        /// <summary>Хеш раздачи отдельным POST: без магнета FileDB запись не создаёт.</summary>
        async Task<bool> FetchHash(TorrentDetails t, IReadOnlyDictionary<string, TorrentDetails> db)
        {
            if (db.TryGetValue(t.url, out TorrentDetails cached) && KinozalParser.ShouldSkipHashFetch(cached, t))
                return true;

            string id = Regex.Match(t.url, "\\?id=([0-9]+)").Groups[1].Value;
            var extras = AppInit.conf.Kinozal.extraLogins;
            int accounts = Math.Min(MaxAccounts, 1 + (extras?.Count ?? 0));
            DateTime now = DateTime.UtcNow;

            // Учётка 0 — основная, дальше запасные: на следующую переходим,
            // только когда у текущей кончились суточные 100 хешей.
            for (int acc = NextAccount(_quotaUntil, accounts, now, 0); acc >= 0; acc = NextAccount(_quotaUntil, accounts, now, acc + 1))
            {
                string cookie = acc == 0 ? CookieHeader() : (_extraCookies[acc] ??= await LoginViaBrowser(extras[acc - 1]));
                if (cookie == null)
                {
                    _quotaUntil[acc] = now + QuotaRetry; // вход не прошёл — не ломиться на каждой раздаче
                    continue;
                }

                string srv_details = await HttpClient.Post($"{AppInit.conf.Kinozal.host}/get_srv_details.php?id={id}&action=2", $"id={id}&action=2", cookie, useproxy: AppInit.conf.Kinozal.useproxy);
                if (srv_details == null)
                    return false;

                string torrentHash = new Regex("<ul><li>Инфо хеш:\\s*([A-Fa-f0-9]{40})</li>").Match(srv_details).Groups[1].Value;
                if (string.IsNullOrWhiteSpace(torrentHash))
                    torrentHash = new Regex("([A-Fa-f0-9]{40})").Match(srv_details).Groups[1].Value;

                if (!string.IsNullOrWhiteSpace(torrentHash))
                {
                    t.magnet = $"magnet:?xt=urn:btih:{torrentHash.ToUpperInvariant()}";
                    return true;
                }

                if (!srv_details.Contains(QuotaText))
                {
                    if (acc > 0)
                        _extraCookies[acc] = null; // ни хеша, ни лимита — похоже, вход слетел; войдём заново
                    return false;
                }

                _quotaUntil[acc] = now + QuotaRetry;
                ParserLog.Write(TrackerName, $"учётка {acc + 1} из {accounts}: суточный лимит хешей исчерпан");
            }

            Interlocked.Increment(ref _quotaHits);
            return false;
        }

        /// <summary>Первая учётка с номера from, у которой лимит не исчерпан; -1 — таких нет.</summary>
        internal static int NextAccount(DateTime[] quotaUntil, int accounts, DateTime now, int from)
        {
            for (int i = from; i < accounts; i++)
            {
                if (quotaUntil[i] <= now)
                    return i;
            }

            return -1;
        }

        /// <summary>
        /// Пропущенное глубоким обходом, url → раздача. Только в памяти: обход
        /// проходит все страницы каждый день и соберёт очередь заново.
        /// </summary>
        static readonly System.Collections.Concurrent.ConcurrentDictionary<string, TorrentDetails> _backlog = new();

        /// <summary>
        /// Что взять из очереди догона за один круг: самые раздаваемые. Кругов
        /// в сутки около 40, свежему и обновлениям оставляем 180 хешей —
        /// остальное лимита учёток делим на круги.
        /// </summary>
        internal static List<TorrentDetails> PickBacklog(IEnumerable<TorrentDetails> backlog, int accounts)
            => backlog.OrderByDescending(t => t.sid).Take(Math.Max(1, (accounts * 100 - 180) / 40)).ToList();

        /// <summary>Догон пропущенного: после свежего, по убыванию сидов.</summary>
        async Task DrainBacklog()
        {
            int accounts = Math.Min(MaxAccounts, 1 + (AppInit.conf.Kinozal.extraLogins?.Count ?? 0));
            bool exhausted() => NextAccount(_quotaUntil, accounts, DateTime.UtcNow, 0) < 0;

            var top = PickBacklog(_backlog.Values, accounts);
            if (top.Count == 0 || exhausted())
                return;

            int got = 0;
            await FileDB.AddOrUpdate(top, async (t, db) =>
            {
                if (db.ContainsKey(t.url))
                {
                    _backlog.TryRemove(t.url, out _);
                    return false;
                }

                if (exhausted())
                    return false;

                bool ok = await FetchHash(t, db);
                if (ok)
                    got++;

                // Лимит кончился — раздача ждёт в очереди; отказ по другой
                // причине (снесена) — убираем, живую обход вернёт завтра.
                if (ok || !exhausted())
                    _backlog.TryRemove(t.url, out _);

                return ok;
            });

            ParserLog.Write(TrackerName, $"догон: взято {top.Count}, хеш получен у {got}, в очереди осталось {_backlog.Count}");
        }

        /// <summary>Ответ kinozal, когда суточные 100 раздач учётки кончились.</summary>
        const string QuotaText = "раздач в сутки";

        const int MaxAccounts = 8;

        /// <summary>Когда лимит обнуляется, трекер не говорит — пробуем учётку раз в полчаса.</summary>
        static readonly TimeSpan QuotaRetry = TimeSpan.FromMinutes(30);

        static readonly DateTime[] _quotaUntil = new DateTime[MaxAccounts];
        static readonly string[] _extraCookies = new string[MaxAccounts];

        static int _quotaHits;

        /// <summary>
        /// Свежее из rss.xml. Список browse.php отдаёт нам новые раздачи раз в
        /// сутки пачкой (03.11.2026: 23,5 ч ноль, потом 61 разом), а лента
        /// держит последние 100 выложенных и обновлённых сразу. Учётке открыто
        /// 100 раздач в сутки, и запрос хеша идёт в этот счёт, поэтому лента
        /// только добавляет новые номера; обновления, как и прежде, за списком.
        /// Сравнивать с базой по названию нельзя: в ленте длинные названия
        /// обрезаны до «...» и без запятых.
        /// Добор по номерам (03–04.11) открывал каждую страницу и съедал счёт
        /// на чужих разделах и пустых номерах — сутки не добавлялось ничего.
        /// </summary>
        async Task TakeRss()
        {
            string xml = await GetBrowseHtml($"{AppInit.conf.Kinozal.host}/rss.xml");
            var torrents = KinozalParser.ParseRss(xml);
            if (torrents.Count == 0)
            {
                ParserLog.Write(TrackerName, $"лента: наших раздач нет, ответ {xml?.Length ?? 0} байт");
                return;
            }

            int asked = 0, got = 0;
            Interlocked.Exchange(ref _quotaHits, 0);
            await FileDB.AddOrUpdate(torrents, async (t, db) =>
            {
                if (db.ContainsKey(t.url))
                    return false;

                asked++;
                bool ok = await FetchHash(t, db);
                if (ok)
                    got++;
                return ok;
            });

            int quota = Interlocked.Exchange(ref _quotaHits, 0);
            ParserLog.Write(TrackerName, $"лента: наших раздач {torrents.Count}, новых {asked}, хеш получен у {got}"
                + (quota > 0 ? $", упёрлись в лимит учётки (100 раздач в сутки): {quota}" : ""));
        }
    }
}
