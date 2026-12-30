using System.Collections.Generic;
using JacBlack.Infrastructure.Networking;
using Xunit;

namespace JacBlack.Tests.Networking;

/// <summary>
/// Маршрутизация запроса к браузеру: сессия против sessionless.
///
/// byparr (Camoufox) не держит сессионный API FlareSolverr — на sessions.create
/// даёт invalid session id и ходит в пустой https:// (28.12.2026). В режиме
/// sessionless прокси обязан уходить ПРЯМО в запросе, а имя сессии — не
/// проставляться: сессии нет. На обычном FlareSolverr — наоборот.
/// </summary>
public class SessionlessRoutingTests
{
    const string Выход = "socks5://egress:1083";

    static Dictionary<string, object> Route(bool sessionless, string через)
    {
        var payload = new Dictionary<string, object> { ["cmd"] = "request.get" };
        CloudflareClearance.ApplyRouting(payload, sessionless, через);
        return payload;
    }

    [Fact]
    public void Sessionless_с_выходом_кладёт_proxy_без_session()
    {
        var p = Route(sessionless: true, через: Выход);

        Assert.False(p.ContainsKey("session"));
        var proxy = Assert.IsType<Dictionary<string, object>>(p["proxy"]);
        Assert.Equal(Выход, proxy["url"]);
    }

    [Fact]
    public void Sessionless_без_выхода_не_кладёт_ни_proxy_ни_session()
    {
        var p = Route(sessionless: true, через: null);

        Assert.False(p.ContainsKey("session"));
        Assert.False(p.ContainsKey("proxy"));
    }

    [Fact]
    public void С_сессией_кладёт_имя_сессии_без_proxy()
    {
        var p = Route(sessionless: false, через: Выход);

        Assert.False(p.ContainsKey("proxy"));
        Assert.Equal(CloudflareClearance.SessionNameFor(Выход), p["session"]);
    }

    [Fact]
    public void С_сессией_без_выхода_общее_имя()
    {
        var p = Route(sessionless: false, через: null);

        Assert.Equal(CloudflareClearance.SessionNameFor(null), p["session"]);
    }
}
