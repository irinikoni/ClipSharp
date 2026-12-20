using CS2Clipper.Core.Demos;
using CS2Clipper.Core.Recording;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class RenderSessionAndExportTests
{
    private static RenderRequestItem Item(int? proto) =>
        new() { Highlight = new HighlightItem { Id = "h", NetworkProtocol = proto }, Variants = ["live"] };

    [Fact]
    public void Session_Closes_When_Queue_Empty_Or_Version_Changes()
    {
        Assert.True(RenderQueueService.ShouldCloseSessionAfter(Item(14141), null));
        Assert.True(RenderQueueService.ShouldCloseSessionAfter(Item(14141), Item(14137)));
        Assert.False(RenderQueueService.ShouldCloseSessionAfter(Item(14141), Item(14141)));
        Assert.False(RenderQueueService.ShouldCloseSessionAfter(Item(null), Item(null)));
    }

    [Fact]
    public void Exported_Variants_Match_Smart_Names_Including_Copies()
    {
        var h = new HighlightItem
        {
            Id = "m_r12_1", MatchId = "003806380612500062921_1841625625_388", MapDisplay = "Dust2", Round = 12,
            Label = "4K", PlayerName = "eirini", Weapons = ["AK-47"], ClutchWon = true, Clutch1vX = 4,
        };
        var live = ClipRecorderService.BuildSmartFileName(h, "live");
        var xray = ClipRecorderService.BuildSmartFileName(h, "xray");
        var xrayCopy = xray.Replace("_xray.mp4", "_copy3_xray.mp4");
        Assert.Contains("_copy3_xray", xrayCopy);

        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { live.ToUpperInvariant(), xrayCopy, "unrelated.mp4" };
        var found = ClipRecorderService.FindExportedVariants(h, names, ["live", "xray", "slowmo"]);
        Assert.Equal(["live", "xray"], found);

        Assert.Empty(ClipRecorderService.FindExportedVariants(h, new HashSet<string>(), ["live"]));
    }

    [Fact]
    public void Tight_Clips_Record_Only_Kill_Clusters()
    {
        var s = new CS2Clipper.Core.Config.AppSettings { AutoCutDeadTime = true };
        var h = new HighlightItem
        {
            Id = "h", StartTick = 100, EndTick = 6000, TickRate = 64, HasDeadTimeCut = true,
            Segments = [new ClipSegment(100, 900), new ClipSegment(3000, 3600), new ClipSegment(5200, 6000)],
        };
        Assert.True(ClipRecorderService.ShouldRecordSegmentsOnly(h, s, "live", null));
        Assert.False(ClipRecorderService.ShouldRecordSegmentsOnly(h, s, "slowmo", null));
        Assert.False(ClipRecorderService.ShouldRecordSegmentsOnly(h, s, "live", "keep_raw.mp4"));
        s.AutoCutDeadTime = false;
        Assert.False(ClipRecorderService.ShouldRecordSegmentsOnly(h, s, "live", null));

        var seg = ClipRecorderService.SegmentHighlight(h, h.Segments[1]);
        Assert.Equal((3000, 3600), (seg.StartTick, seg.EndTick));
        Assert.Single(seg.Segments);
        Assert.False(seg.HasDeadTimeCut);
        Assert.Equal(3, h.Segments.Count); // original untouched
        Assert.Equal(100, h.StartTick);
    }

    [Fact]
    public void End_Aligned_Trim_Uses_Raw_Minus_Cluster_Length()
    {
        var seg = new ClipSegment(14795, 15064); // 4.2 s at 64 tick
        Assert.Equal(1.947, ClipRecorderService.EndAlignedTrim(6.15, seg, 64)!.Value, 3);
        Assert.Null(ClipRecorderService.EndAlignedTrim(null, seg, 64));
        Assert.Null(ClipRecorderService.EndAlignedTrim(3.0, seg, 64));
    }
}
