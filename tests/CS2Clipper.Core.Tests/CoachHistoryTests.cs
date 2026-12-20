using CS2Clipper.Core.Data;
using CS2Clipper.Core.Demos;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class CoachHistoryTests
{
    private const ulong Sid = 76561198000000001UL;

    [Theory]
    [InlineData("003860067113142059054_0000000046_34681", 1797483821L)] // app-created archive name
    [InlineData("003806380612500062921_1234567890_18", 1772484096L)]
    [InlineData("match730_003806380612500062921_0565021056_455", 1772484096L)]
    public void TryGetMatchUnixTime_Decodes_Embedded_Time(string id, long expected) =>
        Assert.Equal(expected, DemoAnalyzer.TryGetMatchUnixTime(id));

    [Theory]
    [InlineData("my_pov_recording")]
    [InlineData("")]
    [InlineData("000000000000000000001_1_1")]
    public void TryGetMatchUnixTime_Rejects_NonMatch_Ids(string id) =>
        Assert.Null(DemoAnalyzer.TryGetMatchUnixTime(id));

    private static PlayerMatchStats Row(string id, long ts, string map = "de_mirage") => new()
    {
        MatchId = id, SteamId64 = Sid, PlayerName = "p", Map = map, PlayedAtUtc = ts, RoundsPlayed = 20, Kills = 10,
    };

    [Fact]
    public void Ledger_Filters_By_Date_Range_And_Lists_Discarded_Without_Stats()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "coachhist_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "ledger.db"));
            ledger.UpsertPlayerMatchStats([Row("a", 1000), Row("b", 2000), Row("c", 3000, "de_nuke")]);

            Assert.Equal(3, ledger.ListPlayerMatchStats(Sid, limit: 5000).Count);
            Assert.Equal(["c", "b"], ledger.ListPlayerMatchStats(Sid, fromUnix: 1500).Select(s => s.MatchId));
            Assert.Equal(["b"], ledger.ListPlayerMatchStats(Sid, fromUnix: 1500, toUnix: 2500).Select(s => s.MatchId));
            Assert.Equal(["c"], ledger.ListPlayerMatchStats(Sid, mapFilter: "de_nuke", toUnix: 9999).Select(s => s.MatchId));
            Assert.Equal(new HashSet<string> { "a", "b", "c" }, ledger.ListCoachedMatchIds());

            ledger.UpsertMatch(new MatchRecord("gone", Sid, "CSGO-aaaaa-bbbbb-ccccc-ddddd-eeeee", "valve", 5000, "de_inferno", 1, "discarded", 0, 0, "[]", null, null));
            ledger.UpsertMatch(new MatchRecord("b", Sid, "CSGO-fffff-bbbbb-ccccc-ddddd-eeeee", "valve", 5000, "de_mirage", 1, "discarded", 0, 0, "[]", null, null));
            ledger.UpsertMatch(new MatchRecord("old", Sid, "CSGO-ggggg-bbbbb-ccccc-ddddd-eeeee", "valve", 10, "de_mirage", 1, "discarded", 0, 0, "[]", null, null));
            var missing = ledger.ListDiscardedMatchesMissingCoachStats(Sid, sinceUnix: 100);
            Assert.Equal(["gone"], missing.Select(m => m.MatchId));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void Ledger_Repairs_Mtime_Dates_From_Match_Id()
    {
        var tmp = Path.Combine(Path.GetTempPath(), "coachfix_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tmp);
        var db = Path.Combine(tmp, "ledger.db");
        try
        {
            const string id = "003860067113142059054_0000000046_34681";
            using (var ledger = new MatchLedgerStore(db))
                ledger.UpsertPlayerMatchStats([Row(id, 1797600000)]); // copy-day mtime, ~1.4 days late
            using (var reopened = new MatchLedgerStore(db))
                Assert.Equal(1797483821L, reopened.ListPlayerMatchStats(Sid).Single().PlayedAtUtc);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tmp, true); } catch { }
        }
    }
}
