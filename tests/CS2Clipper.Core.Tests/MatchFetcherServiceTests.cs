using System.Net;
using CS2Clipper.Core.Demos;
using CS2Clipper.Core.Steam;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class MatchFetcherServiceTests
{
    private const string ValidCode = "CSGO-GADqf-jjyJ8-cSP2r-smZRo-TO2xK";

    [Fact]
    public void TriageFinalDemoPath_UsesCsdmFileNameAndPreservesFallback()
    {
        const string matchId = "003230642215713767580_0000000143_55788";
        const string fileName = "match730_003230642215713767580_0000000143_55788.dem";
        var destDir = Path.Combine(Path.GetTempPath(), "archive", "14141");

        Assert.Equal(Path.Combine(destDir, fileName), DemoTriageService.GetFinalDemoPath(destDir, matchId, fileName));
        Assert.Equal(Path.Combine(destDir, $"{matchId}.dem"), DemoTriageService.GetFinalDemoPath(destDir, matchId, null));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("n/a")]
    [InlineData(ValidCode)]
    public void IsCrawlComplete_RecognizesLegitimateStopConditions(string? nextCode)
    {
        Assert.True(MatchFetcherService.IsCrawlComplete(nextCode, ValidCode));
    }

    [Fact]
    public void IsCrawlComplete_DoesNotStopForANewValidCode()
    {
        Assert.False(MatchFetcherService.IsCrawlComplete(
            "CSGO-L9spZ-ihuov-cyhtE-kxbqa-FkBAA", ValidCode));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void ValidateSeedShareCode_RequiresSeed(string? code)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => MatchFetcherService.ValidateSeedShareCode(code));
        Assert.Contains("Provide one starting share code", ex.Message);
    }

    [Theory]
    [InlineData("CSGO-short")]
    [InlineData("not-a-share-code")]
    [InlineData("CSGO-12345-12345-12345-12345-12345")]
    public void ValidateSeedShareCode_RejectsMalformedSeedWithoutAdvancing(string code)
    {
        var ex = Assert.Throws<InvalidOperationException>(() => MatchFetcherService.ValidateSeedShareCode(code));
        Assert.Contains("starting share code is invalid", ex.Message);
        Assert.Contains("not advanced", ex.Message);
    }

    [Fact]
    public void ValidateSeedShareCode_AcceptsPublicReferenceVector()
    {
        MatchFetcherService.ValidateSeedShareCode(ValidCode);
    }

    [Fact]
    public void ParseNextShareCodeResponse_EmptyHttp202_IsRetryableErrorNotSuccessfulCompletion()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MatchFetcherService.ParseNextShareCodeResponse(HttpStatusCode.Accepted, ""));
        Assert.Contains("HTTP 202", ex.Message);
        Assert.Contains("Retry sync later", ex.Message);
        Assert.Contains("not advanced", ex.Message);
    }

    [Theory]
    [InlineData("{\"result\":{\"nextcode\":\"n/a\"}}", "n/a")]
    [InlineData("{\"result\":{\"nextcode\":null}}", null)]
    public void ParseNextShareCodeResponse_Http202EndOfChain_IsLegitimateCompletion(string json, string? expected)
    {
        Assert.Equal(expected, MatchFetcherService.ParseNextShareCodeResponse(HttpStatusCode.Accepted, json));
    }

    [Fact]
    public void ParseNextShareCodeResponse_NonStringNextCode_IsActionableError()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MatchFetcherService.ParseNextShareCodeResponse(HttpStatusCode.OK, "{\"nextcode\":42}"));
        Assert.Contains("malformed next share code", ex.Message);
        Assert.Contains("not advanced", ex.Message);
    }

    [Fact]
    public void ParseNextShareCodeResponse_Http412_ExplainsSeedOwnershipAndDoesNotAdvance()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MatchFetcherService.ParseNextShareCodeResponse(HttpStatusCode.PreconditionFailed, ""));
        Assert.Contains("HTTP 412", ex.Message);
        Assert.Contains("different Steam account", ex.Message);
        Assert.Contains("local demo filename", ex.Message);
        Assert.Contains("not advanced", ex.Message);
    }

    [Fact]
    public void ParseNextShareCodeResponse_OtherHttpErrors_AreNotRawSuccess()
    {
        var ex = Assert.Throws<InvalidOperationException>(() =>
            MatchFetcherService.ParseNextShareCodeResponse(HttpStatusCode.InternalServerError, ""));
        Assert.Contains("HTTP 500", ex.Message);
        Assert.Contains("not advanced", ex.Message);
    }

    [Theory]
    [InlineData("{\"nextcode\":null}")]
    [InlineData("{\"result\":{\"nextcode\":null}}")]
    public void ParseNextShareCodeResponse_NullNextCode_IsLegitimateCompletion(string json)
    {
        Assert.Null(MatchFetcherService.ParseNextShareCodeResponse(HttpStatusCode.OK, json));
    }

    [Theory]
    [InlineData("{\"nextcode\":\"" + ValidCode + "\"}")]
    [InlineData("{\"result\":{\"nextcode\":\"" + ValidCode + "\"}}")]
    public void ParseNextShareCodeResponse_ReadsBothValveResponseShapes(string json)
    {
        Assert.Equal(ValidCode, MatchFetcherService.ParseNextShareCodeResponse(HttpStatusCode.OK, json));
    }
}
