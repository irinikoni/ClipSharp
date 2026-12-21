using System.Collections;
using System.Reflection;
using System.Text.Json;
using ClipSharp.Core.Config;
using ClipSharp.Core.Data;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Deps;
using ClipSharp.Core.Recording;
using Xunit;

namespace ClipSharp.Core.Tests;

public sealed class HighlightNudgeAndReviewTests
{
    [Fact]
    public void ApplyHighlightNudge_MultiCluster_AdjustsOuterSegmentsAndPreservesCuts()
    {
        var original = new HighlightItem
        {
            Id = "match1_r4_76561198000000001",
            MatchId = "match1",
            Round = 4,
            TickRate = 64.0,
            StartTick = 1000,
            EndTick = 5000,
            HasDeadTimeCut = true,
            Weapons = ["AK-47"],
            Tags = ["CLUTCH"],
            Segments =
            [
                new ClipSegment(1000, 1400),
                new ClipSegment(2800, 3200),
                new ClipSegment(4500, 5000),
            ],
        };

        var extended = DemoAnalyzer.ApplyHighlightNudge(original, preDeltaS: 2.0, postDeltaS: 3.0, maxTick: 10000);

        Assert.NotSame(original, extended);
        Assert.Equal(1000, original.StartTick);
        Assert.Equal(5000, original.EndTick);
        Assert.Equal(1000, original.Segments[0].StartTick);
        Assert.Equal(5000, original.Segments[^1].EndTick);

        Assert.Equal(3, extended.Segments.Count);
        Assert.Equal(new ClipSegment(872, 1400), extended.Segments[0]);
        Assert.Equal(new ClipSegment(2800, 3200), extended.Segments[1]);
        Assert.Equal(new ClipSegment(4500, 5192), extended.Segments[2]);
        Assert.Equal(872, extended.StartTick);
        Assert.Equal(5192, extended.EndTick);
        Assert.True(extended.HasDeadTimeCut);
        Assert.Equal(Math.Round(((1400 - 872) + (3200 - 2800) + (5192 - 4500)) / 64.0, 1), extended.EstDurationS);

        var trimmed = DemoAnalyzer.ApplyHighlightNudge(original, preDeltaS: -1.5, postDeltaS: -2.0, maxTick: 10000);

        Assert.Equal(3, trimmed.Segments.Count);
        Assert.Equal(new ClipSegment(1096, 1400), trimmed.Segments[0]);
        Assert.Equal(new ClipSegment(2800, 3200), trimmed.Segments[1]);
        Assert.Equal(new ClipSegment(4500, 4872), trimmed.Segments[2]);
        Assert.Equal(1096, trimmed.StartTick);
        Assert.Equal(4872, trimmed.EndTick);
    }

    [Fact]
    public void ApplyHighlightNudge_ClampsToZeroAndMaxTickAndPreventsInversion()
    {
        var single = new HighlightItem
        {
            Id = "match2_r1_76561198000000002",
            TickRate = 64.0,
            StartTick = 120,
            EndTick = 500,
            Segments = [new ClipSegment(120, 500)],
        };

        var expanded = DemoAnalyzer.ApplyHighlightNudge(single, preDeltaS: 25.0, postDeltaS: 25.0, maxTick: 600);
        Assert.Equal(0, expanded.StartTick);
        Assert.Equal(600, expanded.EndTick);
        Assert.Single(expanded.Segments);
        Assert.Equal(new ClipSegment(0, 600), expanded.Segments[0]);

        var shortClip = new HighlightItem
        {
            Id = "match2_r2_76561198000000002",
            TickRate = 64.0,
            StartTick = 1000,
            EndTick = 1128,
            Segments = [new ClipSegment(1000, 1128)],
        };

        var bothNegative = DemoAnalyzer.ApplyHighlightNudge(shortClip, preDeltaS: -25.0, postDeltaS: -25.0, maxTick: 2000);
        Assert.InRange(bothNegative.StartTick, 0, 1999);
        Assert.InRange(bothNegative.EndTick, bothNegative.StartTick + 1, 2000);
        Assert.Single(bothNegative.Segments);
        Assert.Equal(new ClipSegment(bothNegative.StartTick, bothNegative.EndTick), bothNegative.Segments[0]);

        var preOnlyNegative = DemoAnalyzer.ApplyHighlightNudge(shortClip, preDeltaS: -10.0, postDeltaS: 0.0, maxTick: 2000);
        Assert.Equal(1128, preOnlyNegative.EndTick);
        Assert.Equal(1127, preOnlyNegative.StartTick);

        var postOnlyNegative = DemoAnalyzer.ApplyHighlightNudge(shortClip, preDeltaS: 0.0, postDeltaS: -10.0, maxTick: 2000);
        Assert.Equal(1000, postOnlyNegative.StartTick);
        Assert.Equal(1001, postOnlyNegative.EndTick);

        var nonFinite = DemoAnalyzer.ApplyHighlightNudge(shortClip, preDeltaS: double.NaN, postDeltaS: double.PositiveInfinity, maxTick: 2000);
        Assert.Equal(1000, nonFinite.StartTick);
        Assert.Equal(1128, nonFinite.EndTick);

        var deltaCapped = DemoAnalyzer.ApplyHighlightNudge(
            new HighlightItem { TickRate = 64.0, StartTick = 2000, EndTick = 3000, Segments = [] },
            preDeltaS: 30.0,
            postDeltaS: 30.0,
            maxTick: 10000);
        Assert.Equal(2000 - (int)Math.Round(15.0 * 64.0), deltaCapped.StartTick);
        Assert.Equal(3000 + (int)Math.Round(15.0 * 64.0), deltaCapped.EndTick);

        var multiExtreme = new HighlightItem
        {
            TickRate = 64.0,
            StartTick = 1000,
            EndTick = 5000,
            HasDeadTimeCut = true,
            Segments =
            [
                new ClipSegment(1000, 1200),
                new ClipSegment(2500, 2900),
                new ClipSegment(4800, 5000),
            ],
        };
        var multiShrunk = DemoAnalyzer.ApplyHighlightNudge(multiExtreme, preDeltaS: -10.0, postDeltaS: -10.0, maxTick: 6000);
        Assert.Equal(3, multiShrunk.Segments.Count);
        Assert.Equal(new ClipSegment(1199, 1200), multiShrunk.Segments[0]);
        Assert.Equal(new ClipSegment(2500, 2900), multiShrunk.Segments[1]);
        Assert.Equal(new ClipSegment(4800, 4801), multiShrunk.Segments[2]);
        Assert.Equal(1199, multiShrunk.StartTick);
        Assert.Equal(4801, multiShrunk.EndTick);

        var badTickRate = DemoAnalyzer.ApplyHighlightNudge(
            new HighlightItem { TickRate = 0, StartTick = 500, EndTick = 1000 },
            preDeltaS: 1.0,
            postDeltaS: 1.0,
            maxTick: 5000);
        Assert.Equal(500 - 64, badTickRate.StartTick);
        Assert.Equal(1000 + 64, badTickRate.EndTick);
    }

    [Fact]
    public void ReviewVariant_DisablesBlurWithoutChangingResolution()
    {
        var def = VariantDefinitions.All.SingleOrDefault(v => v.Id == "review");
        Assert.NotNull(def);
        Assert.False(def!.ReusesRawCapture);

        var baseSettings = new AppSettings
        {
            Blur = true,
            BlurAmount = 0.6,
            RenderRes = "1280x960",
            Stretch = "1440x1080",
            Fps = 120,
            BlurOutputFps = 60,
        };

        var review = VariantDefinitions.ApplyVariantOverrides(baseSettings, "review");

        Assert.False(review.Blur);
        Assert.True(baseSettings.Blur);
        Assert.Equal("1280x960", review.RenderRes);
        Assert.Equal("1440x1080", review.Stretch);
        Assert.Equal(120, review.Fps);
        Assert.Equal(60, review.BlurOutputFps);
        Assert.Null(VariantDefinitions.BuildExtraFfmpegVideoFilter("review"));
        Assert.Null(VariantDefinitions.BuildExtraFfmpegAudioFilter("review"));
    }

    [Fact]
    public void HighlightNudge_ClampsAndRoundTripsViaCoreJsonContext()
    {
        var clamped = new HighlightNudge(-25.0, 25.0).Clamped();
        Assert.Equal(-10.0, clamped.PreDeltaS);
        Assert.Equal(15.0, clamped.PostDeltaS);

        var nonFinite = new HighlightNudge(double.NaN, double.NegativeInfinity).Clamped();
        Assert.Equal(0.0, nonFinite.PreDeltaS);
        Assert.Equal(0.0, nonFinite.PostDeltaS);

        var settings = new AppSettings();
        settings.HighlightNudges["match1_r4_76561198000000001"] = new HighlightNudge(2.0, -2.0);
        var json = JsonSerializer.Serialize(settings, CoreJsonContext.Default.AppSettings);
        Assert.Contains("\"highlight_nudges\"", json);

        var loaded = JsonSerializer.Deserialize(json, CoreJsonContext.Default.AppSettings);
        Assert.NotNull(loaded);
        Assert.True(loaded!.HighlightNudges.TryGetValue("match1_r4_76561198000000001", out var roundTripped));
        Assert.Equal(2.0, roundTripped!.PreDeltaS);
        Assert.Equal(-2.0, roundTripped.PostDeltaS);
    }

    [Fact]
    public void RenderQueue_TransientReviewBatch_SkipsMatchFinalizationAndPreservesRetryFlag()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2_review_skip_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var dbPath = Path.Combine(tmp, "ledger.db");
            var demPath = Path.Combine(tmp, "restored.dem");
            File.WriteAllText(demPath, "demo");
            using var ledger = new MatchLedgerStore(dbPath);
            ledger.UpsertMatch(new MatchRecord(
                MatchId: "vaulted_match",
                SteamId64: null,
                ShareCode: null,
                Source: "local",
                PlayedAtUtc: 1700000000,
                MapName: "de_mirage",
                NetworkProtocol: 14202,
                Status: "kept",
                BestScore: 50,
                BestKills: 3,
                BestTagsJson: "[]",
                DemPath: null,
                SummaryJson: null));

            var recorder = new ClipRecorderService(new DependencyService(), ledger, archiveDemosDir: tmp);
            var queue = new RenderQueueService(recorder);

            var stateType = typeof(RenderQueueService).GetNestedType("MatchRenderState", BindingFlags.NonPublic)!;
            var dictType = typeof(Dictionary<,>).MakeGenericType(typeof(string), stateType);
            var dict = (IDictionary)Activator.CreateInstance(dictType, [StringComparer.OrdinalIgnoreCase])!;

            object MakeState(bool skipFinalization)
            {
                var st = Activator.CreateInstance(stateType)!;
                stateType.GetProperty("Highlight")!.SetValue(st, new HighlightItem { MatchId = "vaulted_match", DemoPath = demPath });
                stateType.GetProperty("Remaining")!.SetValue(st, 1);
                stateType.GetProperty("SkipMatchFinalization")!.SetValue(st, skipFinalization);
                return st;
            }

            var completeMethod = typeof(RenderQueueService).GetMethod("CompleteVariant", BindingFlags.NonPublic | BindingFlags.Instance)!;

            dict["id:vaulted_match"] = MakeState(skipFinalization: true);
            completeMethod.Invoke(queue, [dict, "id:vaulted_match", true, new AppSettings { DeleteDemoAfterRender = false }, CancellationToken.None]);

            var afterReview = ledger.GetMatch("vaulted_match");
            Assert.NotNull(afterReview);
            Assert.Equal("kept", afterReview!.Status);
            Assert.Null(afterReview.DemPath);

            var retryMethod = typeof(RenderQueueService).GetMethod("RecordRetryItems", BindingFlags.NonPublic | BindingFlags.Instance)!;
            var retryItems = new List<RenderRequestItem>
            {
                new() { Highlight = new HighlightItem { Id = "death1" }, Variants = ["review"], DisableAutoCut = true, SkipMatchFinalization = true },
            };
            var indexes = new List<List<(string Variant, int Index)>> { new() { ("review", 0) } };
            retryMethod.Invoke(queue, [retryItems, indexes, new HashSet<int>(), new HashSet<int> { 0 }, false]);
            var failed = queue.GetLastFailedItems();
            Assert.Single(failed);
            Assert.True(failed[0].SkipMatchFinalization);
            Assert.True(failed[0].DisableAutoCut);

            dict["id:vaulted_match"] = MakeState(skipFinalization: false);
            completeMethod.Invoke(queue, [dict, "id:vaulted_match", true, new AppSettings { DeleteDemoAfterRender = false }, CancellationToken.None]);

            var afterNormal = ledger.GetMatch("vaulted_match");
            Assert.NotNull(afterNormal);
            Assert.Equal("rendered", afterNormal!.Status);
            Assert.Equal(demPath, afterNormal.DemPath);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tmp, true); } catch { }
        }
    }
}
