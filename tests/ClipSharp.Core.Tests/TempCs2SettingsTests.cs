using ClipSharp.Core.Config;
using ClipSharp.Core.Recording;
using ClipSharp.Core.Win32;
using Xunit;

namespace ClipSharp.Core.Tests;

public class TempCs2SettingsTests
{
    [Fact]
    public void RenderSettings_GoIntoACopy_AndTheRealFilesStayAsTheyWere()
    {
        var root = Directory.CreateTempSubdirectory("usr").FullName;
        try
        {
            var real = Directory.CreateDirectory(Path.Combine(root, "real")).FullName;
            const string video = "\"video.cfg\"\n{\n\t\"setting.defaultres\"\t\t\"2560\"\n}\n";
            File.WriteAllText(Path.Combine(real, "cs2_video.txt"), video);
            File.WriteAllText(Path.Combine(real, "cs2_machine_convars.vcfg"), "convars");
            File.SetAttributes(Path.Combine(real, "cs2_video.txt"), FileAttributes.ReadOnly);

            string folder;
            using (var temp = TempCs2Settings.Create(real, 1280, 960, "max-fast", Path.Combine(root, "temp")))
            {
                folder = temp.Folder;
                Assert.Equal("convars", File.ReadAllText(Path.Combine(folder, "cfg", "cs2_machine_convars.vcfg")));
                Assert.Contains("\"1280\"", File.ReadAllText(Path.Combine(folder, "cfg", "cs2_video.txt")));
                Assert.Equal(video, File.ReadAllText(Path.Combine(real, "cs2_video.txt")));
            }

            Assert.False(Directory.Exists(folder));
            File.SetAttributes(Path.Combine(real, "cs2_video.txt"), FileAttributes.Normal);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData(null)]
    [InlineData(@"C:\hlae\HLAE.exe")]
    public void Launch_PointsCs2AtTheTemporaryFolder(string? hlae)
    {
        var psi = Cs2Launcher.BuildStartInfo(@"C:\cs2\cs2.exe", ["-insecure"], hlae, @"C:\temp\usr");
        Assert.Equal(@"C:\temp\usr", psi.Environment["USRLOCALCSGO"]);
    }

    [Theory]
    [InlineData(true, "-1")]
    [InlineData(false, "0")]
    public void PlayerVoices_FollowTheSetting(bool on, string mask)
    {
        var cmds = ClipRecorderService.BuildConvarList(new AppSettings { PlayerVoices = on });
        Assert.Contains($"tv_listen_voice_indices {mask}", cmds);
        Assert.Contains($"tv_listen_voice_indices_h {mask}", cmds);
    }

    [Fact]
    public void PlayerVoices_AreOnUnlessSwitchedOff() => Assert.True(new AppSettings().PlayerVoices);
}
