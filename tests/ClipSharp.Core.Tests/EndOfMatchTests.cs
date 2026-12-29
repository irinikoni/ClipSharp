using ClipSharp.Core.Config;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Recording;
using Xunit;

namespace ClipSharp.Core.Tests;

public class EndOfMatchTests
{
    private const ulong Sid = 76561198000000001UL;

    private static KillInfo Kill(int tick) => new(
        Tick: tick, TimeS: 0, GapS: 0, AttackerSlot: 0, AttackerSteamId64: Sid, Attacker: "a",
        VictimSlot: 1, Victim: "v", Weapon: "awp", Headshot: false, ThruSmoke: false, NoScope: false,
        AttackerBlind: false, Penetrated: 0, AttackerInAir: false, Tags: []);

    private static ParsedRound Round(int number, int killTick, int endTick) =>
        new(number, killTick - 2000, killTick - 1500, endTick, 3, [Kill(killTick)], [], []);

    private static List<HighlightItem> Highlights(int playbackTicks, params ParsedRound[] rounds) =>
        DemoAnalyzer.ExtractHighlights(
            new ParsedMatch("d.dem", "m", "de_dust2", "Dust2", 64, playbackTicks, 0, 14202, 0, "",
                [new PlayerInfo(0, 1, "a", Sid, 1, false)], [.. rounds]), [Sid], minKills: 1);

    [Fact]
    public void AClipThatEndsTheMatch_RunsUntilTheCardsCanBeRead()
    {
        var clips = Highlights(20000, Round(1, 5000, 5000), Round(2, 10000, 10000));

        var last = clips.Single(h => h.Round == 2);
        Assert.Equal(10000 + 7 * 64, last.EndTick);
        Assert.Equal(last.EndTick, last.Segments[^1].EndTick);
        Assert.Equal((last.EndTick - last.StartTick) / 64.0, last.EstDurationS, 1);
        // an ordinary round keeps its short ending
        Assert.True(clips.Single(h => h.Round == 1).EndTick < 5000 + 3 * 64);
    }

    [Fact]
    public void AKillBeforeTheLastRoundIsOver_KeepsItsOwnEnding() =>
        Assert.True(Highlights(20000, Round(1, 10000, 12000)).Single().EndTick < 12000);

    [Fact]
    public void ADemoThatStopsEarly_IsNeverOverrun() =>
        Assert.Equal(10300, Highlights(10300, Round(1, 10000, 10000)).Single().EndTick);

    [Theory]
    [InlineData(120)]
    [InlineData(60)]
    public void InterfaceClock_FollowsTheMovieFrameRate(int fps)
    {
        var cmds = ClipRecorderService.BuildConvarList(new AppSettings { Fps = fps });
        Assert.Contains($"mirv_fix time framerate {fps}", cmds);
        Assert.Contains("mirv_fix time mode user", cmds);
    }
}
