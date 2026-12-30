using System;
using System.Linq;
using JacBlack.Infrastructure.Trackers.Rutracker;
using Xunit;

namespace JacBlack.Tests.Rutracker;

/// <summary>
/// Разбор источников rutracker без браузера (ADR 0008): дамп keepers-API и Atom-фид.
/// У дампа в фикстуре столбцы нарочно идут НЕ в «каноническом» порядке (info_hash
/// первым) — чтобы поймать чтение по позиции вместо чтения по имени из "format".
/// </summary>
public class RutrackerApiParserTests
{
    [Fact]
    public void ParseForumDump_ReadsFieldsByName_NotByPosition()
    {
        var topics = RutrackerApiClient.ParseForumDump(FixtureLoader.Read("Rutracker/dump_sample.json"));

        Assert.Equal(3, topics.Count);

        var t = topics.Single(x => x.TopicId == 6938720);
        Assert.Equal("AABBCCDD00112233445566778899AABBCCDDEEFF", t.InfoHash);
        Assert.Equal(128, t.Seeders);
        Assert.Equal(7, t.Leechers);
        Assert.Equal(34359738368L, t.SizeBytes);
        Assert.Equal(2, t.Status);
        Assert.Equal(1795100000L, t.RegTime);

        // Нулевой пример: сидов нет, статус 0 — читается как 0, а не как сдвиг столбцов.
        var z = topics.Single(x => x.TopicId == 7001001);
        Assert.Equal(0, z.Seeders);
        Assert.Equal(0, z.Status);
        Assert.Equal("FFEEDDCCBBAA99887766554433221100FFEEDDCC", z.InfoHash);
    }

    [Fact]
    public void ParseForumDump_ErrorEnvelopeAndGarbage_YieldEmpty()
    {
        Assert.Empty(RutrackerApiClient.ParseForumDump("{\"error\":{\"code\":1,\"text\":\"Temporarily disabled\"}}"));
        Assert.Empty(RutrackerApiClient.ParseForumDump(""));
        Assert.Empty(RutrackerApiClient.ParseForumDump("not json"));
    }

    [Fact]
    public void ParseAtomFeed_ExtractsIdForumHashTitle_AndKeepsNoMagnetEntry()
    {
        var entries = RutrackerApiClient.ParseAtomFeed(FixtureLoader.Read("Rutracker/atom_f0_sample.xml"));

        Assert.Equal(3, entries.Count);

        var dune = entries.Single(x => x.TopicId == 6938720);
        Assert.Equal("2090", dune.ForumId);
        Assert.Equal("AABBCCDD00112233445566778899AABBCCDDEEFF", dune.InfoHash);
        Assert.StartsWith("magnet:?xt=urn:btih:", dune.Magnet);
        Assert.Contains("Дюна", dune.Title);
        Assert.Contains("[34.64 GB]", dune.Title); // хвост размера остаётся в сыром названии
        Assert.NotEqual(default, dune.Updated);

        var sev = entries.Single(x => x.TopicId == 7001001);
        Assert.Equal("1105", sev.ForumId);
        Assert.StartsWith("[Обновлено]", sev.Title); // префикс остаётся в сыром названии

        // Тема-обсуждение без торрента: запись есть, но магнета/хэша нет — отбор на стороне воркера.
        var talk = entries.Single(x => x.TopicId == 12345);
        Assert.Null(talk.Magnet);
        Assert.Null(talk.InfoHash);
    }

    [Fact]
    public void BuildFromFeedEntry_Movie_ParsesTitleAndFillsFields()
    {
        var upd = new DateTime(2026, 12, 20, 8, 0, 0, DateTimeKind.Utc);
        var e = new RutrackerApiClient.FeedEntry
        {
            TopicId = 6938720,
            ForumId = "2090", // кино в карте
            Title = "Дюна: Часть вторая / Dune: Part Two (Дени Вильнёв / Denis Villeneuve) [2024, США, фантастика, BDRemux 2160p] [34.64 GB]",
            Magnet = "magnet:?xt=urn:btih:AABBCCDD00112233445566778899AABBCCDDEEFF",
            Updated = upd
        };

        var t = RutrackerParser.BuildFromFeedEntry(e);

        Assert.NotNull(t);
        Assert.Equal("Дюна: Часть вторая", t.name);
        Assert.Equal("Dune: Part Two", t.originalname);
        Assert.Equal(2024, t.relased);
        Assert.Equal("34.64 GB", t.sizeName);       // хвост размера ушёл в отдельную колонку
        Assert.DoesNotContain("34.64 GB", t.title);  // и срезан из хранимого названия
        Assert.Contains("movie", t.types);
        Assert.Equal(e.Magnet, t.magnet);            // готовый магнет из фида, не строим заново
        Assert.Contains("viewtopic.php?t=6938720", t.url);
        Assert.Equal(upd, t.createTime);
    }

    [Fact]
    public void BuildFromFeedEntry_StripsUpdatedPrefixAndSize()
    {
        var e = new RutrackerApiClient.FeedEntry
        {
            TopicId = 7777,
            ForumId = "2090",
            Title = "[Обновлено] Довод / Tenet (Кристофер Нолан) [2020, США, фантастика, BDRip] [12.0 GB]",
            Magnet = "magnet:?xt=urn:btih:1111222233334444555566667777888899990000"
        };

        var t = RutrackerParser.BuildFromFeedEntry(e);

        Assert.NotNull(t);
        Assert.Equal("Довод", t.name);
        Assert.Equal("Tenet", t.originalname);
        Assert.Equal("12.0 GB", t.sizeName);
        Assert.DoesNotContain("[Обновлено]", t.title); // префикс срезан, иначе ключ шарда разъедется
        Assert.DoesNotContain("12.0 GB", t.title);
    }

    [Fact]
    public void BuildFromFeedEntry_RejectsUnknownForumAndNoMagnet()
    {
        // форума нет в карте
        Assert.Null(RutrackerParser.BuildFromFeedEntry(new RutrackerApiClient.FeedEntry
        {
            TopicId = 1, ForumId = "999999",
            Title = "Что-то [2024] [1 GB]", Magnet = "magnet:?xt=urn:btih:" + new string('a', 40)
        }));

        // нет магнета (тема-обсуждение) — нечего отдавать рою
        Assert.Null(RutrackerParser.BuildFromFeedEntry(new RutrackerApiClient.FeedEntry
        {
            TopicId = 2, ForumId = "2090",
            Title = "Фильм / Film (Реж) [2024, США, драма, BDRip] [1 GB]", Magnet = null
        }));
    }

    // Фикстуры ниже — обрезанные ЖИВЫЕ ответы rutracker (снято 30.12.2026), чтобы
    // парсеры ломались в тесте, если формат разойдётся с реальностью, а не у людей.

    [Fact]
    public void ParseAtomFeed_RealTrimmedFeed_ParsesEnclosureMagnetAndCategory()
    {
        var entries = RutrackerApiClient.ParseAtomFeed(FixtureLoader.Read("Rutracker/atom_f0_real.xml"));

        Assert.Equal(3, entries.Count);
        Assert.All(entries, e =>
        {
            Assert.StartsWith("magnet:?xt=urn:btih:", e.Magnet);     // магнет из атрибута href enclosure-ссылки
            Assert.Equal(40, e.InfoHash.Length);
            Assert.Matches("^[0-9]+$", e.ForumId);                    // форум из category term="f-NNN"
            Assert.True(e.TopicId > 0);                               // id из ссылки viewtopic.php?t=
            Assert.NotEqual(default, e.Updated);
        });

        var hd = entries.Single(x => x.TopicId == 6959457);
        Assert.Equal("2198", hd.ForumId);
        Assert.Equal("5D6163E5B5BF1DE4FE854D2BCBF47677880E1ECC", hd.InfoHash);
    }

    [Fact]
    public void ParseForumDump_RealTrimmedDump_ReadsByNamePastKeepersArrayColumn()
    {
        var topics = RutrackerApiClient.ParseForumDump(FixtureLoader.Read("Rutracker/dump_f2090_real.json"));

        Assert.Equal(3, topics.Count);

        // keepers (столбец 5) — сам массив; чтение по имени не должно за него цепляться.
        var t = topics.Single(x => x.TopicId == 75296);
        Assert.Equal(2, t.Status);
        Assert.Equal(3, t.Seeders);
        Assert.Equal(0, t.Leechers);
        Assert.Equal(683378688L, t.SizeBytes);
        Assert.Equal(1159474312L, t.RegTime);
        Assert.Equal("DDCBB35B27A7604AD7864B5AF21B56BCA63413F0", t.InfoHash);
    }

    [Fact]
    public void BuildSeedMap_MergesDumps_LastWinsByTopicId()
    {
        var real = RutrackerApiClient.ParseForumDump(FixtureLoader.Read("Rutracker/dump_f2090_real.json"));
        // второй «дамп» с той же темой 75296, но другими сидами — должен победить.
        var over = new[] { new RutrackerApiClient.DumpTopic { TopicId = 75296, Seeders = 99, Leechers = 7 } };

        var map = RutrackerDumpSeeds.BuildMap(new[] { real, over });

        Assert.Equal(3, map.Count);                 // 75296, 276562, 108703
        Assert.Equal((99, 7), map[75296]);          // поздний дамп перезаписал
        Assert.Equal((5, 0), map[276562]);
        Assert.Equal((3, 0), map[108703]);
    }
}
