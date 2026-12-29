using System.Text.Json.Serialization;

namespace ClipSharp.Core.Demos;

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

public sealed class SideMatchStats
{
    [JsonPropertyName("rounds")] public int Rounds { get; set; }
    [JsonPropertyName("rounds_won")] public int RoundsWon { get; set; }
    [JsonPropertyName("kills")] public int Kills { get; set; }
    [JsonPropertyName("deaths")] public int Deaths { get; set; }
    [JsonPropertyName("assists")] public int Assists { get; set; }
    [JsonPropertyName("headshots")] public int Headshots { get; set; }
    [JsonPropertyName("damage")] public int Damage { get; set; }
    [JsonPropertyName("kast_rounds")] public int KastRounds { get; set; }
    [JsonPropertyName("opening_wins")] public int OpeningWins { get; set; }
    [JsonPropertyName("opening_losses")] public int OpeningLosses { get; set; }
}

public sealed class EconBandStats
{
    [JsonPropertyName("kills")] public int Kills { get; set; }
    [JsonPropertyName("deaths")] public int Deaths { get; set; }
    [JsonPropertyName("damage")] public int Damage { get; set; }
}

public sealed class ClutchTierStats
{
    [JsonPropertyName("attempts")] public int Attempts { get; set; }
    [JsonPropertyName("wins")] public int Wins { get; set; }
    [JsonPropertyName("saves")] public int Saves { get; set; }
}

public sealed record MapHeatPoint(
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y,
    [property: JsonPropertyName("k")] string Kind,
    [property: JsonPropertyName("s")] int Side,
    [property: JsonPropertyName("r")] int Round = 0,
    [property: JsonPropertyName("w")] string? Weapon = null,
    [property: JsonPropertyName("hs")] bool Headshot = false,
    [property: JsonPropertyName("ox")] int? OtherX = null,
    [property: JsonPropertyName("oy")] int? OtherY = null,
    [property: JsonPropertyName("dm")] int? DistM = null,
    [property: JsonPropertyName("rs")] string? Reason = null,
    [property: JsonPropertyName("tip")] string? Tip = null,
    [property: JsonPropertyName("hw")] string? HeldWeapon = null,
    [property: JsonPropertyName("z")] int? Z = null,
    [property: JsonPropertyName("tk")] int? Tick = null);

/// <summary>How one round ended for the player. Side is 2 (T) or 3 (CT).</summary>
public sealed record RoundResult(
    [property: JsonPropertyName("r")] int Round,
    [property: JsonPropertyName("w")] bool Won,
    [property: JsonPropertyName("s")] int Side);

/// <summary>One bullet aimed at an enemy. The aim point is where the crosshair line crossed the enemy, before random spread.</summary>
public sealed record AimShot(
    [property: JsonPropertyName("i")] int Bullet,
    /// <summary>Hit group (1 head, 2 chest, 3 stomach, 4/5 arms, 6/7 legs, 8 neck), or 0 for a miss.</summary>
    [property: JsonPropertyName("h")] int HitGroup,
    [property: JsonPropertyName("d")] int Damage,
    /// <summary>Game units right (+) or left (-) of the enemy's middle, as the shooter saw it.</summary>
    [property: JsonPropertyName("x")] int X,
    /// <summary>Height above the enemy's feet, scaled to a standing body of 72 units.</summary>
    [property: JsonPropertyName("y")] int Y,
    /// <summary>Why it missed: "m" moving, "s" aim was on the body (spread or cover), "r" off after bullet 3, "a" off on bullets 1 to 3.</summary>
    [property: JsonPropertyName("c"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Cause = null);

/// <summary>One bullet that hit the player.</summary>
public sealed record AimHitTaken(
    [property: JsonPropertyName("h")] int HitGroup,
    [property: JsonPropertyName("d")] int Damage);

/// <summary>Shots traded with one enemy without a long pause.</summary>
public sealed class AimFight
{
    [JsonPropertyName("r")] public int Round { get; set; }
    [JsonPropertyName("tk")] public int Tick { get; set; }
    [JsonPropertyName("s")] public int Side { get; set; }
    [JsonPropertyName("en")] public string Enemy { get; set; } = "";
    [JsonPropertyName("w")] public string Weapon { get; set; } = "";
    [JsonPropertyName("ew")] public string EnemyWeapon { get; set; } = "";
    [JsonPropertyName("dm")] public int DistM { get; set; }
    [JsonPropertyName("k")] public bool Killed { get; set; }
    [JsonPropertyName("x")] public bool Died { get; set; }
    [JsonPropertyName("sh")] public List<AimShot> Shots { get; set; } = [];
    [JsonPropertyName("ht")] public List<AimHitTaken> HitsTaken { get; set; } = [];
}

public sealed class DisciplineStats
{
    [JsonPropertyName("greedy_repeeks")] public int GreedyRepeeks { get; set; }
    [JsonPropertyName("swung_after_kill")] public int SwungAfterKill { get; set; }
    [JsonPropertyName("caught_util_deaths")] public int CaughtUtilDeaths { get; set; }
    [JsonPropertyName("caught_knife_deaths")] public int CaughtKnifeDeaths { get; set; }
    [JsonPropertyName("caught_c4_deaths")] public int CaughtC4Deaths { get; set; }
    [JsonPropertyName("bad_reload_deaths")] public int BadReloadDeaths { get; set; }
    [JsonPropertyName("early_crouch_shots")] public int EarlyCrouchShots { get; set; }
    [JsonPropertyName("early_rifle_shots")] public int EarlyRifleShots { get; set; }
    [JsonPropertyName("b1_hit_lost")] public int Bullet1HitLost { get; set; }
    [JsonPropertyName("man_up_deaths")] public int ManUpDeaths { get; set; }
    [JsonPropertyName("post_plant_t_deaths")] public int PostPlantTDeaths { get; set; }
    [JsonPropertyName("saves")] public int Saves { get; set; }
    [JsonPropertyName("self_flashes")] public int SelfFlashes { get; set; }
    [JsonPropertyName("self_blind_deaths")] public int SelfBlindDeaths { get; set; }
    [JsonPropertyName("h1_rounds")] public int H1Rounds { get; set; }
    [JsonPropertyName("h1_dmg")] public int H1Damage { get; set; }
    [JsonPropertyName("h1_kills")] public int H1Kills { get; set; }
    [JsonPropertyName("h1_deaths")] public int H1Deaths { get; set; }
    [JsonPropertyName("h2_rounds")] public int H2Rounds { get; set; }
    [JsonPropertyName("h2_dmg")] public int H2Damage { get; set; }
    [JsonPropertyName("h2_kills")] public int H2Kills { get; set; }
    [JsonPropertyName("h2_deaths")] public int H2Deaths { get; set; }
    [JsonPropertyName("h1_side")] public int H1Side { get; set; }
    [JsonPropertyName("h2_side")] public int H2Side { get; set; }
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
    /// <summary>Round by round. Empty for matches saved before this was recorded.</summary>
    [JsonPropertyName("round_log")] public List<RoundResult> RoundLog { get; set; } = [];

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

    // Extended Leetify-style offline diagnostics (nullable/defaulted for backward compatibility)
    [JsonPropertyName("side_ct")] public SideMatchStats? SideCt { get; set; }
    [JsonPropertyName("side_t")] public SideMatchStats? SideT { get; set; }
    [JsonPropertyName("econ_eco")] public EconBandStats? EconEco { get; set; }
    [JsonPropertyName("econ_force")] public EconBandStats? EconForce { get; set; }
    [JsonPropertyName("econ_full")] public EconBandStats? EconFull { get; set; }
    [JsonPropertyName("clutch_1v1")] public ClutchTierStats? Clutch1v1 { get; set; }
    [JsonPropertyName("clutch_1v2")] public ClutchTierStats? Clutch1v2 { get; set; }
    [JsonPropertyName("clutch_1v3")] public ClutchTierStats? Clutch1v3 { get; set; }
    [JsonPropertyName("clutch_1v4p")] public ClutchTierStats? Clutch1v4Plus { get; set; }
    [JsonPropertyName("flash_assists")] public int FlashAssists { get; set; }
    [JsonPropertyName("trade_time_ms_sum")] public double TradeTimeMsSum { get; set; }
    [JsonPropertyName("trade_time_count")] public int TradeTimeCount { get; set; }
    [JsonPropertyName("death_traded_ms_sum")] public double DeathTradedMsSum { get; set; }
    [JsonPropertyName("death_traded_count")] public int DeathTradedCount { get; set; }
    [JsonPropertyName("death_mate_dist_sum")] public double DeathTeammateDistSum { get; set; }
    [JsonPropertyName("death_mate_dist_count")] public int DeathTeammateDistCount { get; set; }
    [JsonPropertyName("crossfire_deaths")] public int CrossfireDeaths { get; set; }
    [JsonPropertyName("heat_points")] public List<MapHeatPoint>? HeatPoints { get; set; }
    [JsonPropertyName("discipline")] public DisciplineStats? Discipline { get; set; }
    /// <summary>Null for matches scanned before this was recorded.</summary>
    [JsonPropertyName("aim_fights"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<AimFight>? AimFights { get; set; }

    // V2 combat-filtered & context-aware diagnostics (backward-compatible defaults for older SQLite rows)
    [JsonPropertyName("has_v2_telemetry")] public bool HasV2Telemetry { get; set; }
    [JsonPropertyName("tradeable_deaths")] public int TradeableDeaths { get; set; }
    [JsonPropertyName("spam_shots")] public int SpamShots { get; set; }
    [JsonPropertyName("early_unused_util")] public int EarlyUnusedUtilOnDeath { get; set; }
    [JsonPropertyName("econ_pistol")] public EconBandStats? EconPistol { get; set; }
    [JsonPropertyName("econ_gun")] public EconBandStats? EconGun { get; set; }
    [JsonPropertyName("econ_antieco")] public EconBandStats? EconAntiEco { get; set; }
    [JsonPropertyName("econ_hero")] public EconBandStats? EconHero { get; set; }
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

public sealed record CoachSideSummary(
    [property: JsonPropertyName("side")] string Side,
    [property: JsonPropertyName("rounds")] int Rounds,
    [property: JsonPropertyName("win_pct")] double WinPct,
    [property: JsonPropertyName("kills")] int Kills,
    [property: JsonPropertyName("deaths")] int Deaths,
    [property: JsonPropertyName("kd")] double Kd,
    [property: JsonPropertyName("adr")] double Adr,
    [property: JsonPropertyName("kast_pct")] double KastPct,
    [property: JsonPropertyName("hs_pct")] double HsPct,
    [property: JsonPropertyName("opening_wr")] double OpeningWr);

public sealed record CoachEconSummary(
    [property: JsonPropertyName("band")] string Band,
    [property: JsonPropertyName("kills")] int Kills,
    [property: JsonPropertyName("deaths")] int Deaths,
    [property: JsonPropertyName("kd")] double Kd,
    [property: JsonPropertyName("damage")] int Damage);

public sealed record CoachClutchTierSummary(
    [property: JsonPropertyName("tier")] string Tier,
    [property: JsonPropertyName("attempts")] int Attempts,
    [property: JsonPropertyName("wins")] int Wins,
    [property: JsonPropertyName("saves")] int Saves,
    [property: JsonPropertyName("win_pct")] double WinPct);

public sealed record CoachTradeDetail(
    [property: JsonPropertyName("trade_kills")] int TradeKills,
    [property: JsonPropertyName("deaths_traded")] int DeathsTraded,
    [property: JsonPropertyName("total_deaths")] int TotalDeaths,
    [property: JsonPropertyName("death_traded_pct")] double DeathTradedPct,
    [property: JsonPropertyName("avg_trade_ms")] double? AvgTradeMs,
    [property: JsonPropertyName("avg_traded_ms")] double? AvgTradedMs);

public sealed record CoachPositioningSummary(
    [property: JsonPropertyName("avg_mate_dist_m")] double? AvgMateDistM,
    [property: JsonPropertyName("crossfire_deaths")] int CrossfireDeaths,
    [property: JsonPropertyName("crossfire_pct")] double CrossfirePct);

public sealed record CoachUtilitySummary(
    [property: JsonPropertyName("flashes_thrown")] int FlashesThrown,
    [property: JsonPropertyName("enemies_flashed")] int EnemiesFlashed,
    [property: JsonPropertyName("enemies_per_flash")] double EnemiesPerFlash,
    [property: JsonPropertyName("flash_assists")] int FlashAssists,
    [property: JsonPropertyName("enemy_flash_s")] double EnemyFlashS,
    [property: JsonPropertyName("team_flashes")] int TeamFlashes,
    [property: JsonPropertyName("team_flash_s")] double TeamFlashS,
    [property: JsonPropertyName("smokes_thrown")] int SmokesThrown,
    [property: JsonPropertyName("hes_thrown")] int HesThrown,
    [property: JsonPropertyName("molotovs_thrown")] int MolotovsThrown,
    [property: JsonPropertyName("he_damage")] int HeDamage,
    [property: JsonPropertyName("fire_damage")] int FireDamage,
    [property: JsonPropertyName("unused_util_count")] int UnusedUtilCount,
    [property: JsonPropertyName("unused_util_value")] int UnusedUtilValue);

public sealed record CoachHeatmapPoint(
    [property: JsonPropertyName("map")] string Map,
    [property: JsonPropertyName("x")] int X,
    [property: JsonPropertyName("y")] int Y,
    [property: JsonPropertyName("k")] string Kind,
    [property: JsonPropertyName("s")] int Side,
    [property: JsonPropertyName("r")] int Round = 0,
    [property: JsonPropertyName("w")] string? Weapon = null,
    [property: JsonPropertyName("hs")] bool Headshot = false,
    [property: JsonPropertyName("ox")] int? OtherX = null,
    [property: JsonPropertyName("oy")] int? OtherY = null,
    [property: JsonPropertyName("dm")] int? DistM = null,
    [property: JsonPropertyName("rs")] string? Reason = null,
    [property: JsonPropertyName("tip")] string? Tip = null,
    [property: JsonPropertyName("mid")] string? MatchId = null,
    [property: JsonPropertyName("hw")] string? HeldWeapon = null,
    [property: JsonPropertyName("z")] int? Z = null,
    [property: JsonPropertyName("tk")] int? Tick = null);

public sealed record CoachSessionFatiguePoint(
    [property: JsonPropertyName("game_num")] string GameNum,
    [property: JsonPropertyName("matches")] int Matches,
    [property: JsonPropertyName("avg_rating")] double AvgRating,
    [property: JsonPropertyName("avg_adr")] double AvgAdr);

public sealed record CoachDisciplineSummary(
    [property: JsonPropertyName("greedy_repeeks")] int GreedyRepeeks,
    [property: JsonPropertyName("swung_after_kill")] int SwungAfterKill,
    [property: JsonPropertyName("caught_util_deaths")] int CaughtUtilDeaths,
    [property: JsonPropertyName("caught_knife_deaths")] int CaughtKnifeDeaths,
    [property: JsonPropertyName("caught_c4_deaths")] int CaughtC4Deaths,
    [property: JsonPropertyName("bad_reload_deaths")] int BadReloadDeaths,
    [property: JsonPropertyName("early_crouch_pct")] double EarlyCrouchPct,
    [property: JsonPropertyName("b1_hit_lost")] int Bullet1HitLost,
    [property: JsonPropertyName("man_up_deaths")] int ManUpDeaths,
    [property: JsonPropertyName("post_plant_t_deaths")] int PostPlantTDeaths,
    [property: JsonPropertyName("saves")] int Saves,
    [property: JsonPropertyName("self_flashes")] int SelfFlashes,
    [property: JsonPropertyName("self_blind_deaths")] int SelfBlindDeaths,
    [property: JsonPropertyName("h1_adr")] double H1Adr,
    [property: JsonPropertyName("h2_adr")] double H2Adr,
    [property: JsonPropertyName("h1_kd")] double H1Kd,
    [property: JsonPropertyName("h2_kd")] double H2Kd,
    [property: JsonPropertyName("fatigue")] List<CoachSessionFatiguePoint> Fatigue,
    [property: JsonPropertyName("score")] int Score = 0,
    [property: JsonPropertyName("side_adj_h2_delta")] double? SideAdjH2Delta = null,
    [property: JsonPropertyName("greedy_repeeks_per_100k")] double GreedyRepeeksPer100K = 0,
    [property: JsonPropertyName("bad_reload_pct_of_deaths")] double BadReloadPctOfDeaths = 0,
    [property: JsonPropertyName("caught_pct_of_deaths")] double CaughtPctOfDeaths = 0,
    [property: JsonPropertyName("man_up_pct_of_deaths")] double ManUpPctOfDeaths = 0,
    [property: JsonPropertyName("first_hit_conv_pct")] double? FirstHitConvPct = null);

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
    [property: JsonPropertyName("ranges")] List<CoachRangeSummary> Ranges,
    [property: JsonPropertyName("side_ct")] CoachSideSummary? SideCt = null,
    [property: JsonPropertyName("side_t")] CoachSideSummary? SideT = null,
    [property: JsonPropertyName("econ")] List<CoachEconSummary>? Econ = null,
    [property: JsonPropertyName("eco_adjusted_rating")] double? EcoAdjustedRating = null,
    [property: JsonPropertyName("clutch_tiers")] List<CoachClutchTierSummary>? ClutchTiers = null,
    [property: JsonPropertyName("trade_detail")] CoachTradeDetail? TradeDetail = null,
    [property: JsonPropertyName("positioning")] CoachPositioningSummary? Positioning = null,
    [property: JsonPropertyName("utility")] CoachUtilitySummary? Utility = null,
    [property: JsonPropertyName("heatmap_points")] List<CoachHeatmapPoint>? HeatmapPoints = null,
    [property: JsonPropertyName("discipline")] CoachDisciplineSummary? Discipline = null,
    [property: JsonPropertyName("rifle_hs_pct")] double? RifleHsPct = null,
    [property: JsonPropertyName("opening_involvement_pct")] double OpeningInvolvementPct = 0);
