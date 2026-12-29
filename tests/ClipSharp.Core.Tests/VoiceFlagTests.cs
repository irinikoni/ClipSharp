using ClipSharp.Core.Demos;
using Xunit;

namespace ClipSharp.Core.Tests;

public class VoiceFlagTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Highlights_SayWhetherTheirDemoHasVoiceChat(bool hasVoice)
    {
        const ulong sid = 76561198000000001UL;
        var kills = Enumerable.Range(1, 3).Select(i => new KillInfo(
            Tick: 1000 + i * 100, TimeS: i, GapS: 0, AttackerSlot: 0, AttackerSteamId64: sid, Attacker: "a",
            VictimSlot: i, Victim: "v", Weapon: "ak47", Headshot: false, ThruSmoke: false, NoScope: false,
            AttackerBlind: false, Penetrated: 0, AttackerInAir: false, Tags: [])).ToList();
        var match = new ParsedMatch("d.dem", "m", "de_dust2", "Dust2", 64, 5000, 78, 14202, 0, "",
            [new PlayerInfo(0, 1, "a", sid, 1, false)],
            [new ParsedRound(1, 0, 500, 2000, 3, kills, [], [])],
            HasVoice: hasVoice);

        var highlight = Assert.Single(DemoAnalyzer.ExtractHighlights(match, [sid]));
        Assert.Equal(hasVoice, highlight.HasVoice);
    }
}
