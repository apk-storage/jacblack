using System;
using JacBlack.Infrastructure.Trackers.Kinozal;
using Xunit;

namespace JacBlack.Tests.Kinozal;

/// <summary>
/// Запасные учётки kinozal: 100 хешей в сутки на учётку, трекер выкладывает
/// 150–170 раздач — с одной учёткой в базу попадала треть (09.12.2026).
/// </summary>
public class KinozalAccountsTests
{
    static readonly DateTime Now = new DateTime(2026, 12, 9, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Свободная_основная_идёт_первой()
    {
        Assert.Equal(0, KinozalSyncService.NextAccount(new DateTime[8], 2, Now, 0));
    }

    [Fact]
    public void Исчерпанная_пропускается_до_срока()
    {
        var until = new DateTime[8];
        until[0] = Now.AddMinutes(10);
        Assert.Equal(1, KinozalSyncService.NextAccount(until, 2, Now, 0));

        // Срок вышел ровно сейчас — учётку пробуем снова.
        until[0] = Now;
        Assert.Equal(0, KinozalSyncService.NextAccount(until, 2, Now, 0));
    }

    [Fact]
    public void Все_исчерпаны_или_учётка_одна()
    {
        var until = new DateTime[8];
        until[0] = until[1] = Now.AddMinutes(10);
        Assert.Equal(-1, KinozalSyncService.NextAccount(until, 2, Now, 0));

        // Лишние ячейки массива — не учётки: дальше настроенных не ходим.
        Assert.Equal(-1, KinozalSyncService.NextAccount(new DateTime[8], 1, Now, 1));
    }
}
