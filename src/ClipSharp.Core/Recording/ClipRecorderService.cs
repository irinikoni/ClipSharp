using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using ClipSharp.Core.Archive;
using ClipSharp.Core.Config;
using ClipSharp.Core.Data;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Deps;
using ClipSharp.Core.Win32;

namespace ClipSharp.Core.Recording;

public sealed class RenderRequestItem
{
    [JsonPropertyName("highlight")] public HighlightItem Highlight { get; set; } = new();
    [JsonPropertyName("variants")] public List<string> Variants { get; set; } = ["live"];
    [JsonPropertyName("disable_auto_cut")] public bool DisableAutoCut { get; set; }
    [JsonPropertyName("skip_match_finalization")] public bool SkipMatchFinalization { get; set; }
}

public sealed record CaptureEncodeResult(
    string OutputPath,
    string? RawCapturePath,
    double TrimS,
    double? TimelineStartTick = null);

internal sealed class Cs2CleanupException : InvalidOperationException
{
    public Cs2CleanupException(string message) : base(message) { }
}

public sealed partial class ClipRecorderService
{
    internal const string Cs2CleanupFailedKey = "ClipSharp.Cs2CleanupFailed";

    private readonly DependencyService _deps;
    private readonly MatchLedgerStore _ledger;
    private readonly ProtocolRouter? _router;
    private readonly string? _archiveDemosDir;
    private readonly RenderSessionManager? _sessions;
    private readonly DemoVaultService? _vault;

    public ClipRecorderService(DependencyService deps, MatchLedgerStore ledger, ProtocolRouter? router = null, string? archiveDemosDir = null, RenderSessionManager? sessions = null, DemoVaultService? vault = null)
    {
        _deps = deps;
        _ledger = ledger;
        _router = router;
        _archiveDemosDir = string.IsNullOrWhiteSpace(archiveDemosDir) ? null : PathSafety.FullPath(archiveDemosDir);
        _sessions = sessions;
        _vault = vault;
    }

    /// <summary>An open persistent render session exists (CS2 kept alive between renders).</summary>
    public bool HasOpenSession => _sessions?.HasActiveSession == true;

    public int? OpenSessionProcessId => _sessions?.ProcessId;

    public string? OpenSessionDemo => _sessions?.SessionDemoDescription;

    public Task CloseOpenSessionAsync(string reason, Action<string>? log) =>
        _sessions?.CloseAsync(reason, log) ?? Task.CompletedTask;

    /// <summary>True when a CS2 process is running that is NOT our own persistent session.</summary>
    public bool IsForeignCs2Running()
    {
        foreach (var pid in SteamEnvironment.GetCs2ProcessIds())
            if (_sessions?.OwnsProcess(pid) != true)
                return true;
        return false;
    }

    /// <summary>Writes the keys layer next to a clip. It is extra: it never fails a render.</summary>
    private static async Task SaveInputTrackAsync(
        HighlightItem h, List<ClipSpan> spans, double rate, double slowdown, string clipPath,
        Action<string>? log, CancellationToken ct)
    {
        try
        {
            if (spans.Count == 0)
            {
                log?.Invoke("No keys layer for this clip: its timing in the demo is not certain.");
                return;
            }
            var samples = await InputTrackReader.ReadAsync(
                h.DemoPath, h.PlayerSteamId64,
                (int)spans.Min(x => x.FirstTick) - (int)rate,
                (int)spans.Max(x => x.FirstTick + x.Seconds * rate) + 1, ct);
            if (samples.Count == 0)
            {
                log?.Invoke("No keys layer for this clip: the demo has no input data for this player.");
                return;
            }
            InputTrackBuilder.Build(samples, spans, rate, slowdown).Save(clipPath);
            log?.Invoke("Saved the keys layer.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log?.Invoke($"No keys layer for this clip: {ex.Message}");
        }
    }

    public static List<string> BuildConvarList(AppSettings s)
    {
        var cmds = new List<string>
        {
            "snd_mute_losefocus 0",
            "engine_no_focus_sleep 0",
            "fps_max 0",
        };

        if (s.Radar == "off")
            cmds.Add("cl_drawhud_force_radar -1");
        else if (s.Radar == "live")
            cmds.AddRange(["cl_drawhud_force_radar 0", "cl_radar_square_when_spectating 0", "cl_radar_show_all_players_when_spectating 0"]);
        else
            cmds.AddRange(["cl_drawhud_force_radar 0", "cl_radar_square_when_spectating 1", "cl_radar_show_all_players_when_spectating 1"]);

        cmds.Add(FormattableString.Invariant($"cl_demo_predict {(s.TrueView ? 1 : 0)}"));
        cmds.Add(FormattableString.Invariant($"cl_trueview_show_status {(s.ShowTrueViewBadge ? 2 : 0)}"));

        switch (s.Hud)
        {
            case "none":
                cmds.AddRange(["cl_drawhud 0", "cl_draw_only_deathnotices 0"]);
                break;
            case "killfeed-only":
                cmds.AddRange(["cl_drawhud 1", "cl_draw_only_deathnotices 1"]);
                break;
            case "alive-count":
                cmds.AddRange(["cl_drawhud 1", "cl_draw_only_deathnotices 0", "cl_teamcounter_playercount_instead_of_avatars 1", "cl_spec_stats 0", "cl_spec_show_bindings 0"]);
                break;
            default:
                cmds.AddRange(["cl_drawhud 1", "cl_draw_only_deathnotices 0", "cl_teamcounter_playercount_instead_of_avatars 0", "cl_spec_stats 0", "cl_spec_show_bindings 0"]);
                break;
        }

        cmds.AddRange([
            FormattableString.Invariant($"spec_show_xray {(s.Xray ? 1 : 0)}"),
            FormattableString.Invariant($"r_spectator_flashbang_opacity {s.FlashOpacity:0.##}"),
            FormattableString.Invariant($"sv_nowinpanel {(s.WinPanel ? 0 : 1)}"),
            FormattableString.Invariant($"tv_nochat {(s.ShowChat ? 0 : 1)}"),
            FormattableString.Invariant($"r_show_build_info {(s.ShowBuildInfo ? 1 : 0)}"),
            "demo_ui_mode 0",
            FormattableString.Invariant($"tv_listen_voice_indices {(s.PlayerVoices ? -1 : 0)}"),
            FormattableString.Invariant($"tv_listen_voice_indices_h {(s.PlayerVoices ? -1 : 0)}"),
            "cl_hud_telemetry_frametime_show 0",
            "cl_hud_telemetry_ping_show 0",
            "cl_hud_telemetry_net_misdelivery_show 0",
            "cl_hud_telemetry_net_quality_graph_show 0",
            "cl_hud_telemetry_serverrecvmargin_graph_show 0",
            FormattableString.Invariant($"cl_teamid_overhead_mode {s.OverheadMode}"),
            FormattableString.Invariant($"cl_show_observer_crosshair {(s.MatchCrosshair ? 2 : 0)}"),
            FormattableString.Invariant($"cl_showloadout {(s.ShowLoadout ? 1 : 0)}"),
            FormattableString.Invariant($"cl_force_spec_hud_color_to_team {(s.TeamHudColor ? 1 : 0)}"),
        ]);

        if (s.RealNames)
            cmds.AddRange(["cl_sanitize_player_names 0", "cl_sanitize_muted_players 0"]);
        if (s.RealAvatars)
            cmds.Add("cl_hide_avatar_images 0");
        if (s.MuteMusic)
            cmds.AddRange(["snd_mvp_volume 0", "snd_roundend_volume 0"]);
        if (s.HideSpecPanel)
            cmds.AddRange(Cs2Launcher.HideSpectatorPanelCommands);
        cmds.AddRange(Cs2Launcher.UiClockCommands(s.Fps));

        return cmds;
    }

    public static string BuildSmartFileName(HighlightItem h, string variantId) =>
        BuildSmartFileName(h, variantId, null);

    private static string BuildSmartFileName(HighlightItem h, string variantId, int? copyIndex)
    {
        static string Sanitize(string s) =>
            Regex.Replace(s.Trim(), @"[^A-Za-z0-9_\-]+", "_").Trim('_');

        var map = Sanitize(h.MapDisplay.Length > 0 ? h.MapDisplay : h.Map).ToLowerInvariant();
        if (map.Length == 0) map = "clip";
        var player = Sanitize(h.PlayerName);
        if (player.Length == 0) player = "player";
        if (player.Length > 18) player = player[..18].TrimEnd('_');
        var weapon = h.Weapons.Count > 0 ? Sanitize(h.Weapons[0]) : "clip";
        if (weapon.Length == 0) weapon = "clip";
        var label = Sanitize(h.Label);
        if (label.Length == 0) label = "highlight";
        var clutch = h.ClutchWon && h.Clutch1vX >= 2
            ? FormattableString.Invariant($"_1v{h.Clutch1vX}")
            : "";
        var cut = h.HasDeadTimeCut ? "_tight" : "";
        var safeVariant = Sanitize(variantId);
        if (safeVariant.Length == 0) safeVariant = "variant";
        var varTag = variantId.Equals("live", StringComparison.OrdinalIgnoreCase) ? "" : $"_{safeVariant}";
        var copyTag = copyIndex.HasValue
            ? $"_copy{copyIndex.Value.ToString(CultureInfo.InvariantCulture)}"
            : "";

        // Keep names compact while distinguishing equal highlights from different demos
        // with a deterministic 4-char base36 tag (1.68M combos; copy<N> handles rare collisions).
        var identity = !string.IsNullOrWhiteSpace(h.MatchId) ? h.MatchId.Trim() :
            !string.IsNullOrWhiteSpace(h.DemoPath) ? h.DemoPath.Trim() :
            !string.IsNullOrWhiteSpace(h.Id) ? h.Id.Trim() : "";
        var matchTag = "";
        if (identity.Length > 0)
        {
            const string alphabet = "0123456789abcdefghijklmnopqrstuvwxyz";
            var digest = SHA256.HashData(Encoding.UTF8.GetBytes(identity));
            uint val = BinaryPrimitives.ReadUInt32BigEndian(digest);
            Span<char> tag = stackalloc char[4];
            for (int i = 3; i >= 0; i--)
            {
                tag[i] = alphabet[(int)(val % 36)];
                val /= 36;
            }
            matchTag = $"_{new string(tag)}";
        }

        var round = h.Round.ToString(CultureInfo.InvariantCulture);
        return $"{map}{matchTag}_R{round}_{label}{clutch}_{weapon}_{player}{cut}{copyTag}{varTag}.mp4";
    }

    /// <summary>
    /// Variant ids of <paramref name="h"/> that already have an exported clip, matched by the
    /// deterministic smart file name (including <c>_copyN</c> re-renders) against
    /// <paramref name="exportedNames"/> (file names in the output folder, case-insensitive).
    /// </summary>
    public static List<string> FindExportedVariants(HighlightItem h, IReadOnlySet<string> exportedNames, IEnumerable<string> variantIds)
    {
        var found = new List<string>();
        if (exportedNames.Count == 0) return found;
        foreach (var v in variantIds)
        {
            if (exportedNames.Contains(BuildSmartFileName(h, v, null)))
            {
                found.Add(v);
                continue;
            }
            // "_copy0" marks where BuildSmartFileName puts the copy index; it is pure [A-Za-z0-9_].
            var pattern = "^" + Regex.Escape(BuildSmartFileName(h, v, 0)).Replace("_copy0", @"_copy\d+") + "$";
            if (exportedNames.Any(n => n.Contains("_copy", StringComparison.OrdinalIgnoreCase) &&
                                       Regex.IsMatch(n, pattern, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)))
                found.Add(v);
        }
        return found;
    }

    private static string BuildAvailableOutputPath(string outputDir, HighlightItem h, string variantId)
    {
        var root = PathSafety.FullPath(outputDir);
        string Candidate(int? copyIndex)
        {
            var path = PathSafety.FullPath(Path.Combine(root, BuildSmartFileName(h, variantId, copyIndex)));
            PathSafety.EnsureWithin(root, path, "a rendered clip");
            return path;
        }

        var candidate = Candidate(null);
        if (!File.Exists(candidate)) return candidate;

        // Put the disambiguator before the variant tag so existing variant/sibling naming stays intact.
        for (var copyIndex = 2; ; copyIndex++)
        {
            candidate = Candidate(copyIndex);
            if (!File.Exists(candidate)) return candidate;
        }
    }

    private static string PublishUniqueOutput(
        string sourcePath,
        HighlightItem h,
        string variantId,
        string outputDir,
        string initialOutputPath)
    {
        var candidate = initialOutputPath;
        int copyIndex = 1;
        while (true)
        {
            try
            {
                PublishOutput(sourcePath, candidate);
                return candidate;
            }
            catch (IOException) when (File.Exists(candidate))
            {
                copyIndex++;
                candidate = Path.Combine(outputDir, BuildSmartFileName(h, variantId, copyIndex));
            }
        }
    }

    internal static void PublishOutput(string sourcePath, string outputPath)
    {
        var created = false;
        try
        {
            using var source = new FileStream(sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using (var destination = new FileStream(outputPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                created = true;
                source.CopyTo(destination);
            }
        }
        catch
        {
            // CreateNew prevents overwriting an existing clip; clean up only our own partial file.
            if (created)
            {
                try { File.Delete(outputPath); } catch { }
            }
            throw;
        }
    }

    public async Task<CaptureEncodeResult> CaptureAndEncodeAsync(
        HighlightItem h,
        string variantId,
        AppSettings baseSettings,
        string? cachedRawPath,
        double cachedTrimS,
        string? keepRawIntoPath,
        EncoderInfo? preProbedEncoder,
        Action<string>? log,
        CancellationToken ct,
        bool closeCs2AfterCapture = false,
        double? cachedTimelineStartTick = null)
    {
        var steamPath = SteamEnvironment.FindSteamPath() ?? throw new InvalidOperationException("Steam installation not found.");
        var overrideDir = string.IsNullOrWhiteSpace(baseSettings.CsgoDirOverride) ? null : baseSettings.CsgoDirOverride;
        var branches = SteamEnvironment.DetectCs2BetaBranches(steamPath);
        var csgoDir = _router != null
            ? _router.ResolveCsgoDir(h.NetworkProtocol, steamPath, branches, baseSettings.ExtraArchivedBuilds, overrideDir)
            : SteamEnvironment.FindCsgoDir(steamPath, overrideDir);

        if (string.IsNullOrEmpty(csgoDir))
        {
            throw new InvalidOperationException(h.NetworkProtocol.HasValue
                ? $"No saved CS2 version can play this demo (protocol {h.NetworkProtocol.Value}). Save or download a matching one under CS2 versions."
                : "CS2 game/csgo folder could not be resolved.");
        }

        var cs2Exe = Path.GetFullPath(Path.Combine(csgoDir, @"..\bin\win64\cs2.exe"));
        if (!File.Exists(cs2Exe))
            throw new FileNotFoundException($"cs2.exe not found at {cs2Exe}");

        var cfgDir = SteamEnvironment.FindActiveCs2CfgDir(steamPath)
                     ?? throw new InvalidOperationException("Could not detect active CS2 local cfg directory.");

        var ffmpeg = _deps.FindFfmpeg() ?? throw new InvalidOperationException("FFmpeg isn't installed. Add it from Setup.");
        var blurCli = _deps.FindBlurCli();
        var s = VariantDefinitions.ApplyVariantOverrides(baseSettings, variantId);
        var encoder = preProbedEncoder ?? HardwareEncoderProbe.Detect(ffmpeg, s.GpuEncode);
        bool useBlur = s.Blur && blurCli != null && variantId != "slowmo";

        var outputRoot = PathSafety.FullPath(s.OutputDir);
        Directory.CreateDirectory(outputRoot);
        var outPath = BuildAvailableOutputPath(outputRoot, h, variantId);

        string rawToUse;
        string? savedRawPath = cachedRawPath;
        double trimS;
        double rawTrimS;
        var workDir = Path.Combine(Path.GetTempPath(), $"cs2clip_{Guid.NewGuid():N}");
        Directory.CreateDirectory(workDir);
        var segmentsAlreadyCut = false;
        // Which demo tick each part of the clip starts on; empty when the timeline is not reliable.
        var spans = new List<ClipSpan>();
        var rate = h.TickRate > 0 ? h.TickRate : 64.0;
        double? origin = null;

        try
        {
            if (cachedRawPath != null && File.Exists(cachedRawPath))
            {
                log?.Invoke($"Reusing the recording for '{variantId}' (no CS2 launch needed)...");
                rawToUse = cachedRawPath;
                trimS = cachedTrimS;
                origin = cachedTimelineStartTick;
            }
            else
            {
                var sessionForCapture = s.KeepCs2Open ? _sessions : null;
                if (ShouldRecordSegmentsOnly(h, s, variantId, keepRawIntoPath))
                {
                    // TIGHT clip: record only the action clusters the auto-cut keeps (action-aware lead-in,
                    // kills, action-aware tail; exactly h.Segments), one take
                    // per cluster (same CS2 session), instead of the whole span with its dead time.
                    log?.Invoke($"Recording only the {h.Segments.Count} parts of the clip with action and skipping the quiet time...");
                    var captures = new List<(string Path, double TrimS)>();
                    for (int i = 0; i < h.Segments.Count; i++)
                    {
                        var seg = h.Segments[i];
                        log?.Invoke(FormattableString.Invariant(
                            $"Cluster {i + 1}/{h.Segments.Count}: ticks {seg.StartTick}-{seg.EndTick} ({(seg.EndTick - seg.StartTick) / (h.TickRate > 0 ? h.TickRate : 64.0):0.0}s)"));
                        var segDir = Path.Combine(workDir, string.Create(CultureInfo.InvariantCulture, $"seg{i}"));
                        Directory.CreateDirectory(segDir);
                        var (segRaw, segTrim, segOrigin) = await CaptureRawFromCs2Async(
                            SegmentHighlight(h, seg), s, csgoDir, cs2Exe, cfgDir, ffmpeg, segDir, log, ct, sessionForCapture);
                        if (segOrigin == null)
                        {
                            // No reliable timeline (legacy seek): the generic 4 s preroll guess can cut
                            // real footage. Capture stops at the cluster's end tick, so align to the end.
                            var (segRawDur, _) = await DiscordCompressor.ProbeDurationAndFpsAsync(ffmpeg, segRaw, ct);
                            if (EndAlignedTrim(segRawDur, seg, h.TickRate) is { } aligned)
                            {
                                log?.Invoke(FormattableString.Invariant($"Cluster {i + 1}: preroll trim {aligned:0.00}s (end-aligned, raw {segRawDur:0.00}s)"));
                                segTrim = aligned;
                            }
                        }
                        captures.Add((segRaw, segTrim));
                        var (partRaw, _) = await DiscordCompressor.ProbeDurationAndFpsAsync(ffmpeg, segRaw, ct);
                        if (partRaw - segTrim is { } partSeconds && partSeconds > 0)
                            spans.Add(new(segOrigin ?? seg.EndTick - partSeconds * rate, partSeconds));
                    }
                    rawToUse = Path.Combine(workDir, "clip_tight.mp4");
                    log?.Invoke($"Joining {captures.Count} recorded parts ({encoder.Label})...");
                    await JoinCapturesAsync(ffmpeg, captures, rawToUse, encoder, log, ct);
                    trimS = 0.0;
                    segmentsAlreadyCut = true;
                }
                else
                {
                    (rawToUse, trimS, origin) = await CaptureRawFromCs2Async(h, s, csgoDir, cs2Exe, cfgDir, ffmpeg, workDir, log, ct, sessionForCapture);
                }
                // The raw clip now lives in workDir, so CS2 is no longer needed for this job. When no
                // queued recording can reuse it, close it before the trim/blur/encode work starts.
                if (closeCs2AfterCapture && HasOpenSession)
                    await CloseOpenSessionAsync("recording finished and no queued recording can reuse this CS2", log).ConfigureAwait(false);
                if (!string.IsNullOrEmpty(keepRawIntoPath))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(keepRawIntoPath)!);
                    File.Move(rawToUse, keepRawIntoPath, overwrite: true);
                    rawToUse = keepRawIntoPath;
                    savedRawPath = keepRawIntoPath;
                }
            }

            // Keep metadata for the uncut raw file even if this variant is subsequently stitched.
            rawTrimS = trimS;
            var rawOrigin = origin;

            // #1 Dead-time jump-cut stitching if highlight contains >18s silent gap clusters
            if (!segmentsAlreadyCut && s.AutoCutDeadTime && h.Segments.Count > 1 && variantId != "slowmo")
            {
                var cutFile = Path.Combine(workDir, "clip_tight.mp4");
                log?.Invoke($"Cutting the quiet time between {h.Segments.Count} groups of kills...");
                await StitchSegmentsAsync(ffmpeg, rawToUse, trimS, h.StartTick, h.TickRate, h.Segments, cutFile, log, ct);
                if (origin is { } first)
                {
                    foreach (var seg in h.Segments)
                    {
                        // Same cut points as StitchSegmentsAsync.
                        var from = Math.Max(0.0, trimS + (seg.StartTick - h.StartTick) / rate);
                        var to = Math.Max(from + 0.5, trimS + (seg.EndTick - h.StartTick) / rate);
                        spans.Add(new(first + (from - trimS) * rate, to - from));
                    }
                    origin = null;
                }
                else spans.Clear();
                segmentsAlreadyCut = true;
                rawToUse = cutFile;
                trimS = 0.0;
            }

            var vfParts = new List<string>();
            if (!string.IsNullOrWhiteSpace(s.Stretch) && !s.Stretch.Equals("none", StringComparison.OrdinalIgnoreCase))
            {
                var sp = s.Stretch.ToLowerInvariant().Split('x');
                if (sp.Length == 2)
                    vfParts.Add($"scale={sp[0]}:{sp[1]}:flags=lanczos,setsar=1");
            }
            if (VariantDefinitions.BuildExtraFfmpegVideoFilter(variantId) is { } extraVf)
                vfParts.Add(extraVf);

            var afParts = new List<string>();
            if (VariantDefinitions.BuildExtraFfmpegAudioFilter(variantId) is { } extraAf)
                afParts.Add(extraAf);
            // #2 Single-pass EBU R128 loudness normalization
            if (s.Loudnorm && variantId != "slowmo")
                afParts.Add("loudnorm=I=-14:TP=-1.5:LRA=11");

            var ffArgs = BuildFfmpegBaseArgs(rawToUse, trimS, vfParts, afParts);
            var encodedPath = Path.Combine(workDir, "clip_encoded.mp4");

            if (useBlur && blurCli != null)
            {
                var blurDir = Path.Combine(workDir, "blur_work");
                Directory.CreateDirectory(blurDir);
                var interMp4 = Path.Combine(blurDir, "clip_highfps.mp4");
                var blurOut = Path.Combine(blurDir, "clip_blurred.mp4");
                var blurCfg = Path.Combine(blurDir, ".blur-config.cfg");
                BlurConfigWriter.Write(blurCfg, s, encoder.IsHardware);

                log?.Invoke($"Trimming the high-FPS recording ({encoder.Label})...");
                var masterTail = new[] { "-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "256k", interMp4 };
                var masterArgs = new List<string>(ffArgs);
                if (encoder.IsHardware)
                    masterArgs.AddRange(HardwareEncoderProbe.BuildVideoArgs(encoder.Encoder, quality: 12));
                else
                    masterArgs.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "12"]);
                masterArgs.AddRange(masterTail);
                try
                {
                    await RunProcessAsync(ffmpeg, masterArgs, log, ct);
                }
                catch (Exception ex) when (encoder.IsHardware && !ct.IsCancellationRequested)
                {
                    log?.Invoke($"GPU master encode ({encoder.Label}) failed ({ex.Message}). Retrying on the CPU...");
                    try { if (File.Exists(interMp4)) File.Delete(interMp4); } catch { }
                    var fallbackMaster = new List<string>(ffArgs);
                    fallbackMaster.AddRange(["-c:v", "libx264", "-preset", "veryfast", "-crf", "12"]);
                    fallbackMaster.AddRange(masterTail);
                    await RunProcessAsync(ffmpeg, fallbackMaster, log, ct);
                }

                log?.Invoke($"Running blur-cli ({s.Fps} -> {s.BlurOutputFps} FPS, blur={s.BlurAmount:0.00})...");
                await RunProcessAsync(blurCli, ["-v", "-i", interMp4, "-o", blurOut, "-c", blurCfg], log, ct);
                outPath = PublishUniqueOutput(blurOut, h, variantId, Path.GetDirectoryName(outPath)!, outPath);
            }
            else
            {
                var fpsArgs = (s.BlurOutputFps is 30 or 60 && variantId != "slowmo")
                    ? new[] { "-r", s.BlurOutputFps.ToString(CultureInfo.InvariantCulture) }
                    : Array.Empty<string>();
                var tailArgs = new List<string>();
                tailArgs.AddRange(fpsArgs);
                tailArgs.AddRange(["-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "192k", "-movflags", "+faststart", encodedPath]);

                var encodeArgs = new List<string>(ffArgs);
                encodeArgs.AddRange(HardwareEncoderProbe.BuildVideoArgs(encoder.Encoder, s.Quality));
                encodeArgs.AddRange(tailArgs);

                log?.Invoke($"Encoding MP4 with ffmpeg ({encoder.Label})...");
                try
                {
                    await RunProcessAsync(ffmpeg, encodeArgs, log, ct);
                }
                catch (Exception ex) when (encoder.IsHardware && !ct.IsCancellationRequested)
                {
                    log?.Invoke($"GPU encoder ({encoder.Label}) failed ({ex.Message}). Retrying on the CPU...");
                    // encodedPath is private to this workDir; remove only our partial temp output.
                    try { if (File.Exists(encodedPath)) File.Delete(encodedPath); } catch { }
                    var fallbackArgs = new List<string>(ffArgs);
                    fallbackArgs.AddRange(HardwareEncoderProbe.BuildVideoArgs("libx264", s.Quality));
                    fallbackArgs.AddRange(tailArgs);
                    await RunProcessAsync(ffmpeg, fallbackArgs, log, ct);
                }

                outPath = PublishUniqueOutput(encodedPath, h, variantId, Path.GetDirectoryName(outPath)!, outPath);
            }

            log?.Invoke($"Saved: {outPath} ({new FileInfo(outPath).Length:N0} bytes)");
            if (!segmentsAlreadyCut && origin is { } start && h.EndTick > start)
                spans.Add(new(start, (h.EndTick - start) / rate));
            await SaveInputTrackAsync(h, spans, rate, variantId == "slowmo" ? 2.0 : 1.0, outPath, log, ct);

            if (s.DiscordMb > 0)
            {
                log?.Invoke($"Creating {s.DiscordMb} MB Discord copy...");
                var disc = await DiscordCompressor.CreateDiscordCopyAsync(ffmpeg, encoder.Encoder, outPath, s.DiscordMb, ct);
                log?.Invoke($"Saved a Discord copy: {disc}");
            }

            // Rendered status and demo deletion are finalized by RenderQueueService only
            // after every requested variant/highlight for this match has completed.
            return new CaptureEncodeResult(outPath, savedRawPath, rawTrimS, rawOrigin);
        }
        finally
        {
            try { Directory.Delete(workDir, true); } catch { }
        }
    }

    internal void FinalizeMatchRender(HighlightItem h, bool deleteDemo, Action<string>? log) =>
        FinalizeMatchRenderCore(h, deleteDemo, vaultInsteadOfDelete: false, log);

    internal void FinalizeMatchRenderCore(HighlightItem h, bool deleteDemo, bool vaultInsteadOfDelete, Action<string>? log)
    {
        if (string.IsNullOrEmpty(h.MatchId)) return;

        string normDem;
        try { normDem = PathSafety.FullPath(h.DemoPath); }
        catch (Exception ex)
        {
            log?.Invoke($"Marked as rendered, but couldn't check the demo path: {ex.Message}");
            TryMarkRendered(h.MatchId, null, log);
            return;
        }

        var demoRetained = true;
        if (deleteDemo)
        {
            if (_archiveDemosDir == null)
            {
                log?.Invoke("Kept the demo: no archive folder is set.");
            }
            else if (!PathSafety.IsWithin(_archiveDemosDir, normDem))
            {
                // Never delete an arbitrary path supplied in a render DTO. Only the active
                // pool's demos directory is eligible, including custom archive roots.
                log?.Invoke("Kept the demo: it's outside your archive folder.");
            }
            else if (!_ledger.IsSyncedDemoPath(normDem))
            {
                // Only demos Auto-Sync downloaded itself are disposable. Imported CS2 replays and
                // picked/dropped demos are the user's own files and are always kept.
                log?.Invoke("Kept the demo: you added it or it came from CS2's replays, so ClipSharp didn't download it.");
            }
            else if (SteamEnvironment.IsCs2Running())
            {
                log?.Invoke("Kept the demo for now because CS2 is still open.");
            }
            else
            {
                try
                {
                    if (File.Exists(normDem))
                    {
                        if (vaultInsteadOfDelete && _vault != null)
                        {
                            var entry = Task.Run(() => _vault.VaultAsync(h.MatchId, normDem, h.NetworkProtocol ?? 0, CancellationToken.None)).GetAwaiter().GetResult();
                            log?.Invoke($"Vaulted the rendered demo: {Path.GetFileName(entry.VaultPath)} ({entry.CompressedBytes:N0} bytes)");
                        }
                        else
                        {
                            File.Delete(normDem);
                            if (File.Exists(normDem))
                                throw new IOException("The demo file still exists after deletion.");
                            log?.Invoke($"Deleted the rendered demo: {Path.GetFileName(normDem)}");
                        }
                    }
                    demoRetained = File.Exists(normDem);
                }
                catch (Exception ex)
                {
                    // A failed deletion retains the ledger path so cleanup can be retried.
                    log?.Invoke($"Kept the demo: {ex.Message}");
                    demoRetained = true;
                }
            }
        }

        TryMarkRendered(h.MatchId, demoRetained ? h.DemoPath : null, log);
    }

    private void TryMarkRendered(string matchId, string? demoPath, Action<string>? log)
    {
        try { _ledger.UpdateMatchStatus(matchId, "rendered", demoPath); }
        catch (Exception ex) { log?.Invoke($"Rendered status could not be saved: {ex.Message}"); }
    }

    internal static double? ComputeTimelineStartTick(
        int nominalStartTick,
        int expectedSkipTick,
        double trimS,
        double tickRate,
        bool supportsRange,
        bool reliableTimeline)
    {
        if (!reliableTimeline || double.IsNaN(trimS) || double.IsInfinity(trimS) || trimS < 0)
            return null;
        var rate = tickRate > 0 && !double.IsNaN(tickRate) && !double.IsInfinity(tickRate) ? tickRate : 64.0;
        // Range start=/end= counts render frames for the nominal highlight range. trimS contains
        // the measured raw lead-in plus a 0.5s safety trim, so the encoded first frame is 0.5s
        // after the nominal start regardless of lead-in length. Real killfeed timing verified
        // this offset; legacy captures instead retain their measured seek/preroll origin.
        if (supportsRange)
            return nominalStartTick + 0.5 * rate;
        return Math.Max(0, expectedSkipTick) + trimS * rate;
    }

}
