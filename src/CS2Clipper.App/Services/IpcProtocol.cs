using System.Text.Json;
using System.Text.Json.Nodes;

namespace CS2Clipper.App;

internal sealed record IpcRequest(string Id, string Method, JsonElement Params);

/// <summary>Pure IPC request/envelope formatting, kept separate from feature routing.</summary>
internal static class IpcProtocol
{
    internal static IpcRequest Parse(string rawJson, Action<string>? idReceived = null)
    {
        using var doc = JsonDocument.Parse(rawJson);
        var root = doc.RootElement;
        var id = root.TryGetProperty("id", out var idEl) ? idEl.GetString() ?? "" : "";
        idReceived?.Invoke(id);
        var method = root.TryGetProperty("method", out var methodEl) ? methodEl.GetString() ?? "" : "";
        // Clone so the request remains valid after the JsonDocument is disposed.
        var args = root.TryGetProperty("params", out var paramsEl) ? paramsEl.Clone() : default;
        return new IpcRequest(id, method, args);
    }

    internal static string Success(string requestId, JsonNode? data) => new JsonObject
    {
        ["id"] = requestId,
        ["ok"] = true,
        ["data"] = data,
    }.ToJsonString();

    internal static string Error(string requestId, Exception exception) => new JsonObject
    {
        ["id"] = requestId,
        ["ok"] = false,
        ["status"] = exception.Message == "CS2_RUNNING" ? 409 : 500,
        ["error"] = exception.Message,
    }.ToJsonString();
}
