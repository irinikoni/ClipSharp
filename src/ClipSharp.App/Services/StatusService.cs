using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClipSharp.Core.Config;
using ClipSharp.Core.Win32;

namespace ClipSharp.App;

/// <summary>Builds the general status payload from shared services and Windows/Steam state.</summary>
internal sealed class StatusService
{
    private readonly AppServiceRegistry _registry;
    private readonly EncoderProvider _encoders;
    private readonly GsiService? _gsi;

    internal StatusService(AppServiceRegistry registry, EncoderProvider encoders, GsiService? gsi = null)
    {
        _registry = registry;
        _encoders = encoders;
        _gsi = gsi;
    }

    internal JsonObject Build()
    {
        var steamPath = SteamEnvironment.FindSteamPath();
        var csgoDir = SteamEnvironment.FindCsgoDir(steamPath, _registry.Settings.Current.CsgoDirOverride);
        var accounts = SteamEnvironment.DetectSteamAccounts(steamPath);
        var cfgDir = SteamEnvironment.FindActiveCs2CfgDir(steamPath);
        var vid = SteamEnvironment.ReadCs2VideoInfo(cfgDir);
        var deps = _registry.Dependencies.GetStatus();
        var enc = _encoders.Get(deps.Ffmpeg.Path, _registry.Settings.Current.GpuEncode);
        var patch = SteamEnvironment.ReadPatchVersion(csgoDir);
        var appState = SteamEnvironment.ReadSteamAppState(csgoDir, steamPath);
        var betaBranches = SteamEnvironment.DetectCs2BetaBranches(steamPath);

        var warnings = new JsonArray();
        foreach (var w in _registry.StartupWarnings) IpcJson.AddStr(warnings, w);
        if (vid.IsReadOnly) IpcJson.AddStr(warnings, "cs2_video.txt is read-only. ClipSharp unlocks it for renders and locks it again after.");
        if (vid.AspectMismatch) IpcJson.AddStr(warnings, $"The aspect ratio in cs2_video.txt doesn't match {vid.Width}x{vid.Height}. ClipSharp sets the matching one while rendering.");
        if (!appState.IsKnown) IpcJson.AddStr(warnings, "Can't read Steam's status for CS2, so saving versions waits until it can.");
        if (!string.IsNullOrEmpty(appState.BetaKey)) IpcJson.AddStr(warnings, $"CS2 is on the '{appState.BetaKey}' beta. Set Betas back to 'None' in Steam before you play matchmaking.");

        var accArr = new JsonArray();
        foreach (var a in accounts)
        {
            IpcJson.AddObj(accArr, new JsonObject
            {
                ["steamid64"] = a.SteamId64.ToString(CultureInfo.InvariantCulture),
                ["accountid"] = a.AccountId,
                ["persona"] = a.PersonaName,
                ["most_recent"] = a.MostRecent,
            });
        }

        var brArr = new JsonArray();
        foreach (var b in betaBranches)
            IpcJson.AddObj(brArr, new JsonObject { ["name"] = b.Name, ["protocol"] = b.Protocol, ["date"] = b.Date });

        var gpuArr = new JsonArray();
        foreach (var g in SteamEnvironment.DetectGpuNames()) IpcJson.AddStr(gpuArr, g);

        var extraArr = new JsonArray();
        foreach (var e in _registry.Settings.Current.ExtraArchivedBuilds) IpcJson.AddStr(extraArr, e);

        var sec = _registry.Secrets.Load();
        return new JsonObject
        {
            ["steam_path"] = steamPath,
            ["steam_running"] = SteamEnvironment.IsSteamRunning(),
            ["csgo_dir"] = csgoDir,
            ["patch_version"] = patch,
            ["live_protocol"] = SteamEnvironment.PatchVersionToProtocol(patch),
            ["steam_app_state"] = new JsonObject
            {
                ["beta_key"] = appState.BetaKey,
                ["state_known"] = appState.IsKnown,
                ["state_flags"] = appState.StateFlags,
                ["updating"] = appState.Updating,
                ["bytes_downloaded"] = appState.BytesDownloaded,
                ["bytes_to_download"] = appState.BytesToDownload,
                ["progress_pct"] = appState.ProgressPct,
                ["patch_version"] = appState.PatchVersion,
                ["protocol"] = appState.Protocol,
            },
            ["beta_branches"] = brArr,
            ["extra_archived_builds"] = extraArr,
            ["replay_count"] = Directory.Exists(_registry.CurrentBundle.Pool.DemosDir) ? Directory.EnumerateFiles(_registry.CurrentBundle.Pool.DemosDir, "*.dem", SearchOption.AllDirectories).Count() : 0,
            ["accounts"] = accArr,
            ["video_info"] = new JsonObject { ["width"] = vid.Width, ["height"] = vid.Height, ["aspect"] = vid.AspectLabel, ["read_only"] = vid.IsReadOnly },
            ["deps"] = new JsonObject
            {
                ["blur"] = new JsonObject { ["installed"] = deps.Blur.Installed, ["path"] = deps.Blur.Path, ["install_dir"] = deps.Blur.InstallDir },
                ["ffmpeg"] = new JsonObject { ["installed"] = deps.Ffmpeg.Installed, ["path"] = deps.Ffmpeg.Path, ["install_dir"] = deps.Ffmpeg.InstallDir },
                ["reshade"] = new JsonObject { ["installed"] = deps.ReShade.Installed, ["path"] = deps.ReShade.Path, ["install_dir"] = deps.ReShade.InstallDir },
                ["hlae"] = new JsonObject { ["installed"] = deps.Hlae.Installed, ["path"] = deps.Hlae.Path, ["install_dir"] = deps.Hlae.InstallDir },
                ["ready_basic"] = deps.ReadyBasic,
                ["ready_full"] = deps.ReadyFull,
            },
            ["gpu_encoder"] = new JsonObject { ["encoder"] = enc.Encoder, ["label"] = enc.Label, ["hardware"] = enc.IsHardware },
            ["hardware_profile"] = new JsonObject
            {
                ["cpu_threads"] = _registry.Hardware.CpuThreads,
                ["total_ram_gb"] = _registry.Hardware.TotalRamGb,
                ["available_ram_gb"] = _registry.Hardware.AvailableRamGb,
                ["scan_parallelism"] = _registry.Hardware.ScanParallelism,
                ["thumb_parallelism"] = _registry.Hardware.ThumbParallelism,
                ["summary"] = _registry.Hardware.Summary,
            },
            ["gpu_names"] = gpuArr,
            ["steam_auth"] = new JsonObject
            {
                ["logged_in"] = _registry.Steam.IsLoggedOn || !string.IsNullOrEmpty(sec.SteamRefreshToken),
                ["username"] = sec.SteamUsername,
                ["has_match_auth_code"] = !string.IsNullOrEmpty(sec.MatchAuthCode),
                ["has_web_api_key"] = !string.IsNullOrEmpty(sec.SteamWebApiKey),
            },
            ["integrations"] = new JsonObject
            {
                ["has_discord_webhook"] = !string.IsNullOrEmpty(sec.DiscordWebhookUrl),
                ["gsi"] = BuildGsiNode(_gsi?.GetStatus()),
            },
            ["archive_root"] = _registry.CurrentBundle.Pool.ArchiveRoot,
            ["warnings"] = warnings,
            ["settings"] = JsonSerializer.SerializeToNode(_registry.Settings.Current, CoreJsonContext.Default.AppSettings),
        };
    }

    internal static JsonObject BuildGsiNode(ClipSharp.Core.Steam.GsiStatusSnapshot? s) => new()
    {
        ["running"] = s?.Running ?? false,
        ["port"] = s?.Port ?? 0,
        ["config_installed"] = s?.ConfigInstalled ?? false,
        ["current_map"] = s?.CurrentMap,
        ["current_phase"] = s?.CurrentPhase,
        ["round_phase"] = s?.RoundPhase,
        ["last_heartbeat_utc"] = s?.LastHeartbeatUtc?.ToString("O"),
        ["match_ended_count"] = s?.MatchEndedCount ?? 0,
        ["error"] = s?.Error,
    };
}
