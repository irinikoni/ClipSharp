using ClipSharp.App;
using Xunit;

namespace ClipSharp.App.Tests;

public sealed class ClipServiceTests
{
    [Theory]
    [InlineData("match_xray.mp4")]
    [InlineData("match_lowflash_xray.mp4")]
    [InlineData("match_discord10mb.mp4")]
    [InlineData("match_trim2.mp4")]
    [InlineData("match_copy2.mp4")]
    [InlineData("match_review.mp4")]
    [InlineData("MATCH_CINEMATIC.MP4")]
    public void SiblingKey_GroupsRealVariantNames(string name)
    {
        Assert.Equal("match", ClipService.SiblingKey(name));
    }

    [Theory]
    [InlineData("match_2.mp4", "match_2")]
    [InlineData("other_xray.mp4", "other")]
    [InlineData("player99_fragmovie_tight.mp4", "player99")]
    public void SiblingKey_PreservesUnrelatedIdentity(string name, string expected)
    {
        Assert.Equal(expected, ClipService.SiblingKey(name));
    }

    [Fact]
    public void SiblingKey_PreservesAuraSuffixOnNonHypeClip()
    {
        Assert.Equal("mirage_ab12_r1_3k_ak47_pro_aura", ClipService.SiblingKey("Mirage_ab12_R1_3K_AK47_Pro_Aura.mp4"));
    }
}
