using System;
using System.Collections.Generic;
using System.Linq;
using JacBlack.Application.Index;
using JacBlack.Infrastructure.Persistence;
using JacBlack.Models;
using Xunit;

namespace JacBlack.Tests.Search;

/// <summary>
/// Триграммный префильтр нечёткого поиска (<c>FastDbIndex.SubstringCandidates</c>).
///
/// Префильтр сужает перебор с ~900k ключей до кандидатов по редкой триграмме, но
/// результат обязан СОВПАДАТЬ с полным сканом — тем же Contains и в том же
/// порядке (иначе Take(maxreadfile) выбрал бы другой срез). Тест сторожит
/// идентичность: набор, порядок, подстрока в середине слова, объединение двух
/// игл, и откат на полный скан у короткой иглы.
/// </summary>
public class FastDbIndexTrigramTests
{
    [Fact]
    public void Префильтр_совпадает_с_полным_сканом_по_набору_и_порядку()
    {
        var names = new (string n, string o)[]
        {
            ("матрица тригран проба kq7f3", "the matrix trigram probe kq7f3"),
            ("перезагрузка тригран проба kq8b2", "matrix reloaded probe kq8b2"),
            ("совсем другое кино проба kq9c4", "totally different movie kq9c4"),
        };
        var keys = names.Select(x => FileDB.KeyForTorrent(x.n, x.o)).ToArray();

        try
        {
            foreach (var k in keys)
                FileDB.masterDb[k] = new MasterDbShard { updateTime = DateTime.UtcNow };

            FastDbIndex.Default.Rebuild();
            string[] all = FastDbIndex.Default.Keys();

            string half0 = keys[0].Split(':')[0];   // нормализованное имя (без разделителя)
            string half1 = keys[0].Split(':')[1];   // нормализованное оригинальное имя

            // Иглы ≥3, целиком внутри одной половины (не пересекают ':').
            var needles = new[]
            {
                half0.Substring(0, 6),                              // начало имени
                half0.Substring(half0.Length / 2, 4),               // середина слова
                half1.Substring(Math.Max(0, half1.Length - 7), 7),  // хвост оригинального имени
                "kq9c4absent",                                      // заведомо отсутствующая
            };

            foreach (var needle in needles)
            {
                var expected = all.Where(k => k.Contains(needle, StringComparison.Ordinal)).ToList();
                IReadOnlyList<string> cand = FastDbIndex.Default.SubstringCandidates(needle, null);

                Assert.NotNull(cand); // игла ≥3 и индекс построен → префильтр применим
                var got = cand.Where(k => k.Contains(needle, StringComparison.Ordinal)).ToList();

                Assert.Equal(expected, got); // тот же набор И тот же порядок
            }

            // Короткая игла (<3) — префильтр неприменим, честный полный скан.
            Assert.Null(FastDbIndex.Default.SubstringCandidates("ab", null));

            // Две иглы (OR) — объединение, без потерь и в порядке массива.
            string nA = half0.Substring(0, 5);
            string nB = keys[2].Split(':')[0].Substring(0, 5);

            var exp2 = all.Where(k =>
                k.Contains(nA, StringComparison.Ordinal) || k.Contains(nB, StringComparison.Ordinal)).ToList();
            IReadOnlyList<string> cand2 = FastDbIndex.Default.SubstringCandidates(nA, nB);

            Assert.NotNull(cand2);
            var got2 = cand2.Where(k =>
                k.Contains(nA, StringComparison.Ordinal) || k.Contains(nB, StringComparison.Ordinal)).ToList();

            Assert.Equal(exp2, got2);
        }
        finally
        {
            foreach (var k in keys)
                FileDB.RemoveKeyFromMasterDb(k);
        }
    }
}
