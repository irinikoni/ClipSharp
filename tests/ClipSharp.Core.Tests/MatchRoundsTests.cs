using ClipSharp.Core.Demos;
using Xunit;

namespace ClipSharp.Core.Tests;

public sealed class MatchRoundsTests
{
    private const ulong Me = 76561198000000001, Other = 76561198000000002;

    private static KillInfo Kill(ulong attacker, int victimSlot) =>
        new(100, 1, 0, null, attacker, "a", victimSlot, "v", "ak47", false, false, false, false, 0, false, []);

    private static ParsedMatch Match(List<PlayerMatchStats>? stats) => new(
        "x.dem", "x", "de_mirage", "Mirage", 64, 1000, 10, null, 0, "",
        [new(1, 1, "me", Me, 1, false), new(2, 2, "other", Other, 2, false)],
        [new(2, 0, null, null, null, [Kill(Other, 1)], [], []), new(1, 0, null, null, null, [Kill(Me, 2), Kill(Me, 2)], [], [])],
        stats);

    [Fact]
    public void RoundsComeInOrder_WithMyKillsDeathsAndResults()
    {
        var rounds = MatchRounds.For(Match([new() { SteamId64 = Me, RoundLog = [new(1, true, 3), new(2, false, 3)] }]), Me);
        Assert.Equal([new RoundLine(1, 2, false, true, 3), new RoundLine(2, 0, true, false, 3)], rounds);
    }

    /// <summary>The scan keeps matches in memory this way, so the results must survive it.</summary>
    [Fact]
    public void TheMatchKeptInMemory_StillKnowsWhoWon_ButNotTheOtherStats()
    {
        var kept = MatchRounds.KeepOnlyRoundLogs(Match([new() { SteamId64 = Me, Kills = 20, RoundLog = [new(1, true, 3), new(2, false, 3)] }]));
        Assert.Equal([true, false], MatchRounds.For(kept, Me).Select(r => r.Won));
        Assert.Equal(0, kept.PlayerStats![0].Kills);
    }

    [Fact]
    public void KillingYourself_IsADeath_NotAKill()
    {
        var match = Match(null) with { Rounds = [new(1, 0, null, null, null, [Kill(Me, 1)], [], [])] };
        Assert.Equal([new RoundLine(1, 0, true, null, null)], MatchRounds.For(match, Me));
    }

    [Fact]
    public void WithoutARoundLog_TheResultIsUnknown_NotLost() =>
        Assert.All(MatchRounds.For(Match(null), Me), r => Assert.Null(r.Won));
}
