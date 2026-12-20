using System.Text.Json;
using System.Text.Json.Nodes;

namespace CS2Clipper.App;

/// <summary>Thin IPC adapter over the core dependency installer.</summary>
internal sealed class DependencyIpcService
{
    private readonly AppServiceRegistry _registry;

    internal DependencyIpcService(AppServiceRegistry registry) => _registry = registry;

    internal async Task<JsonObject> GetPlanAsync()
        => IpcJson.ToNode(await _registry.Dependencies.GetInstallPlanAsync());

    internal JsonObject StartInstall(JsonElement args)
    {
        var mode = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("mode", out var m) ? m.GetString() ?? "blur" : "blur";
        var started = _registry.Dependencies.TryStartInstall(mode, out _);
        return new JsonObject { ["started"] = started, ["already_running"] = !started };
    }

    internal JsonObject GetProgress() => IpcJson.ToNode(_registry.Dependencies.CurrentProgress);
}
