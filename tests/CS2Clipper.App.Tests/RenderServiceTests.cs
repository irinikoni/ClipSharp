using System.Text.Json;
using CS2Clipper.App;
using CS2Clipper.Core.Config;
using CS2Clipper.Core.Demos;
using CS2Clipper.Core.Recording;
using CS2Clipper.Core.Win32;
using Xunit;

namespace CS2Clipper.App.Tests;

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
