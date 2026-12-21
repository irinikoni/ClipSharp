using System.Text.Json;
using Xunit;

namespace ClipSharp.App.Tests;

public sealed class AuditFixTests
{
    [Fact]
    public void ClipUrls_UseTheHostsMainWindowMaps()
    {
        Assert.Equal($"https://{MainWindow.VideosHost}/a%20b.mp4", ClipService.BuildVideoUrl("a b.mp4"));
        Assert.Equal($"https://{MainWindow.ThumbsHost}/abc.jpg", ClipService.BuildThumbUrl("abc"));
    }

    [Theory]
    [InlineData(64)]
    [InlineData(80)]
    [InlineData(200)]
    public void FullScanCache_KeepsTheNewestDemos_InAnyScanOrder(int count)
    {
        const int capacity = 64;
        foreach (var order in new[]
        {
            Enumerable.Range(1, count),
            Enumerable.Range(1, count).Reverse(),
            Enumerable.Range(1, count).OrderBy(i => i * 7919 % 211),
        })
        {
            var cache = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
            foreach (var i in order)
            {
                cache[$"demo{i}"] = i;
                while (cache.Count > capacity)
                    cache.Remove(ScanService.PickEvictionVictim(cache.Select(kv => (kv.Key, kv.Value)))!);
            }
            Assert.Equal(
                Enumerable.Range(1, count).Select(i => (long)i).TakeLast(capacity),
                cache.Values.Order());
        }
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("""{"allow_close_cs2":false}""", false)]
    [InlineData("""{"allow_close_cs2":"true"}""", false)]
    [InlineData("""{"allow_close_cs2":true}""", true)]
    public void ClosingCs2_RequiresExplicitConsent(string json, bool expected)
    {
        using var doc = JsonDocument.Parse(json);
        Assert.Equal(expected, RenderService.AllowsClosingCs2(doc.RootElement));
        Assert.False(RenderService.AllowsClosingCs2(default));
    }
}
