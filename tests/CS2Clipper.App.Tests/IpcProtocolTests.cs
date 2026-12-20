using System.Text.Json;
using System.Text.Json.Nodes;
using CS2Clipper.App;
using Xunit;

namespace CS2Clipper.App.Tests;

public sealed class IpcProtocolTests
{
    [Fact]
    public void Parse_ReadsRequestAndClonesParams()
    {
        var request = IpcProtocol.Parse("{\"id\":\"req-1\",\"method\":\"render.start\",\"params\":{\"items\":[1,2]}}");

        Assert.Equal("req-1", request.Id);
        Assert.Equal("render.start", request.Method);
        Assert.Equal(2, request.Params.GetProperty("items").GetArrayLength());
    }

    [Fact]
    public void Parse_DefaultsMissingMembers()
    {
        var request = IpcProtocol.Parse("{}");

        Assert.Equal("", request.Id);
        Assert.Equal("", request.Method);
        Assert.Equal(JsonValueKind.Undefined, request.Params.ValueKind);
    }

    [Fact]
    public void Parse_ReportsIdBeforeLaterMemberFailure()
    {
        string? observedId = null;

        Assert.Throws<InvalidOperationException>(() =>
            IpcProtocol.Parse("{\"id\":\"req-7\",\"method\":42}", id => observedId = id));

        Assert.Equal("req-7", observedId);
    }

    [Fact]
    public void Success_PreservesEnvelopeAndData()
    {
        var json = IpcProtocol.Success("req-2", new JsonObject { ["started"] = true });
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("req-2", root.GetProperty("id").GetString());
        Assert.True(root.GetProperty("ok").GetBoolean());
        Assert.True(root.GetProperty("data").GetProperty("started").GetBoolean());
        Assert.False(root.TryGetProperty("error", out _));
    }

    [Theory]
    [InlineData("CS2_RUNNING", 409)]
    [InlineData("other failure", 500)]
    public void Error_MapsStatusAndPreservesMessage(string message, int expectedStatus)
    {
        var json = IpcProtocol.Error("req-3", new InvalidOperationException(message));
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;

        Assert.Equal("req-3", root.GetProperty("id").GetString());
        Assert.False(root.GetProperty("ok").GetBoolean());
        Assert.Equal(expectedStatus, root.GetProperty("status").GetInt32());
        Assert.Equal(message, root.GetProperty("error").GetString());
        Assert.False(root.TryGetProperty("data", out _));
    }
}
