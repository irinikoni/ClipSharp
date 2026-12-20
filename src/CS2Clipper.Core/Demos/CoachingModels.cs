using System.Text.Json.Serialization;

namespace CS2Clipper.Core.Demos;

public sealed class SprayBulletStat
{
    [JsonPropertyName("bullet")] public int Bullet { get; set; }
    [JsonPropertyName("samples")] public int Samples { get; set; }
    [JsonPropertyName("hits")] public int Hits { get; set; }
    [JsonPropertyName("d_pitch_sum")] public double DPitchSum { get; set; }
    [JsonPropertyName("d_yaw_sum")] public double DYawSum { get; set; }
}

public sealed class WeaponCoachingStats
{
    [JsonPropertyName("weapon")] public string Weapon { get; set; } = "";
    [JsonPropertyName("shots")] public int Shots { get; set; }
    [JsonPropertyName("hits")] public int Hits { get; set; }
    [JsonPropertyName("kills")] public int Kills { get; set; }
    [JsonPropertyName("headshots")] public int Headshots { get; set; }
    [JsonPropertyName("damage")] public int Damage { get; set; }
    [JsonPropertyName("spray_shots")] public int SprayShots { get; set; }
    [JsonPropertyName("spray_hits")] public int SprayHits { get; set; }
    [JsonPropertyName("proper_strafe_shots")] public int ProperStrafeShots { get; set; }
    [JsonPropertyName("strafe_eligible_shots")] public int StrafeEligibleShots { get; set; }
    [JsonPropertyName("spray_buckets")] public List<SprayBulletStat>? SprayBuckets { get; set; }
}

public sealed class RangeBandStats
{
    [JsonPropertyName("kills")] public int Kills { get; set; }
    [JsonPropertyName("deaths")] public int Deaths { get; set; }
    [JsonPropertyName("damage")] public int Damage { get; set; }
}

/// <summary>
/// Compact per-player, per-match Tier 1 + Tier 2 telemetry extracted in a single DemoFile pass.
/// Stored as JSON inside SQLite (<c>player_match_stats</c>) with zero raw tick bloat.
/// </summary>
public sealed class PlayerMatchStats
{
    [JsonPropertyName("match_id")] public string MatchId { get; set; } = "";
    [JsonPropertyName("steamid64"), JsonConverter(typeof(SteamId64JsonConverter))] public ulong SteamId64 { get; set; }
    [JsonPropertyName("player_name")] public string PlayerName { get; set; } = "";
    [JsonPropertyName("map")] public string Map { get; set; } = "";
    [JsonPropertyName("map_display")] public string MapDisplay { get; set; } = "";
    [JsonPropertyName("played_at_utc")] public long PlayedAtUtc { get; set; }
    [JsonPropertyName("rounds_played")] public int RoundsPlayed { get; set; }
    [JsonPropertyName("rounds_won")] public int RoundsWon { get; set; }
    [JsonPropertyName("won_match")] public bool WonMatch { get; set; }

    // Tier 1: core impact & economy/utility
    [JsonPropertyName("kills")] public int Kills { get; set; }
    [JsonPropertyName("deaths")] public int Deaths { get; set; }
    [JsonPropertyName("assists")] public int Assists { get; set; }
    [JsonPropertyName("headshots")] public int Headshots { get; set; }
    [JsonPropertyName("total_damage")] public int TotalDamage { get; set; }
    [JsonPropertyName("kast_rounds")] public int KastRounds { get; set; }
    [JsonPropertyName("opening_wins")] public int OpeningWins { get; set; }
    [JsonPropertyName("opening_losses")] public int OpeningLosses { get; set; }
    [JsonPropertyName("trade_kills")] public int TradeKills { get; set; }
    [JsonPropertyName("deaths_traded")] public int DeathsTraded { get; set; }
    [JsonPropertyName("clutches_attempted")] public int ClutchesAttempted { get; set; }
    [JsonPropertyName("clutches_won")] public int ClutchesWon { get; set; }

    [JsonPropertyName("flashes_thrown")] public int FlashesThrown { get; set; }
    [JsonPropertyName("enemies_flashed")] public int EnemiesFlashed { get; set; }
    [JsonPropertyName("enemy_flash_s")] public double EnemyFlashS { get; set; }
    [JsonPropertyName("team_flashes")] public int TeamFlashes { get; set; }
    [JsonPropertyName("team_flash_s")] public double TeamFlashS { get; set; }
    [JsonPropertyName("smokes_thrown")] public int SmokesThrown { get; set; }
    [JsonPropertyName("hes_thrown")] public int HesThrown { get; set; }
    [JsonPropertyName("molotovs_thrown")] public int MolotovsThrown { get; set; }
    [JsonPropertyName("he_damage")] public int HeDamage { get; set; }
    [JsonPropertyName("fire_damage")] public int FireDamage { get; set; }
    [JsonPropertyName("unused_util_on_death")] public int UnusedUtilOnDeath { get; set; }
    [JsonPropertyName("unused_util_value_on_death")] public int UnusedUtilValueOnDeath { get; set; }

    // Tier 2: mechanical diagnostics
    [JsonPropertyName("shots_fired")] public int ShotsFired { get; set; }
    [JsonPropertyName("shots_hit")] public int ShotsHit { get; set; }
    [JsonPropertyName("head_hits")] public int HeadHits { get; set; }
    [JsonPropertyName("chest_hits")] public int ChestHits { get; set; }
    [JsonPropertyName("stomach_hits")] public int StomachHits { get; set; }
    [JsonPropertyName("limb_hits")] public int LimbHits { get; set; }

    [JsonPropertyName("proper_strafe_shots")] public int ProperStrafeShots { get; set; }
    [JsonPropertyName("strafe_eligible_shots")] public int StrafeEligibleShots { get; set; }
    [JsonPropertyName("rifle_proper_strafe_shots")] public int RifleProperStrafeShots { get; set; }
    [JsonPropertyName("rifle_strafe_shots")] public int RifleStrafeShots { get; set; }

    [JsonPropertyName("burst_shots")] public int BurstShots { get; set; }
    [JsonPropertyName("burst_hits")] public int BurstHits { get; set; }
    [JsonPropertyName("spray_shots")] public int SprayShots { get; set; }
    [JsonPropertyName("spray_hits")] public int SprayHits { get; set; }
    [JsonPropertyName("spray_kills")] public int SprayKills { get; set; }

    [JsonPropertyName("ttd_ms_sum")] public double TtdMsSum { get; set; }
    [JsonPropertyName("ttd_count")] public int TtdCount { get; set; }

    [JsonPropertyName("crosshair_err_deg_sum")] public double CrosshairErrDegSum { get; set; }
    [JsonPropertyName("crosshair_pitch_err_deg_sum")] public double CrosshairPitchErrDegSum { get; set; }
    [JsonPropertyName("crosshair_err_count")] public int CrosshairErrCount { get; set; }

    [JsonPropertyName("range_close")] public RangeBandStats RangeClose { get; set; } = new();
    [JsonPropertyName("range_mid")] public RangeBandStats RangeMid { get; set; } = new();
    [JsonPropertyName("range_long")] public RangeBandStats RangeLong { get; set; } = new();

    [JsonPropertyName("weapons")] public List<WeaponCoachingStats> Weapons { get; set; } = [];
    [JsonPropertyName("rating")] public double Rating { get; set; }
}

public sealed record CoachScoreCard(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("score")] int Score,
    [property: JsonPropertyName("delta")] int? Delta,
    [property: JsonPropertyName("primary")] string Primary,
    [property: JsonPropertyName("detail")] string Detail);

public sealed record CoachDrillDto(
    [property: JsonPropertyName("name")] string Name,
    [property: JsonPropertyName("url")] string Url,
    [property: JsonPropertyName("console_cmd")] string ConsoleCmd,
    [property: JsonPropertyName("focus")] string Focus);

public sealed record CoachWeakSpot(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("title")] string Title,
    [property: JsonPropertyName("severity")] string Severity,
    [property: JsonPropertyName("metric")] string Metric,
    [property: JsonPropertyName("target")] string Target,
    [property: JsonPropertyName("advice")] string Advice,
    [property: JsonPropertyName("drills")] List<CoachDrillDto> Drills);

public sealed record CoachTrendPoint(
    [property: JsonPropertyName("match_id")] string MatchId,
    [property: JsonPropertyName("map")] string Map,
    [property: JsonPropertyName("played_at_utc")] long PlayedAtUtc,
    [property: JsonPropertyName("rating")] double Rating,
    [property: JsonPropertyName("adr")] double Adr,
    [property: JsonPropertyName("kast_pct")] double KastPct,
    [property: JsonPropertyName("hs_pct")] double HsPct,
    [property: JsonPropertyName("counter_strafe_pct")] double CounterStrafePct,
    [property: JsonPropertyName("accuracy_pct")] double AccuracyPct,
    [property: JsonPropertyName("spray_acc_pct")] double SprayAccPct,
    [property: JsonPropertyName("ttd_ms")] double? TtdMs,
    [property: JsonPropertyName("crosshair_err_deg")] double? CrosshairErrDeg,
    [property: JsonPropertyName("kills")] int Kills,
    [property: JsonPropertyName("deaths")] int Deaths,
    [property: JsonPropertyName("assists")] int Assists,
    [property: JsonPropertyName("won")] bool Won,
    [property: JsonPropertyName("enemy_flash_s")] double EnemyFlashS = 0,
    [property: JsonPropertyName("team_flash_s")] double TeamFlashS = 0,
    [property: JsonPropertyName("util_dmg")] int UtilDmg = 0,
    [property: JsonPropertyName("unused_util_on_death")] int UnusedUtilOnDeath = 0,
    [property: JsonPropertyName("opening_wins")] int OpeningWins = 0,
    [property: JsonPropertyName("opening_losses")] int OpeningLosses = 0);

public sealed record CoachMapSummary(
    [property: JsonPropertyName("map")] string Map,
    [property: JsonPropertyName("map_display")] string MapDisplay,
    [property: JsonPropertyName("matches")] int Matches,
    [property: JsonPropertyName("win_pct")] double WinPct,
    [property: JsonPropertyName("rating")] double Rating,
    [property: JsonPropertyName("adr")] double Adr,
    [property: JsonPropertyName("kast_pct")] double KastPct,
    [property: JsonPropertyName("opening_wr")] double OpeningWr,
    [property: JsonPropertyName("workshop_url")] string WorkshopUrl);

public sealed record CoachSprayBulletSummary(
    [property: JsonPropertyName("bullet")] int Bullet,
    [property: JsonPropertyName("samples")] int Samples,
    [property: JsonPropertyName("hits")] int Hits,
    [property: JsonPropertyName("hit_pct")] double HitPct,
    [property: JsonPropertyName("avg_pull_down_deg")] double AvgPullDownDeg,
    [property: JsonPropertyName("avg_horiz_deg")] double AvgHorizDeg);

public sealed record CoachWeaponSummary(
    [property: JsonPropertyName("weapon")] string Weapon,
    [property: JsonPropertyName("shots")] int Shots,
    [property: JsonPropertyName("hits")] int Hits,
    [property: JsonPropertyName("kills")] int Kills,
    [property: JsonPropertyName("accuracy_pct")] double AccuracyPct,
    [property: JsonPropertyName("hs_pct")] double HsPct,
    [property: JsonPropertyName("spray_acc_pct")] double SprayAccPct,
    [property: JsonPropertyName("counter_strafe_pct")] double CounterStrafePct,
    [property: JsonPropertyName("spray_pattern")] List<CoachSprayBulletSummary>? SprayPattern = null);

public sealed record CoachRangeSummary(
    [property: JsonPropertyName("band")] string Band,
    [property: JsonPropertyName("kills")] int Kills,
    [property: JsonPropertyName("deaths")] int Deaths,
    [property: JsonPropertyName("kd")] double Kd,
    [property: JsonPropertyName("damage")] int Damage);

public sealed record CoachReport(
    [property: JsonPropertyName("match_count")] int MatchCount,
    [property: JsonPropertyName("rounds_played")] int RoundsPlayed,
    [property: JsonPropertyName("local_score")] double LocalScore,
    [property: JsonPropertyName("adr")] double Adr,
    [property: JsonPropertyName("kd")] double Kd,
    [property: JsonPropertyName("kast_pct")] double KastPct,
    [property: JsonPropertyName("hs_pct")] double HsPct,
    [property: JsonPropertyName("counter_strafe_pct")] double CounterStrafePct,
    [property: JsonPropertyName("accuracy_pct")] double AccuracyPct,
    [property: JsonPropertyName("burst_acc_pct")] double BurstAccPct,
    [property: JsonPropertyName("spray_acc_pct")] double SprayAccPct,
    [property: JsonPropertyName("avg_ttd_ms")] double? AvgTtdMs,
    [property: JsonPropertyName("avg_crosshair_err_deg")] double? AvgCrosshairErrDeg,
    [property: JsonPropertyName("avg_crosshair_pitch_deg")] double? AvgCrosshairPitchDeg,
    [property: JsonPropertyName("opening_wr")] double OpeningWr,
    [property: JsonPropertyName("trade_pct")] double TradePct,
    [property: JsonPropertyName("untraded_death_pct")] double UntradedDeathPct,
    [property: JsonPropertyName("enemy_flash_s_per_match")] double EnemyFlashSPerMatch,
    [property: JsonPropertyName("team_flash_s_per_match")] double TeamFlashSPerMatch,
    [property: JsonPropertyName("util_dmg_per_match")] double UtilDmgPerMatch,
    [property: JsonPropertyName("unused_util_per_death")] double UnusedUtilPerDeath,
    [property: JsonPropertyName("clutch_wr")] double ClutchWr,
    [property: JsonPropertyName("hit_head_pct")] double HitHeadPct,
    [property: JsonPropertyName("hit_chest_pct")] double HitChestPct,
    [property: JsonPropertyName("hit_stomach_pct")] double HitStomachPct,
    [property: JsonPropertyName("hit_limb_pct")] double HitLimbPct,
    [property: JsonPropertyName("cards")] List<CoachScoreCard> Cards,
    [property: JsonPropertyName("weak_spots")] List<CoachWeakSpot> WeakSpots,
    [property: JsonPropertyName("trends")] List<CoachTrendPoint> Trends,
    [property: JsonPropertyName("maps")] List<CoachMapSummary> Maps,
    [property: JsonPropertyName("weapons")] List<CoachWeaponSummary> Weapons,
    [property: JsonPropertyName("ranges")] List<CoachRangeSummary> Ranges);
