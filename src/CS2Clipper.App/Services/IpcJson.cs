using System.Globalization;
using System.Text.Json.Nodes;
using CS2Clipper.Core.Archive;
using CS2Clipper.Core.Deps;
using CS2Clipper.Core.Steam;

namespace CS2Clipper.App;

/// <summary>Small source-generated-JSON-friendly node helpers shared by IPC feature services.</summary>
internal static class IpcJson
{
    internal static void AddObj(JsonArray array, JsonNode? node) => array.Add(node);

    internal static void AddStr(JsonArray array, string? value)
        => array.Add(value == null ? null : (JsonNode)JsonValue.Create(value));

    internal static void AddInt(JsonArray array, int value)
        => array.Add((JsonNode)JsonValue.Create(value));

    internal static JsonObject ToNode(InstallPlan p) => new()
    {
        ["blur"] = p.Blur == null ? null : new JsonObject { ["version"] = p.Blur.Version, ["url"] = p.Blur.Url, ["size_mb"] = p.Blur.SizeMb, ["notes"] = p.Blur.Notes },
        ["ffmpeg"] = p.Ffmpeg == null ? null : new JsonObject { ["version"] = p.Ffmpeg.Version, ["url"] = p.Ffmpeg.Url, ["size_mb"] = p.Ffmpeg.SizeMb, ["notes"] = p.Ffmpeg.Notes },
    };

    internal static JsonObject ToNode(InstallProgress p) => new()
    {
        ["running"] = p.Running, ["done"] = p.Done, ["pct"] = p.Pct, ["message"] = p.Message, ["error"] = p.Error,
    };

    internal static JsonObject ToNode(QrLoginState q) => new()
    {
        ["running"] = q.Running, ["logged_in"] = q.LoggedIn, ["qr_data_uri"] = q.QrDataUri,
        ["account_name"] = q.AccountName, ["steamid64"] = q.SteamId64?.ToString(CultureInfo.InvariantCulture), ["message"] = q.Message, ["error"] = q.Error,
    };

    internal static JsonObject ToNode(SyncStatus s) => new()
    {
        ["running"] = s.Running, ["checked"] = s.Checked, ["kept"] = s.Kept, ["discarded"] = s.Discarded,
        ["expired"] = s.Expired, ["message"] = s.Message, ["error"] = s.Error,
    };

    internal static JsonObject ToNode(GuidedSnapshotStatus g) => new()
    {
        ["running"] = g.Running, ["phase"] = g.Phase, ["branch_name"] = g.BranchName,
        ["target_protocol"] = g.TargetProtocol, ["pct"] = g.Pct, ["message"] = g.Message, ["error"] = g.Error,
        ["mode"] = g.Mode,
        ["awaiting_confirmation"] = g.AwaitingConfirmation,
        ["base_pack_id"] = g.BasePackId,
        ["base_protocol"] = g.BaseProtocol,
        ["reused_bytes"] = g.ReusedBytes,
        ["fallback_reused_bytes"] = g.FallbackReusedBytes,
        ["hardlink_bytes"] = g.HardlinkBytes,
        ["changed_data_bytes"] = g.ChangedDataBytes,
        ["additional_disk_bytes"] = g.AdditionalDiskBytes,
        ["downloaded_bytes"] = g.DownloadedBytes,
        ["qr_ascii"] = g.QrAscii,
        ["can_fallback_guided"] = g.CanFallbackGuided,
    };
}
