using System.Text.Json.Serialization;

namespace ClipSharp.Core.Config;

public sealed record HighlightNudge(
    [property: JsonPropertyName("pre_delta_s")] double PreDeltaS = 0.0,
    [property: JsonPropertyName("post_delta_s")] double PostDeltaS = 0.0)
{
    public const double MinDeltaS = -10.0;
    public const double MaxDeltaS = 15.0;

    public static double ClampDelta(double value) =>
        double.IsFinite(value) ? Math.Clamp(value, MinDeltaS, MaxDeltaS) : 0.0;

    public HighlightNudge Clamped() => new(ClampDelta(PreDeltaS), ClampDelta(PostDeltaS));
}

public sealed class AppSettings
{
    [JsonPropertyName("graphics_preset")] public string GraphicsPreset { get; set; } = "max-fast";
    [JsonPropertyName("fps")] public int Fps { get; set; } = 120;
    [JsonPropertyName("render_res")] public string RenderRes { get; set; } = "auto";
    [JsonPropertyName("stretch")] public string Stretch { get; set; } = "1920x1080";
    [JsonPropertyName("quality")] public int Quality { get; set; } = 16;
    [JsonPropertyName("discord_mb")] public int DiscordMb { get; set; } = 0;
    [JsonPropertyName("gpu_encode")] public bool GpuEncode { get; set; } = true;
    [JsonPropertyName("background_cs2")] public bool BackgroundCs2 { get; set; } = true;

    [JsonPropertyName("blur")] public bool Blur { get; set; } = true;
    [JsonPropertyName("blur_amount")] public double BlurAmount { get; set; } = 0.49;
    [JsonPropertyName("blur_output_fps")] public int BlurOutputFps { get; set; } = 60;
    [JsonPropertyName("blur_interp_fps")] public int BlurInterpFps { get; set; } = 600;
    [JsonPropertyName("blur_block_size")] public int BlurBlockSize { get; set; } = 16;
    [JsonPropertyName("blur_weighting")] public string BlurWeighting { get; set; } = "equal";
    [JsonPropertyName("blur_interpolate")] public bool BlurInterpolate { get; set; } = true;

    [JsonPropertyName("lead_sec")] public double LeadSec { get; set; } = 6.5;
    [JsonPropertyName("tail_sec")] public double TailSec { get; set; } = 5.0;

    [JsonPropertyName("radar")] public string Radar { get; set; } = "live";
    [JsonPropertyName("hud")] public string Hud { get; set; } = "alive-count";
    [JsonPropertyName("overhead_mode")] public int OverheadMode { get; set; } = 2;
    [JsonPropertyName("flash_opacity")] public double FlashOpacity { get; set; } = 1.0;
    [JsonPropertyName("trueview")] public bool TrueView { get; set; } = true;
    [JsonPropertyName("show_trueview_badge")] public bool ShowTrueViewBadge { get; set; } = false;
    [JsonPropertyName("xray")] public bool Xray { get; set; } = false;
    [JsonPropertyName("win_panel")] public bool WinPanel { get; set; } = true;
    [JsonPropertyName("real_names")] public bool RealNames { get; set; } = true;
    [JsonPropertyName("real_avatars")] public bool RealAvatars { get; set; } = true;
    [JsonPropertyName("match_crosshair")] public bool MatchCrosshair { get; set; } = true;
    [JsonPropertyName("show_loadout")] public bool ShowLoadout { get; set; } = true;
    [JsonPropertyName("hide_spec_panel")] public bool HideSpecPanel { get; set; } = false;
    [JsonPropertyName("show_chat")] public bool ShowChat { get; set; } = true;
    [JsonPropertyName("show_build_info")] public bool ShowBuildInfo { get; set; } = false;
    [JsonPropertyName("team_hud_color")] public bool TeamHudColor { get; set; } = false;
    [JsonPropertyName("reshade_look")] public string ReShadeLook { get; set; } = "";
    [JsonPropertyName("player_voices")] public bool PlayerVoices { get; set; } = true;
    [JsonPropertyName("mute_music")] public bool MuteMusic { get; set; } = false;

    [JsonPropertyName("scan_limit")] public int ScanLimit { get; set; } = 20;
    [JsonPropertyName("min_kills")] public int MinKills { get; set; } = 3;
    [JsonPropertyName("include_warmup")] public bool IncludeWarmup { get; set; } = false;

    [JsonPropertyName("output_dir")] public string OutputDir { get; set; } = DefaultOutputDir();
    [JsonPropertyName("csgo_dir_override")] public string CsgoDirOverride { get; set; } = "";

    // Auto-Fetch & Leanest Value Gate settings
    [JsonPropertyName("proxy_url")] public string ProxyUrl { get; set; } = "";
    [JsonPropertyName("keep_min_kills")] public int KeepMinKills { get; set; } = 3;
    [JsonPropertyName("keep_clutch_1vx")] public int KeepClutch1vX { get; set; } = 2;
    [JsonPropertyName("keep_min_score")] public int KeepMinScore { get; set; } = 60;
    [JsonPropertyName("delete_demo_after_render")] public bool DeleteDemoAfterRender { get; set; } = false;
    [JsonPropertyName("vault_instead_of_delete")] public bool VaultInsteadOfDelete { get; set; } = false;

    // Always-Ready Archive settings
    [JsonPropertyName("archive_root")] public string ArchiveRoot { get; set; } = "";
    [JsonPropertyName("extra_archived_builds")] public List<string> ExtraArchivedBuilds { get; set; } = [];
    [JsonPropertyName("blueprint_remote_base_url")] public string BlueprintRemoteBaseUrl { get; set; } = "";

    // Smart automation & QoL defaults (no extra clutter required)
    [JsonPropertyName("loudnorm")] public bool Loudnorm { get; set; } = true;
    [JsonPropertyName("smart_trim")] public bool SmartTrim { get; set; } = true;
    [JsonPropertyName("auto_cut_dead_time")] public bool AutoCutDeadTime { get; set; } = true;
    [JsonPropertyName("auto_snapshot_live")] public bool AutoSnapshotLive { get; set; } = true;
    [JsonPropertyName("highlight_nudges")] public Dictionary<string, HighlightNudge> HighlightNudges { get; set; } = new(StringComparer.OrdinalIgnoreCase);

    public HighlightNudge? GetHighlightNudge(string? highlightId)
    {
        if (string.IsNullOrWhiteSpace(highlightId) || HighlightNudges == null || HighlightNudges.Count == 0)
            return null;
        var key = highlightId.Trim();
        if (HighlightNudges.TryGetValue(key, out var exact))
            return exact;
        foreach (var kv in HighlightNudges)
        {
            if (string.Equals(kv.Key, key, StringComparison.OrdinalIgnoreCase))
                return kv.Value;
        }
        return null;
    }

    // Fast re-takes: keep the render CS2 process open after a batch so rendering the same
    // replay again rolls the demo back and re-records with the new settings instead of
    // closing and relaunching the game. Incompatible requests (different build/resolution)
    // recycle the session automatically.
    [JsonPropertyName("keep_cs2_open")] public bool KeepCs2Open { get; set; } = true;
    [JsonPropertyName("session_idle_minutes")] public int SessionIdleMinutes { get; set; } = 30;

    // Background sync & boot daemon (no WebView2 while hidden)
    [JsonPropertyName("auto_sync_enabled")] public bool AutoSyncEnabled { get; set; } = true;
    [JsonPropertyName("auto_sync_interval_minutes")] public int AutoSyncIntervalMinutes { get; set; } = 15;
    [JsonPropertyName("launch_on_boot")] public bool LaunchOnBoot { get; set; } = false;

    // Local integrations
    [JsonPropertyName("gsi_enabled")] public bool GsiEnabled { get; set; } = false;
    [JsonPropertyName("gsi_port")] public int GsiPort { get; set; } = 30077;
    [JsonPropertyName("discord_webhook_max_mb")] public int DiscordWebhookMaxMb { get; set; } = 20;
    [JsonPropertyName("show_keys")] public bool ShowKeys { get; set; }
    [JsonPropertyName("discord_webhook_auto_post")] public bool DiscordWebhookAutoPost { get; set; } = false;

    /// <summary>Set on a first run without FFmpeg: the graphics card can only be tested once Setup has installed it.</summary>
    [JsonPropertyName("hardware_tuning_pending")] public bool HardwareTuningPending { get; set; }

    // Persistent window geometry
    [JsonPropertyName("window_left")] public int? WindowLeft { get; set; }
    [JsonPropertyName("window_top")] public int? WindowTop { get; set; }
    [JsonPropertyName("window_width")] public int WindowWidth { get; set; } = 1280;
    [JsonPropertyName("window_height")] public int WindowHeight { get; set; } = 820;

    public static string DefaultOutputDir()
    {
        var vids = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (string.IsNullOrWhiteSpace(vids))
            vids = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Videos");
        return Path.Combine(vids, "CS2 Clips");
    }

    public AppSettings Clone()
    {
        var json = System.Text.Json.JsonSerializer.Serialize(this, CoreJsonContext.Default.AppSettings);
        return System.Text.Json.JsonSerializer.Deserialize(json, CoreJsonContext.Default.AppSettings) ?? new AppSettings();
    }
}
