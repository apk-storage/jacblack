namespace JacBlack.Models.AppConf
{
    public class TrackerSettings
    {
        public TrackerSettings(string host, bool useproxy = false, LoginSettings login = null, int reqMinute = 8)
        {
            this.host = host;
            this.useproxy = useproxy;
            this.reqMinute = reqMinute;

            if (login != null)
                this.login = login;
        }


        public string host { get; }

        public string alias { get; set; }

        public string rqHost(string uri = null)
        {
            if (uri == null)
            {
                if (!string.IsNullOrWhiteSpace(alias))
                    return alias;

                return host;
            }

            if (string.IsNullOrWhiteSpace(alias))
                return uri;

            return uri.Replace(host, alias);
        }


        public string cookie { get; set; }

        /// <summary>When true and logParsers is enabled, parser writes to Data/log/{tracker}.log</summary>
        public bool log { get; set; } = true;

        public bool useproxy { get; set; }

        public int reqMinute { get; set; }

        public int parseDelay
        {
            get
            {
                if (reqMinute == -1)
                    return 10;

                if (reqMinute <= 0)
                    return 60_000;

                // Потолок в 100 мс: быстрее пауза уже ничего не сдерживает, а
                // опечатка в конфиге не превратится в шквал запросов.
                //
                // Раньше при reqMinute >= 60 пауза жёстко равнялась секунде, и
                // разогнаться выше шестидесяти страниц в минуту было нельзя. У
                // rutracker 16.09.2026 эта секунда стала заметной: страница в
                // браузере занимает 2,5 с, обходной браузер занят 78% времени,
                // а остальное — наша пауза. Для reqMinute <= 60 значение не
                // меняется: (60/reqMinute)*1000 и 60000/reqMinute совпадают.
                return System.Math.Max(100, 60_000 / reqMinute);
            }
        }

        public LoginSettings login { get; set; } = new LoginSettings();

        /// <summary>
        /// Запасные учётки. Пока читает только kinozal: у него 100 хешей в
        /// сутки на учётку, а выкладывает он 150–170 раздач (09.12.2026).
        /// </summary>
        public System.Collections.Generic.List<LoginSettings> extraLogins { get; set; }

        /// <summary>
        /// Путь наполнения трекера: "html" (обход страниц браузером, как было) или
        /// "feed" (без браузера: дампы keepers-API + Atom-фиды). Пока читает только
        /// rutracker; дефолт "html" — включается на узле проверкой, откат = вернуть
        /// "html", данные при этом остаются валидными. ADR 0008 (Pavel Pikta, 30.12.2026).
        /// </summary>
        public string source { get; set; } = "html";

        /// <summary>
        /// База keepers-API (дампы static/pvc/f/&lt;id&gt;). null — берётся дефолт
        /// в коде источника. У rutracker хост API отдельный от host и уже менял адрес
        /// (.org/.cc/t-ru.org), поэтому вынесен в настройку.
        /// </summary>
        public string apiHost { get; set; }

        /// <summary>База Atom-фидов (новые/изменённые темы с названием и магнетом). null — дефолт в коде источника.</summary>
        public string feedHost { get; set; }
    }
}
