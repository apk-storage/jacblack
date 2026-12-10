using System;
using System.Collections.Generic;
using System.Linq;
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
    public void Догон_берёт_самые_раздаваемые_и_не_больше_доли_круга()
    {
        var очередь = new[] { 5, 900, 40, 0, 300, 12, 77 }
            .Select(s => new JacBlack.Models.Details.TorrentDetails { url = "u" + s, sid = s }).ToList();

        // Три учётки: (300 − 180) / 40 = 3 за круг.
        Assert.Equal(new[] { 900, 300, 77 }, KinozalSyncService.PickBacklog(очередь, 3).Select(t => t.sid));

        // Одна учётка: запаса нет, но догон не встаёт совсем — по одной.
        Assert.Equal(new[] { 900 }, KinozalSyncService.PickBacklog(очередь, 1).Select(t => t.sid));
        Assert.Empty(KinozalSyncService.PickBacklog(new List<JacBlack.Models.Details.TorrentDetails>(), 3));
    }

    [Fact]
    public void Страница_входа_отличается_от_листинга_и_заглушки()
    {
        // Заголовок и текст сняты через браузер обхода 10.12.2026.
        Assert.True(KinozalSyncService.IsLoginPage(
            "<html><head><title>Вход :: Кинозал.GURU</title></head><body>Чтобы просматривать страницы Кинозал.GURU, нужно зайти на сайт</body></html>"));
        Assert.False(KinozalSyncService.IsLoginPage(FixtureLoader.Read("Kinozal/browse_c8.html")));
        Assert.False(KinozalSyncService.IsLoginPage("<html><body>Сервер находится под высокой нагрузкой</body></html>"));
        Assert.False(KinozalSyncService.IsLoginPage(null));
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
