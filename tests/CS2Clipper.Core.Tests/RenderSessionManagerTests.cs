using CS2Clipper.Core.Config;
using CS2Clipper.Core.Demos;
using CS2Clipper.Core.Recording;
using Xunit;

namespace CS2Clipper.Core.Tests;

public class RenderSessionManagerTests
{
    private static HighlightItem MakeHighlight() => new()
    {
        Id = "m1_r7_76561198000000000",
        MatchId = "m1",
        Round = 7,
        StartTick = 1000,
        EndTick = 1400,
        TickRate = 64.0,
        DemoPath = "replays/match730_1.dem",
    };

    [Fact]
    public void SessionTakeCfg_NeverQuits_AndDisablesQuitAfterPlayback()
    {
        var cfg = RenderSessionManager.BuildTakeCfg(MakeHighlight(), new AppSettings(),
            "replays/match730_1.dem", "take2.raw.mp4", supportsRange: true,
            demoQuitafterPlayback: 0, includeQuit: false);

        Assert.Contains("demo_quitafterplayback 0", cfg);
        Assert.DoesNotContain(" quit", cfg);
        Assert.Contains("playdemo \"replays/match730_1.dem\" start=1000 end=1400", cfg);
        Assert.Contains("--startmovie movie_ace_tmp/take2.raw.mp4", cfg);
    }

    [Fact]
    public void SingleTakeCfg_StillQuits_AndEnablesQuitAfterPlayback()
    {
        var cfg = RenderSessionManager.BuildTakeCfg(MakeHighlight(), new AppSettings(),
            "replays/match730_1.dem", "take1.raw.mp4", supportsRange: false,
            demoQuitafterPlayback: 1, includeQuit: true);

        Assert.Contains("demo_quitafterplayback 1", cfg);
        Assert.Contains("no_unique_dir quit", cfg);
        // Legacy (non-range) takes have no start=/end= args.
        Assert.DoesNotContain("start=1000", cfg);
    }

    [Fact]
    public void TakeCfg_AppliesCurrentSettings_NotStaleOnes()
    {
        var s = new AppSettings { Fps = 240, Hud = "off" };
        var cfg = RenderSessionManager.BuildTakeCfg(MakeHighlight(), s,
            "replays/match730_1.dem", "t.raw.mp4", supportsRange: true,
            demoQuitafterPlayback: 0, includeQuit: false);

        Assert.Contains("host_framerate 240", cfg);
        Assert.Contains("framerate 240", cfg);
        Assert.Contains("bitrate 45", cfg); // >=120 fps tier
    }

    [Fact]
    public void FreshManager_HasNoActiveSession()
    {
        using var mgr = new RenderSessionManager();
        Assert.False(mgr.HasActiveSession);
        Assert.Null(mgr.ProcessId);
        Assert.Null(mgr.SessionDemoDescription);
        Assert.False(mgr.OwnsProcess(12345));
        Assert.False(mgr.IsRecording);
    }

    [Fact]
    public void AppSettings_Clone_RoundTrips_SessionProps()
    {
        var s = new AppSettings { KeepCs2Open = false, SessionIdleMinutes = 5 };
        var clone = s.Clone();
        Assert.False(clone.KeepCs2Open);
        Assert.Equal(5, clone.SessionIdleMinutes);

        var def = new AppSettings();
        Assert.True(def.KeepCs2Open);
        Assert.Equal(30, def.SessionIdleMinutes);
    }

    [Fact]
    public void Compatibility_RequiresSameDemo_NotJustSameBuild()
    {
        const string csgo = @"C:\csgo";
        const string demoA = @"F:\demos\matchA.dem";
        const string demoB = @"F:\demos\matchB.dem";

        Assert.True(RenderSessionManager.IsCompatible(csgo, 1920, 1080, "low", demoA,
            csgo, 1920, 1080, "low", demoA));
        // Different demo with identical build/settings must NOT reuse the session.
        Assert.False(RenderSessionManager.IsCompatible(csgo, 1920, 1080, "low", demoA,
            csgo, 1920, 1080, "low", demoB));
        Assert.False(RenderSessionManager.IsCompatible(csgo, 1920, 1080, "low", demoA,
            csgo, 1920, 1080, "high", demoA));
        Assert.False(RenderSessionManager.IsCompatible(csgo, 1920, 1080, "low", demoA,
            csgo, 1280, 720, "low", demoA));
        Assert.False(RenderSessionManager.IsCompatible(csgo, 1920, 1080, "low", demoA,
            @"D:\other\csgo", 1920, 1080, "low", demoA));
        // Path comparison is case-insensitive (Windows).
        Assert.True(RenderSessionManager.IsCompatible(csgo, 1920, 1080, "low", demoA.ToLowerInvariant(),
            csgo, 1920, 1080, "low", demoA));
    }
}
