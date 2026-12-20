using System.Net;
using System.Text;
using CS2Clipper.Core.Recording;
using CS2Clipper.Core.Steam;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class GsiAndWebhookTests
{
    [Theory]
    [InlineData("https://discord.com/api/webhooks/123456789012345678/abcDEF_123-456")]
    [InlineData("https://discordapp.com/api/webhooks/123456/tokenvalue")]
    [InlineData("https://ptb.discord.com/api/webhooks/123456/tokenvalue")]
    [InlineData("https://canary.discord.com/api/webhooks/123456/tokenvalue")]
    public void ValidateWebhookUrl_Accepts_Discord_Https_Endpoints(string url)
    {
        Assert.Equal(url, DiscordWebhookClient.ValidateWebhookUrl(url));
    }

    [Fact]
    public void ValidateWebhookUrl_Allows_Empty()
    {
        Assert.Equal("", DiscordWebhookClient.ValidateWebhookUrl("   "));
        Assert.Equal("", DiscordWebhookClient.ValidateWebhookUrl(null));
    }

    [Theory]
    [InlineData("http://discord.com/api/webhooks/123456/token")]
    [InlineData("https://evil.example.com/api/webhooks/123456/token")]
    [InlineData("https://discord.com/api/users/@me")]
    [InlineData("https://discord.com/api/webhooks/123456")]
    public void ValidateWebhookUrl_Rejects_Invalid_Or_Unsafe_Urls(string url)
    {
        Assert.Throws<InvalidOperationException>(() => DiscordWebhookClient.ValidateWebhookUrl(url));
    }

    [Fact]
    public async Task Cs2GsiListener_Validates_Token_Method_And_Debounces_MatchEnded()
    {
        using var gsi = new Cs2GsiListener();
        var endedMaps = new List<string>();
        gsi.MatchEnded += m => endedMaps.Add(m);

        var token = Cs2GsiListener.GenerateAuthToken();
        int port = gsi.Start(0, token);
        using var http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{port}/") };

        // Non-POST rejected
        using (var getResp = await http.GetAsync("/"))
            Assert.Equal(HttpStatusCode.MethodNotAllowed, getResp.StatusCode);

        // Wrong token rejected
        using (var badResp = await http.PostAsync("/", new StringContent(
            """{"auth":{"token":"wrong"},"map":{"name":"de_mirage","phase":"live"}}""",
            Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.Unauthorized, badResp.StatusCode);

        // Valid live update
        using (var liveResp = await http.PostAsync("/", new StringContent(
            $$$"""{"auth":{"token":"{{{token}}}"},"map":{"name":"de_mirage","phase":"live"},"round":{"phase":"live"}}""",
            Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.OK, liveResp.StatusCode);

        // Transition to gameover fires MatchEnded once
        var gameOverBody = $$$"""{"auth":{"token":"{{{token}}}"},"map":{"name":"de_mirage","phase":"gameover"}}""";
        using (var go1 = await http.PostAsync("/", new StringContent(gameOverBody, Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.OK, go1.StatusCode);
        using (var go2 = await http.PostAsync("/", new StringContent(gameOverBody, Encoding.UTF8, "application/json")))
            Assert.Equal(HttpStatusCode.OK, go2.StatusCode);

        var status = gsi.GetStatus(configInstalled: true);
        Assert.True(status.Running);
        Assert.Equal("de_mirage", status.CurrentMap);
        Assert.Equal("gameover", status.CurrentPhase);
        Assert.Equal(1, status.MatchEndedCount);
        Assert.NotNull(status.LastHeartbeatUtc);
        Assert.Single(endedMaps);
        Assert.Equal("de_mirage", endedMaps[0]);
    }

    [Fact]
    public void Cs2GsiListener_Install_And_Remove_Config()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2gsi_{Guid.NewGuid():N}");
        var cfgDir = Path.Combine(tmp, "cfg");
        Directory.CreateDirectory(cfgDir);
        try
        {
            var token = Cs2GsiListener.GenerateAuthToken();
            Assert.True(Cs2GsiListener.InstallConfig(tmp, 30077, token));
            var cfgPath = Cs2GsiListener.GetConfigPath(tmp);
            Assert.True(File.Exists(cfgPath));
            var text = File.ReadAllText(cfgPath);
            Assert.Contains("http://127.0.0.1:30077/", text);
            Assert.Contains(token, text);

            Assert.True(Cs2GsiListener.RemoveConfig(tmp));
            Assert.False(File.Exists(cfgPath));
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }
}
