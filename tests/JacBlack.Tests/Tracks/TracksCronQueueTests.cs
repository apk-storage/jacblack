using System;
using System.Linq;
using JacBlack.Infrastructure.Tracks;
using JacBlack.Models.Details;
using Xunit;

namespace JacBlack.Tests.Tracks;

public class TracksCronQueueTests
{
    static TorrentDetails T(string hash, int sid, int minutesAgo, string url) => new()
    {
        magnet = $"magnet:?xt=urn:btih:{hash}",
        sid = sid,
        updateTime = new DateTime(2026, 12, 31, 12, 0, 0, DateTimeKind.Utc).AddMinutes(-minutesAgo),
        url = url
    };

    const string A = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    const string B = "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    const string C = "cccccccccccccccccccccccccccccccccccccccc";

    [Fact]
    public void BuildQueue_orders_by_seeders_not_by_update_time()
    {
        var q = TracksCron.BuildQueue(new[]
        {
            T(A, sid: 3, minutesAgo: 1, url: "a"),     // самая свежая, но сидов мало
            T(B, sid: 900, minutesAgo: 500, url: "b"),
            T(C, sid: 0, minutesAgo: 2, url: "c")
        });

        Assert.Equal(new[] { "b", "a", "c" }, q.Select(t => t.url));
    }

    [Fact]
    public void BuildQueue_one_entry_per_infohash_with_max_seeders()
    {
        var q = TracksCron.BuildQueue(new[]
        {
            T(A, sid: 0, minutesAgo: 1, url: "rutor"),     // свежее, но сиды неизвестны
            T(A.ToUpperInvariant(), sid: 40, minutesAgo: 60, url: "rutracker"),
            T(B, sid: 10, minutesAgo: 5, url: "b")
        });

        Assert.Equal(new[] { "rutracker", "b" }, q.Select(t => t.url));
    }

    [Fact]
    public void BuildQueue_equal_seeders_fresh_first_and_empty_is_empty()
    {
        var q = TracksCron.BuildQueue(new[]
        {
            T(A, sid: 5, minutesAgo: 30, url: "old"),
            T(B, sid: 5, minutesAgo: 3, url: "new")
        });

        Assert.Equal(new[] { "new", "old" }, q.Select(t => t.url));
        Assert.Empty(TracksCron.BuildQueue(Array.Empty<TorrentDetails>()));
    }
}
