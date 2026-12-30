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
}
