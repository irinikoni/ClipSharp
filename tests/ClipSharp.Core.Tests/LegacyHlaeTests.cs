using ClipSharp.Core.Deps;
using ClipSharp.Core.Recording;
using Xunit;

namespace ClipSharp.Core.Tests;

public sealed class LegacyHlaeTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("hlae").FullName;
    public void Dispose() => Directory.Delete(_root, true);

    private static string FakeHlae(string dir)
    {
        Directory.CreateDirectory(Path.Combine(dir, "x64"));
        File.WriteAllText(Path.Combine(dir, "HLAE.exe"), "exe");
        File.WriteAllText(Path.Combine(dir, "x64", "AfxHookSource2.dll"), "dll");
        return Path.Combine(dir, "HLAE.exe");
    }

    [Theory]
    [InlineData("1.41.4.1", "v2.189.7")]
    [InlineData("1.41.6.7", "v2.190.2")]
    [InlineData("1.42.0.1", "v2.193.2")]
    public void SavedVersions_HaveAPinnedRelease(string patch, string tag)
    {
        var release = LegacyHlae.For(patch)!;
        Assert.Contains($"/{tag}/", release.Url);
        Assert.Equal(64, release.Sha256.Length);
    }

    [Fact]
    public void UnknownVersions_HaveNone()
    {
        Assert.Null(LegacyHlae.For("1.99.0.0"));
        Assert.Null(LegacyHlae.For(null));
    }

    [Fact]
    public void KeptCopy_IsFoundForThatVersionOnly()
    {
        var deps = new DependencyService(_root);
        FakeHlae(deps.HlaeInstallDir);
        Assert.Null(deps.FindHlaeForBuild("1.42.0.2"));

        deps.KeepHlaeFor("1.42.0.2");

        var kept = deps.FindHlaeForBuild("1.42.0.2");
        Assert.NotNull(kept);
        Assert.NotEqual(Path.Combine(deps.HlaeInstallDir, "HLAE.exe"), kept);
        Assert.Null(deps.FindHlaeForBuild("1.41.4.1"));
    }

    [Fact]
    public void KeepHlae_NeverLetsAVersionNumberLeaveTheFolder()
    {
        var deps = new DependencyService(_root);
        FakeHlae(deps.HlaeInstallDir);
        deps.KeepHlaeFor(@"..\..\x");
        Assert.Null(deps.FindHlaeForBuild(@"..\..\x"));
    }

    [Fact]
    public void SavedVersion_UsesItsOwnHlae()
    {
        var log = new List<string>();
        Assert.Equal(@"C:\old\HLAE.exe",
            Cs2Launcher.ResolveHlae(true, @"F:\archive\builds\x\game\csgo", @"C:\live\HLAE.exe", log.Add, @"C:\old\HLAE.exe"));
        Assert.Empty(log);
    }
}
