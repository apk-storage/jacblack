using System.Linq;
using JacBlack.Infrastructure.Trackers.Knaben;
using JacBlack.Models.tParse;
using Newtonsoft.Json;
using Xunit;

namespace JacBlack.Tests.Knaben;

/// <summary>
/// Снимок ответа api.knaben.org от 29.07.2026 (50 раздач).
///
/// Knaben — не трекер, а поисковая надстройка над чужими: TPB, 1337x, EZTV,
/// rutracker. Названия там приходят в «файловом» виде
/// (Some.Show.S01E02.2160p.WEB), и главная работа парсера — привести их
/// к имени и году, по которым потом ищет Лампа. Это и проверяем.
/// </summary>
public class KnabenParserFixtureTests
{
    static KnabenApiResponse Response()
        => JsonConvert.DeserializeObject<KnabenApiResponse>(FixtureLoader.Read("Knaben/api_page1.json"));

    [Fact]
    public void Ответ_разбирается_и_содержит_раздачи()
    {
        var response = Response();

        Assert.NotNull(response?.Hits);
        Assert.True(response.Hits.Count >= 10, $"ожидали хотя бы 10 раздач, получили {response.Hits?.Count}");
    }

    [Fact]
    public void Раздачи_раскладываются_в_записи()
    {
        var mapped = Response().Hits.Select(KnabenParser.MapToTorrentDetails).Where(t => t != null).ToList();

        Assert.NotEmpty(mapped);
        Assert.All(mapped, t =>
        {
            Assert.False(string.IsNullOrWhiteSpace(t.title), "пустой заголовок");
            Assert.Equal("knaben", t.trackerName);
        });
    }

    [Theory]
    [InlineData("Call the Midwife S15E08 1080p", "Call the Midwife")]
    [InlineData("War.Machine.2026.1080p.WEB", "War Machine")]
    [InlineData("Some.Movie.2019.2160p.HDR", "Some Movie")]
    [InlineData("The.Hobbit.An.Unexpected.Journey.2012.EXTENDED.1080p.BluRay.x264", "The Hobbit An Unexpected Journey")]
    [InlineData("The Hobbit An Unexpected Journey 2012 Extended 1080p ATVP WEB-DL DDPA 5 1 H", "The Hobbit An Unexpected Journey")]
    [InlineData("The Hobbit An Unexpected Journey Extended Cut 2012 720p WEB-DL R", "The Hobbit An Unexpected Journey")]
    [InlineData("The Hobbit An Unexpected Journey Ext (2012) 1080p 5.1 BrRip x264", "The Hobbit An Unexpected Journey")]
    [InlineData("The.Hobbit.An.Unexpected.Journey.2012.SWESUB.DVDRip.XviD.MP3-lit", "The Hobbit An Unexpected Journey")]
    [InlineData("Blade.Runner.2049.2017.1080p.BluRay.x264", "Blade Runner 2049")]
    [InlineData("1917.2019.1080p.BluRay", "1917")]
    [InlineData("2012.2009.720p.BluRay", "2012")]
    public void Из_файлового_названия_достаётся_имя(string raw, string expected)
    {
        var (name, _) = KnabenParser.ParseNameAndYear(raw);

        Assert.Equal(expected, name);
    }

    [Theory]
    [InlineData("War.Machine.2026.1080p.WEB", 2026)]
    [InlineData("Some.Movie.2019.2160p.HDR", 2019)]
    [InlineData("Blade.Runner.2049.2017.1080p.BluRay.x264", 2017)]
    [InlineData("1917.2019.1080p.BluRay", 2019)]
    [InlineData("1917.1080p.BluRay", 1917)]
    [InlineData("Call the Midwife S15E08 1080p", 0)]
    public void Из_файлового_названия_достаётся_год(string raw, int expected)
    {
        var (_, relased) = KnabenParser.ParseNameAndYear(raw);

        Assert.Equal(expected, relased);
    }

    [Fact]
    public void Допы_к_фильму_не_получают_название_фильма()
    {
        var (name, relased) = KnabenParser.ParseNameAndYear("The.Hobbit.An.Unexpected.Journey.2012.BONUS.The.Appendices.Pt-8");

        Assert.Equal(2012, relased);
        Assert.NotEqual("The Hobbit An Unexpected Journey", name);
    }

    [Fact]
    public void Имя_у_разобранных_записей_не_пустое()
    {
        var mapped = Response().Hits.Select(KnabenParser.MapToTorrentDetails).Where(t => t != null).ToList();

        // Имя — то, по чему запись потом найдётся в базе. Пустое имя
        // означает раздачу, которую никто никогда не увидит.
        Assert.All(mapped, t => Assert.False(string.IsNullOrWhiteSpace(t.name), $"пустое имя у «{t.title}»"));
    }

    [Fact]
    public void Пустое_название_не_роняет_разбор()
    {
        Assert.Equal((null, 0), KnabenParser.ParseNameAndYear(null));
        Assert.Equal((null, 0), KnabenParser.ParseNameAndYear(string.Empty));
        Assert.Equal((null, 0), KnabenParser.ParseNameAndYear("   "));

        // Запись без заголовка отбрасывается: искать её всё равно было бы нечем.
        Assert.Null(KnabenParser.MapToTorrentDetails(new KnabenHit { Title = null }));
    }
}
