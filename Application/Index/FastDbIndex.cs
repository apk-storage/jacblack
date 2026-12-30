using System;
using System.Collections.Generic;
using JacBlack.Infrastructure.Logging;
using JacBlack.Infrastructure.Persistence;

namespace JacBlack.Application.Index
{
    public class FastDbIndex : IFastDbIndex
    {
        /// <summary>Singleton instance registered as <see cref="IFastDbIndex"/> in Program.</summary>
        public static FastDbIndex Default { get; } = new FastDbIndex();

        Dictionary<string, List<string>> _fastdb;

        /// <summary>
        /// Снимок ключей базы обычным массивом.
        ///
        /// Нечёткий поиск ищет подстроку и по словарю ускориться не может —
        /// ему нужен перебор. Но перебирать ConcurrentDictionary через LINQ
        /// дорого: замер 29.07.2026 показал 157 мс на 296 780 ключей, тогда
        /// как побайтовый поиск подстроки в массиве строк укладывается в
        /// десятки миллисекунд. Массив пересобирается вместе с индексом.
        /// </summary>
        string[] _keys = Array.Empty<string>();

        /// <summary>
        /// Триграммный ПРЕФИЛЬТР для нечёткого (подстрочного) поиска.
        ///
        /// Триграмма (3 подряд символа) → индексы ключей в <see cref="_keys"/>,
        /// в которых она встречается, по ВОЗРАСТАНИЮ (копятся в порядке прохода).
        /// Если ключ содержит иглу `s` как подстроку, он содержит и каждую её
        /// триграмму — значит все настоящие совпадения лежат в постингах любой
        /// триграммы иглы, и достаточно взять САМУЮ РЕДКУЮ из них и дочистить
        /// обычным Contains. Семантика та же (подстрока где угодно, Ordinal),
        /// но вместо перебора ~900k ключей на каждый запрос — обход короткого
        /// постинга. До этого фаза индекса занимала 6-13 с под наплывом и
        /// насыщала 4 ядра (нерешённое «поиск медленный», декабрь 2026).
        ///
        /// Порядок постингов (возрастание индекса) = порядок <see cref="_keys"/>,
        /// поэтому после Where(Contains).Take(maxreadfile) и набор, и его срез
        /// совпадают с полным сканом.
        /// </summary>
        Dictionary<string, List<int>> _trigrams = new Dictionary<string, List<int>>(StringComparer.Ordinal);

        readonly object _lock = new object();

        public Dictionary<string, List<string>> Get(bool update = false)
        {
            if (_fastdb != null && !update)
                return _fastdb;

            lock (_lock)
            {
                if (_fastdb != null && !update)
                    return _fastdb;

                if (update)
                    JacBlackLog.Information("fastdb", $"rebuild start / {DateTime.Now:yyyy-MM-dd HH:mm:ss}");

                var snapshot = FileDB.masterDb.ToArray();
                var fastdb = new Dictionary<string, List<string>>();
                var allKeys = new string[snapshot.Length];
                var trigrams = new Dictionary<string, List<int>>(StringComparer.Ordinal);

                for (int i = 0; i < snapshot.Length; i++)
                {
                    string fullKey = snapshot[i].Key;
                    allKeys[i] = fullKey;

                    foreach (string k in fullKey.Split(":"))
                    {
                        if (string.IsNullOrEmpty(k))
                            continue;

                        if (fastdb.TryGetValue(k, out List<string> keys))
                            keys.Add(fullKey);
                        else
                            fastdb.Add(k, new List<string>() { fullKey });
                    }

                    AddTrigrams(fullKey, i, trigrams);
                }

                _fastdb = fastdb;
                _keys = allKeys;
                _trigrams = trigrams;

                if (update)
                    JacBlackLog.Information("fastdb", $"rebuild end / {DateTime.Now:yyyy-MM-dd HH:mm:ss} keys={fastdb.Count} trigrams={trigrams.Count}");
            }

            return _fastdb;
        }

        /// <summary>
        /// Разложить ключ на триграммы и дописать его индекс в их постинги.
        /// Дубль индекса в одном постинге отсекаем (у ключа триграмма может
        /// повторяться): так как весь ключ обрабатывается подряд, достаточно
        /// сравнить с последним добавленным.
        /// </summary>
        static void AddTrigrams(string s, int idx, Dictionary<string, List<int>> trigrams)
        {
            if (s == null)
                return;

            for (int i = 0; i + 3 <= s.Length; i++)
            {
                string g = s.Substring(i, 3);

                if (trigrams.TryGetValue(g, out List<int> post))
                {
                    if (post[post.Count - 1] != idx)
                        post.Add(idx);
                }
                else
                {
                    trigrams.Add(g, new List<int> { idx });
                }
            }
        }

        public string[] Keys(bool update = false)
        {
            // _keys и _fastdb собираются в Get() одним проходом, поэтому
            // достаточно убедиться, что индекс построен, и вернуть массив.
            Get(update);
            return _keys;
        }

        /// <summary>
        /// Ключи-КАНДИДАТЫ для подстрочного поиска по иглам `a` и `b` (любая из
        /// них может быть null). Это НАДмножество настоящих совпадений — его ещё
        /// обязательно дочистить тем же Contains на стороне вызывающего; метод
        /// лишь сужает перебор. Возвращает null, когда префильтр применить нельзя
        /// и надо честно перебрать все ключи:
        ///   • индекс ещё не построен (ранний запрос на старте);
        ///   • есть непустая игла короче 3 символов (триграммы не образуются, а
        ///     её совпадения иначе потерялись бы).
        /// Порядок результата — по возрастанию индекса ключа (= порядок массива
        /// Keys()), чтобы Take(maxreadfile) выбирал тот же срез, что полный скан.
        /// </summary>
        public IReadOnlyList<string> SubstringCandidates(string a, string b)
        {
            Get();

            var trig = _trigrams;
            var keys = _keys;

            if (trig == null || trig.Count == 0 || keys.Length == 0)
                return null;

            bool aOk = string.IsNullOrEmpty(a) || a.Length >= 3;
            bool bOk = string.IsNullOrEmpty(b) || b.Length >= 3;
            if (!aOk || !bOk)
                return null; // короткая непустая игла — безопаснее полный скан

            List<int> pa = string.IsNullOrEmpty(a) ? null : RarestPostings(a, trig);
            List<int> pb = string.IsNullOrEmpty(b) ? null : RarestPostings(b, trig);

            if (pa == null && pb == null)
                return null; // игл нет вовсе — пусть перебирают всё

            // Слияние двух возрастающих списков индексов с дедупом, в порядке
            // возрастания, и отображение в ключи.
            var result = new List<string>();
            int i = 0, j = 0;
            int ca = pa?.Count ?? 0, cb = pb?.Count ?? 0;
            int last = -1;

            while (i < ca || j < cb)
            {
                int next;
                if (j >= cb || (i < ca && pa[i] <= pb[j]))
                    next = pa[i++];
                else
                    next = pb[j++];

                if (next != last)
                {
                    result.Add(keys[next]);
                    last = next;
                }
            }

            return result;
        }

        /// <summary>
        /// Постинги самой РЕДКОЙ триграммы иглы (len ≥ 3). Любой ключ, содержащий
        /// иглу, содержит и эту триграмму, поэтому список — надмножество
        /// совпадений. Если хоть одной триграммы иглы в индексе нет, иглу не
        /// содержит ни один ключ — возвращаем пустой список (ноль совпадений).
        /// </summary>
        static List<int> RarestPostings(string needle, Dictionary<string, List<int>> trig)
        {
            List<int> rarest = null;

            for (int i = 0; i + 3 <= needle.Length; i++)
            {
                string g = needle.Substring(i, 3);

                if (!trig.TryGetValue(g, out List<int> post))
                    return new List<int>(); // триграммы нет — совпадений нет

                if (rarest == null || post.Count < rarest.Count)
                    rarest = post;
            }

            return rarest ?? new List<int>();
        }

        public void Rebuild() => Get(update: true);
    }
}
