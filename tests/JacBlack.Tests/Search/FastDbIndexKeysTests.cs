using System;
using JacBlack.Application.Index;
using JacBlack.Infrastructure.Persistence;
using JacBlack.Models;
using Xunit;

namespace JacBlack.Tests.Search;

/// <summary>
/// Снимок ключей базы массивом (<c>FastDbIndex.Keys()</c>).
///
/// Нечёткий поиск перебирает подстроку по всем ключам. Поле под этот массив в
/// индексе было объявлено давно (замер 29.07.2026: перебор массива строк в
/// разы дешевле обхода ConcurrentDictionary через LINQ), но НЕ заполнялось —
/// перебор так и шёл по базе. Тест сторожит, что массив собирается одним
/// проходом с индексом половин и содержит запись, добавленную в базу.
/// </summary>
public class FastDbIndexKeysTests
{
    [Fact]
    public void Снимок_содержит_запись_и_согласован_с_индексом_половин()
    {
        // Имя нарочно уникальное: masterDb статичен и общий на весь прогон,
        // поэтому опираемся на вхождение своей записи, а не на размер снимка.
        const string name = "проба снимка ключей фастдб уникум 7f3a";
        string key = FileDB.KeyForTorrent(name, name);

        try
        {
            FileDB.masterDb[key] = new MasterDbShard { updateTime = DateTime.UtcNow };

            FastDbIndex.Default.Rebuild();

            string[] keys = FastDbIndex.Default.Keys();
            var index = FastDbIndex.Default.Get();

            Assert.Contains(key, keys);                 // запись попала в массив перебора
            foreach (string half in key.Split(':'))     // и в индекс половин, тем же проходом
                if (half.Length > 0)
                    Assert.Contains(key, index[half]);
        }
        finally
        {
            FileDB.RemoveKeyFromMasterDb(key);
        }
    }
}
