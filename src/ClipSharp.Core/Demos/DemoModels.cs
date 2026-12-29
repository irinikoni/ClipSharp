using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ClipSharp.Core.Demos;

/// <summary>
/// SteamID64 values are opaque 64-bit identifiers above JavaScript's safe-integer range, so they
/// are emitted as JSON strings (never numbers). Legacy payloads that carried them as (rounded)
/// JSON numbers are still accepted on read. Works with source generation / AOT.
/// </summary>
public sealed class SteamId64JsonConverter : JsonConverter<ulong>
{
    // Tolerate explicit nulls in legacy payloads by reading them as 0.
    public override bool HandleNull => true;

    public override ulong Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return 0;
            case JsonTokenType.String:
                var s = reader.GetString();
                if (string.IsNullOrWhiteSpace(s)) return 0;
                if (ulong.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                    return parsed;
                throw new JsonException($"Invalid SteamID64 string '{s}'.");
            case JsonTokenType.Number:
                if (reader.TryGetUInt64(out var n)) return n;
                throw new JsonException("SteamID64 number is outside the UInt64 range.");
            default:
                throw new JsonException($"Unexpected token {reader.TokenType} for SteamID64.");
        }
    }

    public override void Write(Utf8JsonWriter writer, ulong value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToString(CultureInfo.InvariantCulture));
}

public sealed record PlayerInfo(
    int Slot,
    int SpecSlot,
    string Name,
    [property: JsonConverter(typeof(SteamId64JsonConverter))] ulong SteamId64,
    uint AccountId,
    bool IsBot,
    List<string>? Aliases = null);

public sealed record KillInfo(
    [property: JsonPropertyName("tick")] int Tick,
    [property: JsonPropertyName("time_s")] double TimeS,
    [property: JsonPropertyName("gap_s")] double GapS,
    [property: JsonPropertyName("attacker_slot")] int? AttackerSlot,
    [property: JsonPropertyName("attacker_steamid64"), JsonConverter(typeof(SteamId64JsonConverter))] ulong AttackerSteamId64,
    [property: JsonPropertyName("attacker")] string Attacker,
    [property: JsonPropertyName("victim_slot")] int? VictimSlot,
    [property: JsonPropertyName("victim")] string Victim,
    [property: JsonPropertyName("weapon")] string Weapon,
    [property: JsonPropertyName("headshot")] bool Headshot,
    [property: JsonPropertyName("thru_smoke")] bool ThruSmoke,
    [property: JsonPropertyName("no_scope")] bool NoScope,
    [property: JsonPropertyName("attacker_blind")] bool AttackerBlind,
    [property: JsonPropertyName("penetrated")] int Penetrated,
    [property: JsonPropertyName("attacker_in_air")] bool AttackerInAir,
    [property: JsonPropertyName("tags")] List<string> Tags);

public sealed record ActionTick(
    int Tick,
    int Weight,
    [property: JsonConverter(typeof(SteamId64JsonConverter))] ulong PlayerSteamId64);

public sealed record ClipSegment(
    [property: JsonPropertyName("start_tick")] int StartTick,
    [property: JsonPropertyName("end_tick")] int EndTick);

public sealed record ParsedRound(
    int Round,
    int PrestartTick,
    int? FreezeEndTick,
    int? EndTick,
    int? WinnerTeam,
    List<KillInfo> Kills,
    Dictionary<ulong, int> Clutch1vXBySteamId,
    Dictionary<ulong, bool> ClutchWonBySteamId,
    List<ActionTick>? Actions = null,
    HashSet<ulong>? SurvivedSteamIds = null);

public sealed record ParsedMatch(
    string DemoPath,
    string MatchId,
    string MapName,
    string MapDisplay,
    double TickRate,
    int PlaybackTicks,
    double PlaybackTimeS,
    int? NetworkProtocol,
    long MtimeUnix,
    string MtimeStr,
    List<PlayerInfo> Players,
    List<ParsedRound> Rounds,
    List<PlayerMatchStats>? PlayerStats = null,
    bool HasVoice = false);

public sealed class HighlightItem
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("match_id")] public string MatchId { get; set; } = "";
    [JsonPropertyName("demo_path")] public string DemoPath { get; set; } = "";
    [JsonPropertyName("map")] public string Map { get; set; } = "";
    [JsonPropertyName("map_display")] public string MapDisplay { get; set; } = "";
    [JsonPropertyName("network_protocol")] public int? NetworkProtocol { get; set; }
    [JsonPropertyName("protocol_status")] public string ProtocolStatus { get; set; } = "unknown";
    [JsonPropertyName("mtime")] public long Mtime { get; set; }
    [JsonPropertyName("mtime_str")] public string MtimeStr { get; set; } = "";
    [JsonPropertyName("round")] public int Round { get; set; }
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("player_name")] public string PlayerName { get; set; } = "";
    [JsonPropertyName("player_steamid64"), JsonConverter(typeof(SteamId64JsonConverter))] public ulong PlayerSteamId64 { get; set; }
    [JsonPropertyName("player_accountid")] public uint PlayerAccountId { get; set; }
    [JsonPropertyName("player_spec_slot")] public int PlayerSpecSlot { get; set; }
    [JsonPropertyName("kills_count")] public int KillsCount { get; set; }
    [JsonPropertyName("hs_count")] public int HsCount { get; set; }
    [JsonPropertyName("clutch_1vx")] public int Clutch1vX { get; set; }
    [JsonPropertyName("clutch_won")] public bool ClutchWon { get; set; }
    [JsonPropertyName("has_smoke")] public bool HasSmoke { get; set; }
    [JsonPropertyName("has_wall")] public bool HasWall { get; set; }
    [JsonPropertyName("has_blind")] public bool HasBlind { get; set; }
    [JsonPropertyName("has_noscope")] public bool HasNoScope { get; set; }
    [JsonPropertyName("has_air")] public bool HasAir { get; set; }
    [JsonPropertyName("smoke_count")] public int SmokeCount { get; set; }
    [JsonPropertyName("wall_count")] public int WallCount { get; set; }
    [JsonPropertyName("blind_count")] public int BlindCount { get; set; }
    [JsonPropertyName("noscope_count")] public int NoScopeCount { get; set; }
    [JsonPropertyName("air_count")] public int AirCount { get; set; }
    [JsonPropertyName("weapons")] public List<string> Weapons { get; set; } = [];
    [JsonPropertyName("tags")] public List<string> Tags { get; set; } = [];
    [JsonPropertyName("suggested_variants")] public List<string> SuggestedVariants { get; set; } = ["live"];
    [JsonPropertyName("first_kill_tick")] public int FirstKillTick { get; set; }
    [JsonPropertyName("last_kill_tick")] public int LastKillTick { get; set; }
    [JsonPropertyName("start_tick")] public int StartTick { get; set; }
    [JsonPropertyName("end_tick")] public int EndTick { get; set; }
    [JsonPropertyName("span_s")] public double SpanS { get; set; }
    [JsonPropertyName("est_duration_s")] public double EstDurationS { get; set; }
    [JsonPropertyName("tickrate")] public double TickRate { get; set; } = 64.0;
    [JsonPropertyName("score")] public int Score { get; set; }
    [JsonPropertyName("kills")] public List<KillInfo> Kills { get; set; } = [];
    [JsonPropertyName("segments")] public List<ClipSegment> Segments { get; set; } = [];
    /// <summary>The demo holds voice chat. Valve matchmaking demos never do.</summary>
    [JsonPropertyName("has_voice")] public bool HasVoice { get; set; }
    [JsonPropertyName("has_dead_time_cut")] public bool HasDeadTimeCut { get; set; }
    [JsonPropertyName("is_rendered")] public bool IsRendered { get; set; }
    /// <summary>Variant ids that already have a clip for this highlight in the Exports folder.</summary>
    [JsonPropertyName("exported_variants")] public List<string> ExportedVariants { get; set; } = [];
}

public sealed record ValueGateResult(
    bool Keep,
    string Reason,
    int BestScore,
    int BestKills,
    List<string> BestTags,
    HighlightItem? BestHighlight);
