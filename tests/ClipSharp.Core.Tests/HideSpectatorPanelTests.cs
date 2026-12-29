using System.Text.Json;
using ClipSharp.Core.Config;
using ClipSharp.Core.Deps;
using ClipSharp.Core.Recording;
using Xunit;

namespace ClipSharp.Core.Tests;

public class HideSpectatorPanelTests
{
    private const string LiveCsgo = @"F:\Fast Gaems\steamapps\common\Counter-Strike Global Offensive\game\csgo";
    private const string Cs2 = @"F:\Fast Gaems\steamapps\common\Counter-Strike Global Offensive\game\bin\win64\cs2.exe";
    private const string Hlae = @"C:\Some Dir\hlae\HLAE.exe";
    private static readonly string[] Args = ["-steam", "-insecure", "-w", "1920", "+exec", "ace_render_tmp.cfg"];

    [Fact]
    public void Setting_IsOffByDefault_AndForSettingsSavedBeforeItExisted()
    {
        Assert.False(new AppSettings().HideSpecPanel);
        var old = JsonSerializer.Deserialize("{\"fps\":60}", CoreJsonContext.Default.AppSettings)!;
        Assert.False(old.HideSpecPanel);
        Assert.True(new AppSettings { HideSpecPanel = true }.Clone().HideSpecPanel);
    }

    [Fact]
    public void PanelCommands_AreSentOnlyWhenEnabled()
    {
        Assert.DoesNotContain(ClipRecorderService.BuildConvarList(new AppSettings()), c => c.StartsWith("mirv_panorama"));

        var cmds = ClipRecorderService.BuildConvarList(new AppSettings { HideSpecPanel = true });
        Assert.Contains(cmds, c => c.Contains("panelId=jsHudSpecplayer__Bg opacity=0"));
        Assert.Contains(cmds, c => c.Contains("panelCssClass=HudSpecplayer__Avatar opacity=0"));
    }

    [Fact]
    public void ResolveHlae_OnlyForTheCurrentInstall_WithHlaePresent()
    {
        var log = new List<string>();
        Assert.Null(Cs2Launcher.ResolveHlae(false, LiveCsgo, Hlae, log.Add));
        Assert.Empty(log);

        Assert.Equal(Hlae, Cs2Launcher.ResolveHlae(true, LiveCsgo, Hlae, log.Add));
        Assert.Empty(log);

        Assert.Null(Cs2Launcher.ResolveHlae(true, @"F:\ClipSharp_Archive\builds\14163\game\csgo", Hlae, log.Add));
        Assert.Null(Cs2Launcher.ResolveHlae(true, LiveCsgo, null, log.Add));
        Assert.Equal(2, log.Count); // the user is told why the bar stays
    }

    [Theory]
    [InlineData(null)]
    [InlineData(Hlae)]
    public void Launch_WithoutInsecure_IsRefused(string? hlae) =>
        Assert.Throws<InvalidOperationException>(() => Cs2Launcher.BuildStartInfo(Cs2, ["-steam"], hlae));

    [Fact]
    public void DirectLaunch_PassesArgumentsUnchanged()
    {
        var psi = Cs2Launcher.BuildStartInfo(Cs2, Args, null);
        Assert.Equal(Cs2, psi.FileName);
        Assert.Equal(Args, psi.ArgumentList);
    }

    [Fact]
    public void HookedLaunch_GoesThroughHlae_WithCs2ArgumentsAsOneValue()
    {
        var psi = Cs2Launcher.BuildStartInfo(Cs2, Args, Hlae);
        Assert.Equal(Hlae, psi.FileName);
        var list = psi.ArgumentList.ToList();
        Assert.Contains("-noGui", list);
        Assert.Contains("-autoStart", list);
        Assert.Equal(@"C:\Some Dir\hlae\x64\AfxHookSource2.dll", list[list.IndexOf("-hookDllPath") + 1]);
        Assert.Equal(Cs2, list[list.IndexOf("-programPath") + 1]);
        Assert.Equal("-steam -insecure -w 1920 +exec ace_render_tmp.cfg", list[list.IndexOf("-cmdLine") + 1]);
    }

    [Fact]
    public void HlaeRelease_NeedsAPublisherHash()
    {
        const string url = "https://github.com/advancedfx/advancedfx/releases/download/v2.194.0/hlae_2_194_0.zip";
        var sha = new string('a', 64);
        string Release(string digest) =>
            "{\"tag_name\":\"v2.194.0\",\"assets\":[" +
            "{\"name\":\"HLAE_Setup.exe\",\"size\":1,\"browser_download_url\":\"https://example.test/x\"}," +
            "{\"name\":\"hlae_2_194_0.zip.asc\",\"size\":1,\"browser_download_url\":\"https://example.test/y\"}," +
            "{\"name\":\"hlae_2_194_0.zip\",\"size\":9141057," + digest + "\"browser_download_url\":\"" + url + "\"}]}";

        var item = DependencyService.ParseHlaeRelease(Release($"\"digest\":\"sha256:{sha}\","));
        Assert.NotNull(item);
        Assert.Equal(url, item.Url);
        Assert.Equal(sha, item.ExpectedSha256);
        Assert.Equal(8.7, item.SizeMb);

        Assert.Null(DependencyService.ParseHlaeRelease(Release("")));
    }
}
