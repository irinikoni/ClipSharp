using System.Text.Json;
using ClipSharp.App;
using ClipSharp.Core.Config;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Recording;
using ClipSharp.Core.Win32;
using Xunit;

namespace ClipSharp.App.Tests;

public sealed class RenderServiceTests
{
    [Fact]
    public void FindAcquisitionTarget_ReevaluatesBatchAfterEachCheckpoint()
    {
        var items = new[]
        {
            Item(14141, "needs_branch_1.41.4.1"),
            Item(14163, "needs_branch_1.41.6.7"),
        };
        var branches = Branches();

        Assert.Equal("1.41.4.1", RenderService.FindAcquisitionTarget(items, branches)?.Name);

        items[0].Highlight!.ProtocolStatus = "anchor_ready";
        Assert.Equal("1.41.6.7", RenderService.FindAcquisitionTarget(items, branches)?.Name);

        items[1].Highlight!.ProtocolStatus = "anchor_ready";
        Assert.Null(RenderService.FindAcquisitionTarget(items, branches));
    }

    [Fact]
    public void FindAcquisitionTarget_SkipsReadyItemsAndReturnsNullWhenNoCheckpointCanHelp()
    {
        var branches = Branches();
        Assert.Null(RenderService.FindAcquisitionTarget(
            [Item(14202, "live_ready"), Item(14141, "anchor_ready")], branches));
        Assert.Null(RenderService.FindAcquisitionTarget(
            [Item(14030, "incompatible")], branches));
    }

    [Fact]
    public void AcquisitionAttempts_MatchInvariantProtocolAndBranchKeys()
    {
        var target = new Cs2BetaBranch("1.41.4.1", 14141, "");
        using var attempted = JsonDocument.Parse("{\"acquisition_attempts\":[\"14141:1.41.4.1\",42,null]}");
        using var notAttempted = JsonDocument.Parse("{\"acquisition_attempts\":[\"14167:1.41.6.7\"]}");

        Assert.Equal("14141:1.41.4.1", RenderService.AcquisitionKey(target));
        Assert.True(RenderService.WasAcquisitionAttempted(attempted.RootElement, target));
        Assert.False(RenderService.WasAcquisitionAttempted(notAttempted.RootElement, target));
    }

    [Fact]
    public void ApplyRequestOverrides_DisableAutoCutClonesWithoutMutatingCurrentSettings()
    {
        var current = new AppSettings { AutoCutDeadTime = true, LeadSec = 7.0 };
        using var enabled = JsonDocument.Parse("{\"disable_auto_cut\":true}");
        var changed = RenderService.ApplyRequestOverrides(current, enabled.RootElement);

        Assert.NotSame(current, changed);
        Assert.False(changed.AutoCutDeadTime);
        Assert.True(current.AutoCutDeadTime);
        Assert.Equal(7.0, changed.LeadSec);

        using var disabled = JsonDocument.Parse("{\"disable_auto_cut\":false}");
        Assert.Same(current, RenderService.ApplyRequestOverrides(current, disabled.RootElement));
    }

    [Fact]
    public void BuildDeathClipHighlight_UsesReviewWindowAnd64TickFallback()
    {
        var parsed = new ParsedMatch(
            DemoPath: @"C:\demos\match.dem",
            MatchId: "match123",
            MapName: "de_mirage",
            MapDisplay: "Mirage",
            TickRate: 0,
            PlaybackTicks: 5000,
            PlaybackTimeS: 78.1,
            NetworkProtocol: 14202,
            MtimeUnix: 1700000000,
            MtimeStr: "2026-01-01 12:00",
            Players: [new PlayerInfo(2, 3, "Alice", 76561198000000009UL, 39724289, false)],
            Rounds: []);

        var h = RenderService.BuildDeathClipHighlight(parsed, 76561198000000009UL, round: 7, tick: 1000, "live_ready");
        Assert.Equal("Death R7", h.Label);
        Assert.Equal(1000 - 256, h.StartTick);
        Assert.Equal(1000 + 64, h.EndTick);
        Assert.Equal(64.0, h.TickRate);
        Assert.Equal(["review"], h.SuggestedVariants);
        Assert.Single(h.Segments);
        Assert.Equal(new ClipSegment(744, 1064), h.Segments[0]);
        Assert.Equal("Alice", h.PlayerName);
        Assert.Equal(3, h.PlayerSpecSlot);

        var clamped = RenderService.BuildDeathClipHighlight(parsed, 76561198000000009UL, round: 1, tick: 50, "live_ready");
        Assert.Equal(0, clamped.StartTick);
        Assert.Equal(114, clamped.EndTick);

        var clampedHigh = RenderService.BuildDeathClipHighlight(parsed, 76561198000000009UL, round: 24, tick: 5000, "live_ready");
        Assert.Equal(5000 - 256, clampedHigh.StartTick);
        Assert.Equal(5000, clampedHigh.EndTick);
        Assert.True(clampedHigh.StartTick < clampedHigh.EndTick);
    }

    [Fact]
    public void ClampNudge_EnforcesBoundsAndDefaultsNonFiniteToZero()
    {
        var high = SettingsService.ClampNudge(99.0, 99.0);
        Assert.Equal(15.0, high.PreDeltaS);
        Assert.Equal(15.0, high.PostDeltaS);

        var low = SettingsService.ClampNudge(-99.0, -99.0);
        Assert.Equal(-10.0, low.PreDeltaS);
        Assert.Equal(-10.0, low.PostDeltaS);

        var bad = SettingsService.ClampNudge(double.NaN, double.PositiveInfinity);
        Assert.Equal(0.0, bad.PreDeltaS);
        Assert.Equal(0.0, bad.PostDeltaS);
    }

    private static RenderRequestItem Item(int protocol, string status) => new()
    {
        Highlight = new HighlightItem { NetworkProtocol = protocol, ProtocolStatus = status },
        Variants = ["live"],
    };

    private static List<Cs2BetaBranch> Branches() =>
    [
        new("1.41.2.9", 14129, "19-Jan-2026"),
        new("1.41.4.1", 14141, "19-Apr-2026"),
        new("1.41.6.7", 14167, "06-Jul-2026"),
        new("1.41.8.1", 14181, "21-Sep-2026"),
        new("1.42.0.0", 14200, ""),
        new("1.42.0.1", 14201, ""),
    ];
}
