using System.Text.Json.Serialization;
using ClipSharp.Core.Archive;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Deps;
using ClipSharp.Core.Recording;
using ClipSharp.Core.Steam;
using ClipSharp.Core.Suite;
using ClipSharp.Core.Win32;

namespace ClipSharp.Core.Config;

public sealed record TriageSummaryDto(
    [property: JsonPropertyName("match_id")] string MatchId,
    [property: JsonPropertyName("map")] string Map,
    [property: JsonPropertyName("protocol")] int? Protocol,
    [property: JsonPropertyName("rounds")] int Rounds,
    [property: JsonPropertyName("best_score")] int BestScore,
    [property: JsonPropertyName("best_kills")] int BestKills,
    [property: JsonPropertyName("reason")] string Reason);

[JsonSourceGenerationOptions(WriteIndented = false, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(AppSettings))]
[JsonSerializable(typeof(ClipSharp.Core.Recording.InputTrack))]
[JsonSerializable(typeof(SecretPayload))]
[JsonSerializable(typeof(LegacyPackBlueprint))]
[JsonSerializable(typeof(DepotManifestPair))]
[JsonSerializable(typeof(GuidedSnapshotStatus))]
[JsonSerializable(typeof(HighlightItem))]
[JsonSerializable(typeof(List<HighlightItem>))]
[JsonSerializable(typeof(KillInfo))]
[JsonSerializable(typeof(List<KillInfo>))]
[JsonSerializable(typeof(ClipSegment))]
[JsonSerializable(typeof(List<ClipSegment>))]
[JsonSerializable(typeof(RenderRequestItem))]
[JsonSerializable(typeof(List<RenderRequestItem>))]
[JsonSerializable(typeof(RenderQueueSnapshot))]
[JsonSerializable(typeof(RenderJobStatus))]
[JsonSerializable(typeof(List<RenderJobStatus>))]
[JsonSerializable(typeof(QrLoginState))]
[JsonSerializable(typeof(SyncStatus))]
[JsonSerializable(typeof(InstallProgress))]
[JsonSerializable(typeof(InstallPlan))]
[JsonSerializable(typeof(InstallPlanItem))]
[JsonSerializable(typeof(DependencyStatus))]
[JsonSerializable(typeof(DepComponentStatus))]
[JsonSerializable(typeof(SafeConfigGuard.BackupManifest))]
[JsonSerializable(typeof(TriageSummaryDto))]
[JsonSerializable(typeof(PlayerMatchStats))]
[JsonSerializable(typeof(List<PlayerMatchStats>))]
[JsonSerializable(typeof(WeaponCoachingStats))]
[JsonSerializable(typeof(SprayBulletStat))]
[JsonSerializable(typeof(List<SprayBulletStat>))]
[JsonSerializable(typeof(RangeBandStats))]
[JsonSerializable(typeof(CoachReport))]
[JsonSerializable(typeof(CoachScoreCard))]
[JsonSerializable(typeof(CoachDrillDto))]
[JsonSerializable(typeof(CoachWeakSpot))]
[JsonSerializable(typeof(CoachTrendPoint))]
[JsonSerializable(typeof(CoachMapSummary))]
[JsonSerializable(typeof(CoachSprayBulletSummary))]
[JsonSerializable(typeof(List<CoachSprayBulletSummary>))]
[JsonSerializable(typeof(CoachWeaponSummary))]
[JsonSerializable(typeof(CoachRangeSummary))]
[JsonSerializable(typeof(SideMatchStats))]
[JsonSerializable(typeof(EconBandStats))]
[JsonSerializable(typeof(ClutchTierStats))]
[JsonSerializable(typeof(MapHeatPoint))]
[JsonSerializable(typeof(List<MapHeatPoint>))]
[JsonSerializable(typeof(CoachSideSummary))]
[JsonSerializable(typeof(CoachEconSummary))]
[JsonSerializable(typeof(List<CoachEconSummary>))]
[JsonSerializable(typeof(CoachClutchTierSummary))]
[JsonSerializable(typeof(List<CoachClutchTierSummary>))]
[JsonSerializable(typeof(CoachTradeDetail))]
[JsonSerializable(typeof(CoachPositioningSummary))]
[JsonSerializable(typeof(CoachUtilitySummary))]
[JsonSerializable(typeof(CoachHeatmapPoint))]
[JsonSerializable(typeof(List<CoachHeatmapPoint>))]
[JsonSerializable(typeof(DisciplineStats))]
[JsonSerializable(typeof(CoachSessionFatiguePoint))]
[JsonSerializable(typeof(List<CoachSessionFatiguePoint>))]
[JsonSerializable(typeof(CoachDisciplineSummary))]
[JsonSerializable(typeof(List<string>))]
[JsonSerializable(typeof(Dictionary<string, string>))]
[JsonSerializable(typeof(Dictionary<string, DepotManifestPair>))]
[JsonSerializable(typeof(HighlightNudge))]
[JsonSerializable(typeof(Dictionary<string, HighlightNudge>))]
[JsonSerializable(typeof(SuitePointerDto))]
[JsonSerializable(typeof(SuiteActionDto))]
[JsonSerializable(typeof(VaultEntry))]
[JsonSerializable(typeof(List<VaultEntry>))]
[JsonSerializable(typeof(VaultBulkResult))]
[JsonSerializable(typeof(ArchiveHealthProgress))]
[JsonSerializable(typeof(ArchiveHealthReport))]
[JsonSerializable(typeof(ArchiveRepairResult))]
[JsonSerializable(typeof(ArchiveMoveResult))]
public sealed partial class CoreJsonContext : JsonSerializerContext;

[JsonSourceGenerationOptions(WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.Never)]
[JsonSerializable(typeof(AppSettings))]
public sealed partial class CoreJsonIndentedContext : JsonSerializerContext;
