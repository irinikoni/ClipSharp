using ClipSharp.Core.Recording;
using Xunit;

namespace ClipSharp.Core.Tests;

public sealed class SteamStarterTests
{
    private static readonly TimeSpan Poll = TimeSpan.FromMilliseconds(1);

    [Fact]
    public async Task WhenSteamIsReady_NothingIsStarted()
    {
        await SteamStarter.EnsureReadyAsync(() => true, () => true, () => Assert.Fail("started"), null, TimeSpan.FromSeconds(5), Poll, default);
    }

    [Fact]
    public async Task WhenSteamIsClosed_ItIsStartedOnce_AndSignInIsAwaited()
    {
        int starts = 0, asked = 0;
        await SteamStarter.EnsureReadyAsync(() => starts > 0, () => ++asked > 3, () => starts++, null, TimeSpan.FromSeconds(5), Poll, default);
        Assert.Equal(1, starts);
        Assert.True(asked > 3);
    }

    [Fact]
    public async Task WhenNobodySignsIn_TheMessageSaysWhatToDo()
    {
        var e = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SteamStarter.EnsureReadyAsync(() => true, () => false, () => { }, null, TimeSpan.FromMilliseconds(20), Poll, default));
        Assert.Contains("sign in", e.Message);
    }
}
