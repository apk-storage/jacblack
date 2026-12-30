using System.Collections.Generic;

namespace JacBlack.Application.Index
{
    public interface IFastDbIndex
    {
        Dictionary<string, List<string>> Get(bool update = false);

        /// <summary>
        /// Снимок всех ключей базы обычным массивом — для нечёткого поиска,
        /// которому нужен перебор. Перебирать массив строк в разы дешевле,
        /// чем ConcurrentDictionary через LINQ. Собирается вместе с индексом.
        /// </summary>
        string[] Keys(bool update = false);

        /// <summary>
        /// Ключи-кандидаты для подстрочного поиска по иглам a и b (любая может
        /// быть null) — надмножество совпадений, которое вызывающий дочищает тем
        /// же Contains. Триграммный префильтр вместо перебора всех ключей.
        /// Возвращает null, когда префильтр неприменим (индекс не построен или
        /// есть непустая игла короче 3 символов) — тогда перебирать все ключи.
        /// Порядок — по возрастанию индекса ключа (= порядок Keys()).
        /// </summary>
        IReadOnlyList<string> SubstringCandidates(string a, string b);

        void Rebuild();
    }
}
