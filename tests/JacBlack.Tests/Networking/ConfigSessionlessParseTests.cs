using JacBlack.Configuration;
using JacBlack.Models.AppConf;
using Xunit;

namespace JacBlack.Tests.Networking;

/// <summary>
/// Разбор флага flaresolverr.crawlSessionless из конфига.
///
/// Недостающее звено: 28.12.2026 активация sessionless провалилась вживую —
/// обход всё равно создавал сессию на byparr (invalid session id), хотя в
/// init.yaml стояло crawlSessionless: true. SessionlessRoutingTests проверяли
/// только ApplyRouting с явным флагом, а цепочку «конфиг -> настройка» — никто.
/// Эти тесты закрывают именно её: gata, что флаг доезжает до модели через
/// реальный загрузчик (YAML -> JSON -> Newtonsoft).
/// </summary>
public class ConfigSessionlessParseTests
{
    static FlareSolverrSettings Parse(string yaml)
    {
        var app = AppConfigurationLoader.TryParseConfigContent(yaml, "yaml", out var error);
        Assert.Null(error);
        Assert.NotNull(app);
        return app.flaresolverr;
    }

    [Fact]
    public void crawlSessionless_true_доезжает_до_модели()
    {
        var fs = Parse("flaresolverr:\n  enable: true\n  crawlSessionless: true\n");
        Assert.True(fs.crawlSessionless);
    }

    [Fact]
    public void crawlSessionless_с_инлайн_комментарием_как_в_скрипте_активации()
    {
        // Ровно так строку пишет jacblack-trackers-activate.sh.
        var fs = Parse("flaresolverr:\n  url: http://flaresolverr:8191/v1\n  crawlUrl: http://flaresolverr-crawl:8191/v1\n  crawlSessionless: true   # byparr не держит сессии\n");
        Assert.True(fs.crawlSessionless);
    }

    [Fact]
    public void без_флага_остаётся_false()
    {
        var fs = Parse("flaresolverr:\n  enable: true\n");
        Assert.False(fs.crawlSessionless);
    }
}
