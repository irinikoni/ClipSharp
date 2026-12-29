using ClipSharp.Core.Recording;
using Xunit;

namespace ClipSharp.Core.Tests;

public class InputOverlayTests
{
    private static InputSample S(int tick, InputKeys keys) => new(tick, keys);

    [Fact]
    public void Build_MapsTicksToClipSeconds_AndKeepsOnlyChanges()
    {
        var track = InputTrackBuilder.Build(
            [S(990, InputKeys.W), S(1064, InputKeys.W | InputKeys.A), S(1065, InputKeys.W | InputKeys.A), S(1128, InputKeys.None)],
            [new ClipSpan(1000, 3)], 64, 1);

        Assert.Equal(
            [new InputChange(0, (int)InputKeys.W), new InputChange(1, (int)(InputKeys.W | InputKeys.A)), new InputChange(2, 0)],
            track.Changes);
    }

    [Fact]
    public void Build_JoinsCutParts_OneAfterAnother()
    {
        var track = InputTrackBuilder.Build(
            [S(100, InputKeys.W), S(164, InputKeys.None), S(1000, InputKeys.D), S(1064, InputKeys.None)],
            [new ClipSpan(100, 2), new ClipSpan(1000, 2)], 64, 1);

        Assert.Equal(
            [new InputChange(0, (int)InputKeys.W), new InputChange(1, 0), new InputChange(2, (int)InputKeys.D), new InputChange(3, 0)],
            track.Changes);
    }

    [Fact]
    public void Build_HalfSpeed_DoublesTimes()
    {
        var track = InputTrackBuilder.Build([S(0, InputKeys.None), S(64, InputKeys.Jump), S(128, InputKeys.None)],
            [new ClipSpan(0, 3)], 64, 2);

        Assert.Equal([new InputChange(2, (int)InputKeys.Jump), new InputChange(4, 0)], track.Changes);
    }

    [Fact]
    public void Build_ATapOfOneTick_StaysLitLongEnoughToSee()
    {
        var track = InputTrackBuilder.Build(
            [S(0, InputKeys.None), S(64, InputKeys.Attack), S(65, InputKeys.None)], [new ClipSpan(0, 3)], 64, 1);

        Assert.Equal([new InputChange(1, (int)InputKeys.Attack), new InputChange(1.1, 0)], track.Changes);
    }

    [Fact]
    public void Slice_ShiftsACutClipsKeys()
    {
        var track = new InputTrack(1, [new(0, 1), new(2, 2), new(5, 0)]);

        Assert.Equal([new InputChange(0, 1), new InputChange(1, 2)], track.Slice(1, 4).Changes);
    }

    [Fact]
    public void Sidecar_RoundTrips_AndABadFileIsIgnored()
    {
        var dir = Directory.CreateTempSubdirectory("keys").FullName;
        try
        {
            var clip = Path.Combine(dir, "a.mp4");
            new InputTrack(1, [new(0.5, 3)]).Save(clip);
            Assert.Equal(Path.Combine(dir, "a.keys.json"), InputTrack.PathFor(clip));
            Assert.Equal([new InputChange(0.5, 3)], InputTrack.Load(clip)!.Changes);

            File.WriteAllText(InputTrack.PathFor(clip), "not json");
            Assert.Null(InputTrack.Load(clip));
            File.WriteAllText(InputTrack.PathFor(clip), "{\"v\":99,\"changes\":[]}");
            Assert.Null(InputTrack.Load(clip));
            Assert.Null(InputTrack.Load(Path.Combine(dir, "none.mp4")));
        }
        finally { Directory.Delete(dir, true); }
    }

    [Fact]
    public void Ass_LightsAKeyOnlyWhileItIsHeld()
    {
        var ass = InputOverlayAss.Build(new InputTrack(1, [new(1, (int)InputKeys.W), new(2.5, 0)]), 10);

        Assert.Contains("PlayResY: 1080", ass);
        // one lit plate for W, for exactly the held interval
        Assert.Single(ass.Split('\n'), l => l.StartsWith("Dialogue: 1,0:00:01.00,0:00:02.50,"));
        // the unlit board is there for the whole clip
        Assert.Contains("Dialogue: 0,0:00:00.00,0:00:10.00,", ass);
    }
}
