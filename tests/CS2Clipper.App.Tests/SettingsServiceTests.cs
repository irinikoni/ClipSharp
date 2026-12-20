using CS2Clipper.App;
using Xunit;

namespace CS2Clipper.App.Tests;

public sealed class SettingsServiceTests
{
    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ValidateProxyUrl_AllowsDisabledProxy(string? value)
    {
        Assert.Equal("", SettingsService.ValidateProxyUrl(value));
    }

    [Theory]
    [InlineData("https://proxy.example.com:8080", "https://proxy.example.com:8080")]
    [InlineData("  HTTPS://proxy.example.com/path  ", "HTTPS://proxy.example.com/path")]
    public void ValidateProxyUrl_AcceptsAbsoluteHttps(string value, string expected)
    {
        Assert.Equal(expected, SettingsService.ValidateProxyUrl(value));
    }

    [Theory]
    [InlineData("http://proxy.example.com:8080")]
    [InlineData("proxy.example.com:8080")]
    [InlineData("/relative/proxy")]
    [InlineData("https://")]
    public void ValidateProxyUrl_RejectsInvalidValues(string value)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => SettingsService.ValidateProxyUrl(value));
        Assert.Contains("absolute https://", ex.Message);
    }
}
