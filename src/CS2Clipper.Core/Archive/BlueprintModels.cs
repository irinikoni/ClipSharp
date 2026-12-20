using System.Text.Json.Serialization;

namespace CS2Clipper.Core.Archive;

public sealed class DepotManifestPair
{
    [JsonPropertyName("2347770")] public string ContentManifestId { get; set; } = "";
    [JsonPropertyName("2347771")] public string Win64BinManifestId { get; set; } = "";
    [JsonPropertyName("branch_name")] public string? BranchName { get; set; }
    [JsonPropertyName("notes")] public string? Notes { get; set; }

    public bool IsPopulated =>
        ulong.TryParse(ContentManifestId, out var a) && a > 0 &&
        ulong.TryParse(Win64BinManifestId, out var b) && b > 0;
}

public sealed class LegacyPackBlueprint
{
    [JsonPropertyName("pack_id")] public string PackId { get; set; } = "";
    [JsonPropertyName("display_name")] public string DisplayName { get; set; } = "";
    [JsonPropertyName("era_description")] public string EraDescription { get; set; } = "";
    [JsonPropertyName("anchor_protocol")] public int AnchorProtocol { get; set; }
    [JsonPropertyName("anchor_manifests")] public DepotManifestPair AnchorManifests { get; set; } = new();
    [JsonPropertyName("protocol_map")] public Dictionary<string, DepotManifestPair> ProtocolMap { get; set; } = new();
    [JsonPropertyName("default_maps")] public List<string> DefaultMaps { get; set; } = [];
    [JsonPropertyName("estimated_gb_note")] public string EstimatedGbNote { get; set; } = "";
}

public sealed record GuidedSnapshotStatus(
    bool Running,
    string Phase,
    string BranchName,
    int TargetProtocol,
    int Pct,
    string Message,
    string? Error)
{
    public string Mode { get; init; } = "guided";
    public bool AwaitingConfirmation { get; init; }
    public string? BasePackId { get; init; }
    public int? BaseProtocol { get; init; }
    public long ReusedBytes { get; init; }
    public long FallbackReusedBytes { get; init; }
    public long HardlinkBytes { get; init; }
    public long ChangedDataBytes { get; init; }
    public long AdditionalDiskBytes { get; init; }
    /// <summary>Compressed bytes reported by the final successful downloader process pass.</summary>
    public long? DownloadedBytes { get; init; }
    public string? QrAscii { get; init; }
    public bool CanFallbackGuided { get; init; }
}
