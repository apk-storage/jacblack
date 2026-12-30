using JacBlack.Application.Search;
using JacBlack.Models;
using Xunit;

namespace JacBlack.Tests.Search;

/// <summary>
/// Кеш результатов поиска включается НЕЗАВИСИМО от validHour. Раньше `validHour==0`
/// одновременно включал кеш результатов и снимал обрезку maxreadfile (чтение всех
/// шардов) — две разные вещи в одной настройке, из-за чего в проде (validHour=1)
/// кеш результатов был фактически выключен. Флаг cacheResults включает только кеш,
/// не трогая режим чтения шардов.
/// </summary>
public class CacheResultsFlagTests
{
    static Evercache C(bool enable, int validHour, bool cacheResults) =>
        new Evercache { enable = enable, validHour = validHour, cacheResults = cacheResults };

    [Fact]
    public void Прод_дефолт_validHour1_bez_flaga_ne_keshiruet()
        => Assert.False(JackettSearchService.ShouldCacheResults(C(true, 1, false)));

    [Fact]
    public void Flag_vklyuchaet_kesh_pri_validHour1()
        => Assert.True(JackettSearchService.ShouldCacheResults(C(true, 1, true)));

    [Fact]
    public void Staryi_rezhim_validHour0_keshiruet_bez_flaga()
        => Assert.True(JackettSearchService.ShouldCacheResults(C(true, 0, false)));

    [Fact]
    public void Vyklyuchennyi_evercache_ne_keshiruet_dazhe_s_flagom()
        => Assert.False(JackettSearchService.ShouldCacheResults(C(false, 0, true)));

    [Fact]
    public void Null_konfig_ne_padaet()
        => Assert.False(JackettSearchService.ShouldCacheResults(null));
}
