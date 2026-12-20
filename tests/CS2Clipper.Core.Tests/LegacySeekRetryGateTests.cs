using CS2Clipper.Core.Recording;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class LegacySeekRetryGateTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Retry_WithoutSkipNotification_UsesFiveSecondFallback()
    {
        var gate = new LegacySeekRetryGate();
        gate.OnCommandSent(T0);

        Assert.False(gate.ShouldRetry(T0.AddSeconds(4.9), 0, 46855, locked: false));
        Assert.True(gate.ShouldRetry(T0.AddSeconds(5), 0, 46855, locked: false));
    }

    [Fact]
    public void Retry_ActiveSkipWaitsSixtySecondsAndCommandResetRestartsWindow()
    {
        var gate = new LegacySeekRetryGate();
        gate.OnCommandSent(T0);
        gate.OnSkipStarted(T0.AddSeconds(1));

        Assert.False(gate.ShouldRetry(T0.AddSeconds(30), 0, 46855, locked: false));
        Assert.False(gate.ShouldRetry(T0.AddSeconds(60), 0, 46855, locked: false));
        Assert.True(gate.ShouldRetry(T0.AddSeconds(61), 0, 46855, locked: false));

        gate.OnCommandSent(T0.AddSeconds(61));
        gate.OnSkipStarted(T0.AddSeconds(62));
        Assert.False(gate.ShouldRetry(T0.AddSeconds(90), 0, 46855, locked: false));

        gate.OnSkipFinished();
        Assert.True(gate.ShouldRetry(T0.AddSeconds(68), 0, 46855, locked: false));
    }

    [Fact]
    public void Retry_StopsWhenLockedOrNearTarget()
    {
        var gate = new LegacySeekRetryGate();
        gate.OnCommandSent(T0);

        Assert.False(gate.ShouldRetry(T0.AddSeconds(10), 0, 46855, locked: true));
        Assert.False(gate.ShouldRetry(T0.AddSeconds(10), 46855 - 128, 46855, locked: false));
        Assert.False(gate.ShouldRetry(T0.AddSeconds(10), 46855, 46855, locked: false));
    }

    [Fact]
    public void InitialSeek_WaitsUntilPlaybackAdvancesPastSignon()
    {
        Assert.False(ClipRecorderService.ShouldSendInitialLegacySeek(0, 0));
        Assert.False(ClipRecorderService.ShouldSendInitialLegacySeek(0, 119901));
        Assert.True(ClipRecorderService.ShouldSendInitialLegacySeek(1, 119901));
        Assert.True(ClipRecorderService.ShouldSendInitialLegacySeek(75, 119901));
    }

    [Fact]
    public void SignonWait_HasBoundedTimeout()
    {
        Assert.False(ClipRecorderService.HasLegacySignonTimedOut(T0.AddSeconds(44.9), T0));
        Assert.True(ClipRecorderService.HasLegacySignonTimedOut(T0.AddSeconds(45), T0));
        Assert.Equal(TimeSpan.FromSeconds(45), ClipRecorderService.LegacySignonTimeout);
    }

    [Fact]
    public void LegacyPolling_ContinuesAfterPovLockUntilStopping()
    {
        Assert.True(ClipRecorderService.ShouldPollLegacyPlayback(supportsRange: false, legacyStopping: false, locked: false));
        Assert.True(ClipRecorderService.ShouldPollLegacyPlayback(supportsRange: false, legacyStopping: false, locked: true));
        Assert.False(ClipRecorderService.ShouldPollLegacyPlayback(supportsRange: false, legacyStopping: true, locked: true));
        Assert.False(ClipRecorderService.ShouldPollLegacyPlayback(supportsRange: true, legacyStopping: false, locked: false));
    }

    [Fact]
    public void FatalPlaybackError_RecognizesActualCs2FatalLineOnly()
    {
        Assert.True(ClipRecorderService.IsFatalPlaybackError(
            "12/19 06:52:22 [SteamAudio] Materials: Cannot find baked data file: maps\\de_inferno.custom.dimensions.\nFATAL ERROR: CopyNewEntity: invalid class index (208), out of range 0"));
        Assert.True(ClipRecorderService.IsFatalPlaybackError("fatal error: unable to read default keybinding configuration"));
        Assert.False(ClipRecorderService.IsFatalPlaybackError("Demo Skipping: skipping to demo tick 46855"));
        Assert.False(ClipRecorderService.IsFatalPlaybackError("Currently playing 0 of 119901 ticks"));
    }
}
