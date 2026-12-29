using ClipSharp.Core.Config;
using Xunit;

namespace ClipSharp.Core.Tests;

public sealed class SettingsRecoveryTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("clip-settings").FullName;
    private string FilePath => Path.Combine(_dir, "settings.json");

    [Fact]
    public void AnUnreadableFile_IsKeptAndReported()
    {
        File.WriteAllText(FilePath, "{ \"quality\": 14, ");
        var store = new SettingsStore(FilePath);
        store.Save(store.Current);

        Assert.True(store.RecoveredFromCorruptFile);
        Assert.Contains("\"quality\": 14", File.ReadAllText(FilePath + ".bad"));
    }

    [Fact]
    public void AReadableFile_IsNotReported()
    {
        new SettingsStore(FilePath).Save(new AppSettings { Quality = 14 });
        var store = new SettingsStore(FilePath);
        Assert.False(store.RecoveredFromCorruptFile);
        Assert.Equal(14, store.Current.Quality);
        Assert.False(File.Exists(FilePath + ".bad"));
    }

    [Fact]
    public void Reset_KeepsTheClipTrimsTheUserMade()
    {
        var store = new SettingsStore(FilePath);
        var s = store.Current.Clone();
        s.Quality = 24;
        s.HighlightNudges["a"] = new HighlightNudge(2, 0);
        store.Save(s);

        var reset = store.Reset();
        Assert.Equal(new AppSettings().Quality, reset.Quality);
        Assert.Equal(2, reset.HighlightNudges["a"].PreDeltaS);
    }

    [Fact]
    public void TuningPending_DefaultsToOff_ForSettingsFromOlderVersions()
    {
        File.WriteAllText(FilePath, "{ \"quality\": 14 }");
        Assert.False(new SettingsStore(FilePath).Current.HardwareTuningPending);
    }

    public void Dispose() => Directory.Delete(_dir, true);
}
