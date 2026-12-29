using System.IO.Compression;
using ClipSharp.Core.Deps;
using ClipSharp.Core.Recording;
using ClipSharp.Core.Win32;
using Xunit;

namespace ClipSharp.Core.Tests;

public sealed class ReShadeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("reshade").FullName;
    public void Dispose() => Directory.Delete(_dir, true);

    private string Zip(string name, params string[] entries)
    {
        var path = Path.Combine(_dir, name);
        using var zip = ZipFile.Open(path, ZipArchiveMode.Create);
        foreach (var entry in entries)
        {
            using var writer = new StreamWriter(zip.CreateEntry(entry).Open());
            writer.Write(entry);
        }
        return path;
    }

    [Fact]
    public void Unpack_LaysOutTheFilesReShadeNeeds()
    {
        var target = Path.Combine(_dir, "reshade");
        ReShade.Unpack(
            Zip("setup.exe", "ReShade32.dll", "ReShade64.dll"),
            Zip("addon.zip", "x64/ReShade_advancedfx.addon", "x86/ReShade_advancedfx.addon"),
            Zip("sweet.zip", "SweetFX-abc/Shaders/SweetFX/Vibrance.fx", "SweetFX-abc/README.md"),
            Zip("headers.zip", "reshade-shaders-def/Shaders/ReShade.fxh"),
            target);

        Assert.Equal("ReShade64.dll", File.ReadAllText(Path.Combine(target, "dxgi.dll")));
        Assert.Equal("x64/ReShade_advancedfx.addon", File.ReadAllText(Path.Combine(target, "ReShade_advancedfx.addon")));
        Assert.True(File.Exists(Path.Combine(target, "shaders", "Vibrance.fx")));
        Assert.True(File.Exists(Path.Combine(target, "shaders", "ReShade.fxh")));
        Assert.True(ReShade.IsUsable(target));
    }

    [Fact]
    public void Unpack_ReadsTheZipInsideTheInstaller()
    {
        // The real installer is a program with a zip appended and a signature after it.
        var setup = Path.Combine(_dir, "setup-with-program.exe");
        File.WriteAllBytes(setup,
            [.. new byte[4096], .. File.ReadAllBytes(Zip("inner.zip", "ReShade64.dll")), .. new byte[512]]);
        var target = Path.Combine(_dir, "from-exe");
        ReShade.Unpack(setup,
            Zip("a.zip", "x64/ReShade_advancedfx.addon"), Zip("s.zip", "s/Shaders/Vibrance.fx"),
            Zip("h.zip", "h/Shaders/ReShade.fxh"), target);

        Assert.Equal("ReShade64.dll", File.ReadAllText(Path.Combine(target, "dxgi.dll")));
    }

    [Fact]
    public void Configure_WritesTheChosenLook_ForTheFolderReShadeRunsFrom()
    {
        ReShade.Configure(_dir, "crisp");
        var ini = File.ReadAllText(Path.Combine(_dir, "ReShade.ini"));
        Assert.Contains(@"EffectSearchPaths=.\shaders", ini);
        Assert.Contains(@"PresetPath=.\look.ini", ini);
        Assert.Contains("TutorialProgress=4", ini);
        Assert.Contains("RESHADE_DEPTH_INPUT_IS_REVERSED=0", ini);
        Assert.Contains("Techniques=LumaSharpen@LumaSharpen.fx", File.ReadAllText(Path.Combine(_dir, "look.ini")));
    }

    [Theory]
    [InlineData("", false)]
    [InlineData("nope", false)]
    [InlineData("crisp", true)]
    [InlineData("warm", true)]
    public void OnlyKnownLooks_AreUsed(string look, bool known) => Assert.Equal(known, ReShade.IsLook(look));

    [Fact]
    public void Launch_InjectsReShadeAfterTheHlaeHook()
    {
        var psi = Cs2Launcher.BuildStartInfo(@"C:\cs2\cs2.exe", ["-insecure"], @"C:\hlae\HLAE.exe", null, @"C:\rs\dxgi.dll");
        var args = psi.ArgumentList.ToList();
        var dlls = args.Select((a, i) => (a, i)).Where(x => x.a == "-hookDllPath").Select(x => args[x.i + 1]).ToList();
        Assert.Equal([@"C:\hlae\x64\AfxHookSource2.dll", @"C:\rs\dxgi.dll"], dlls);
    }

    [Fact]
    public void ReShade_TurnsOffMsaa_InTheTemporaryVideoSettings()
    {
        var video = Path.Combine(_dir, "cs2_video.txt");
        File.WriteAllText(video, "\"video.cfg\"\n{\n\t\"setting.msaa_samples\"\t\t\"8\"\n}\n");
        SafeConfigGuard.WriteVideoOverrides(video, 1920, 1080, "max-ultra", reShade: true);
        var text = File.ReadAllText(video);
        Assert.Matches("\"setting\\.msaa_samples\"\\s+\"0\"", text);
        Assert.Matches("\"setting\\.r_csgo_cmaa_enable\"\\s+\"1\"", text);
    }
}
