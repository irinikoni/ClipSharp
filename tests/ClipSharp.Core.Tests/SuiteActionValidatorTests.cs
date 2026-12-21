using System.Text.Json;
using ClipSharp.Core.Config;
using ClipSharp.Core.Suite;
using Xunit;

namespace ClipSharp.Core.Tests;

public sealed class SuiteActionValidatorTests
{
    private const long FixedNow = 1796000000;

    [Fact]
    public void ParseAndValidate_ValidOpenMatch_ReturnsDto()
    {
        var dto = new SuiteActionDto(
            Action: "open_match",
            MatchId: "match_abc",
            SteamId64: "76561198000000001",
            DemoPath: @"C:\demos\match_abc.dem",
            Round: 12,
            Tick: 48120,
            CreatedAtUtc: FixedNow - 5);

        var json = JsonSerializer.Serialize(dto, CoreJsonContext.Default.SuiteActionDto);
        var parsed = SuiteActionValidator.ParseAndValidate(json, FixedNow);

        Assert.NotNull(parsed);
        Assert.Equal("open_match", parsed!.Action);
        Assert.Equal("match_abc", parsed.MatchId);
        Assert.Equal("76561198000000001", parsed.SteamId64);
        Assert.Equal(@"C:\demos\match_abc.dem", parsed.DemoPath);
        Assert.Equal(12, parsed.Round);
        Assert.Equal(48120, parsed.Tick);
        Assert.Equal(FixedNow - 5, parsed.CreatedAtUtc);
    }

    [Fact]
    public void ParseAndValidate_ValidRenderDeathClip_ReturnsDto()
    {
        var dto = new SuiteActionDto(
            Action: "render_death_clip",
            MatchId: "m1",
            SteamId64: "76561198000000001",
            DemoPath: @"C:\Archive\match.DEM",
            Round: 3,
            Tick: 1000,
            CreatedAtUtc: FixedNow - 30);

        var json = JsonSerializer.Serialize(dto, CoreJsonContext.Default.SuiteActionDto);
        var parsed = SuiteActionValidator.ParseAndValidate(json, FixedNow);

        Assert.NotNull(parsed);
        Assert.Equal("render_death_clip", parsed!.Action);
    }

    [Theory]
    [InlineData(FixedNow - 31)]
    [InlineData(FixedNow - 3600)]
    [InlineData(0)]
    [InlineData(-10)]
    [InlineData(FixedNow + 31)]
    public void ParseAndValidate_StaleOrInvalidTimestamp_ReturnsNull(long createdAtUtc)
    {
        var dto = new SuiteActionDto("open_match", MatchId: "m1", CreatedAtUtc: createdAtUtc);
        var json = JsonSerializer.Serialize(dto, CoreJsonContext.Default.SuiteActionDto);

        Assert.Null(SuiteActionValidator.ParseAndValidate(json, FixedNow));
    }

    [Theory]
    [InlineData("delete_all")]
    [InlineData("run_exe")]
    [InlineData("OPEN_MATCH")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("open_match ")]
    public void ParseAndValidate_UnknownAction_ReturnsNull(string action)
    {
        var dto = new SuiteActionDto(action, CreatedAtUtc: FixedNow);
        var json = JsonSerializer.Serialize(dto, CoreJsonContext.Default.SuiteActionDto);

        Assert.Null(SuiteActionValidator.ParseAndValidate(json, FixedNow));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("{")]
    [InlineData("{\"action\":\"open_match\",\"created_at_utc\":")]
    [InlineData("not json at all")]
    [InlineData("[]")]
    [InlineData("null")]
    public void ParseAndValidate_MalformedOrTruncatedJson_ReturnsNull(string? json)
    {
        Assert.Null(SuiteActionValidator.ParseAndValidate(json, FixedNow));
    }

    [Theory]
    [InlineData(@"C:\demos\clip.exe")]
    [InlineData(@"C:\demos\clip.txt")]
    [InlineData(@"C:\demos\clip.dem.bat")]
    [InlineData(@"C:\demos\..\secret\match.dem")]
    [InlineData(@"C:\demos/../secret/match.dem")]
    [InlineData(@"..\match.dem")]
    [InlineData(@"demos\match.dem")]
    [InlineData(@"   ")]
    [InlineData("")]
    [InlineData("C:\\demos\\bad\0.dem")]
    [InlineData(@"C:\demos\match.dem ")]
    [InlineData(@"C:\demos\evil.exe:payload.dem")]
    [InlineData(@"C:\demos\dir:ads\match.dem")]
    [InlineData(@"C:\demos\match*.dem")]
    [InlineData(@"C:\demos\match?.dem")]
    [InlineData(@"\\server\share\match.dem")]
    [InlineData(@"\\?\C:\demos\match.dem")]
    [InlineData(@"\\.\pipe\match.dem")]
    [InlineData(@"//?/C:/demos/match.dem")]
    [InlineData(@"\??\C:\demos\match.dem")]
    [InlineData(@"C:relative.dem")]
    public void ParseAndValidate_InvalidOrTraversingDemoPath_ReturnsNull(string demoPath)
    {
        var dto = new SuiteActionDto(
            Action: "render_death_clip",
            MatchId: "m1",
            SteamId64: "76561198000000001",
            DemoPath: demoPath,
            Round: 3,
            Tick: 1000,
            CreatedAtUtc: FixedNow);
        var json = JsonSerializer.Serialize(dto, CoreJsonContext.Default.SuiteActionDto);

        Assert.Null(SuiteActionValidator.ParseAndValidate(json, FixedNow));
    }

    [Theory]
    [InlineData(null, "76561198000000001", 3, 1000)]
    [InlineData("m1", null, 3, 1000)]
    [InlineData("m1", "76561198000000001", null, 1000)]
    [InlineData("m1", "76561198000000001", 3, null)]
    [InlineData(null, null, null, null)]
    public void ParseAndValidate_RenderDeathClipMissingRequiredFields_ReturnsNull(
        string? matchId, string? steamId, int? round, int? tick)
    {
        var dto = new SuiteActionDto(
            Action: "render_death_clip",
            MatchId: matchId,
            SteamId64: steamId,
            Round: round,
            Tick: tick,
            CreatedAtUtc: FixedNow);
        var json = JsonSerializer.Serialize(dto, CoreJsonContext.Default.SuiteActionDto);

        Assert.Null(SuiteActionValidator.ParseAndValidate(json, FixedNow));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("bad\"id")]
    [InlineData("bad/id")]
    [InlineData("bad\\id")]
    [InlineData("bad\nid")]
    [InlineData(" match1")]
    public void ParseAndValidate_UnsafeMatchId_ReturnsNull(string matchId)
    {
        var dto = new SuiteActionDto("open_match", MatchId: matchId, CreatedAtUtc: FixedNow);
        var json = JsonSerializer.Serialize(dto, CoreJsonContext.Default.SuiteActionDto);

        Assert.Null(SuiteActionValidator.ParseAndValidate(json, FixedNow));
    }

    [Fact]
    public void ParseAndValidate_OverlongMatchId_ReturnsNull()
    {
        var dto = new SuiteActionDto("open_match", MatchId: new string('a', 257), CreatedAtUtc: FixedNow);
        var json = JsonSerializer.Serialize(dto, CoreJsonContext.Default.SuiteActionDto);

        Assert.Null(SuiteActionValidator.ParseAndValidate(json, FixedNow));
    }

    [Theory]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("not-a-sid")]
    [InlineData("-76561198000000001")]
    [InlineData("76561198000000001 ")]
    public void ParseAndValidate_InvalidSteamId64_ReturnsNull(string steamId)
    {
        var dto = new SuiteActionDto("open_match", MatchId: "m1", SteamId64: steamId, CreatedAtUtc: FixedNow);
        var json = JsonSerializer.Serialize(dto, CoreJsonContext.Default.SuiteActionDto);

        Assert.Null(SuiteActionValidator.ParseAndValidate(json, FixedNow));
    }

    [Theory]
    [InlineData(@"C:\Archive\match.dem", @"C:\Archive", true)]
    [InlineData(@"C:\Archive\sub\match.dem", @"C:\Archive\", true)]
    [InlineData(@"C:\Archive-evil\match.dem", @"C:\Archive", false)]
    [InlineData(@"C:\Other\match.dem", @"C:\Archive", false)]
    [InlineData(@"\\server\share\archive\match.dem", @"\\server\share\archive", true)]
    [InlineData(@"\\server\share\archive\match.dem", @"C:\Archive", false)]
    [InlineData(@"\\?\C:\Archive\match.dem", @"C:\Archive", false)]
    public void IsSafeDemoPath_RespectsAllowedRoot(string demoPath, string allowedRoot, bool expected)
    {
        Assert.Equal(expected, SuiteActionValidator.IsSafeDemoPath(demoPath, allowedRoot));
    }

    [Fact]
    public void ParseAndValidate_NullDemoPath_AllowedForOpenMatch()
    {
        var dto = new SuiteActionDto("open_match", MatchId: "m42", DemoPath: null, CreatedAtUtc: FixedNow);
        var json = JsonSerializer.Serialize(dto, CoreJsonContext.Default.SuiteActionDto);

        var parsed = SuiteActionValidator.ParseAndValidate(json, FixedNow);
        Assert.NotNull(parsed);
        Assert.Null(parsed!.DemoPath);
    }

    [Fact]
    public void SuitePointerDto_RoundTripsThroughCoreJsonContext()
    {
        var ptr = new SuitePointerDto(@"C:\Apps\ClipSharp\ClipSharp.exe", 12345, FixedNow, "2.1.0");
        var json = JsonSerializer.Serialize(ptr, CoreJsonContext.Default.SuitePointerDto);
        var rt = JsonSerializer.Deserialize(json, CoreJsonContext.Default.SuitePointerDto);

        Assert.Equal(ptr, rt);
    }
}
