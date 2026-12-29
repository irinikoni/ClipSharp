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

public sealed partial class ClipRecorderService
{
    private static List<string> BuildFfmpegBaseArgs(string rawPath, double trimS, List<string> vfParts, List<string> afParts)
    {
        double preSs = Math.Max(0.0, trimS - 0.5);
        double postSs = Math.Max(0.0, trimS - preSs);
        // Never overwrite an existing input/output; user-facing outputs are additionally
        // published separately with FileMode.CreateNew.
        var args = new List<string> { "-n", "-hide_banner", "-loglevel", "warning" };
        if (trimS > 0) args.AddRange(["-ss", preSs.ToString("0.000", CultureInfo.InvariantCulture)]);
        args.AddRange(["-i", rawPath]);
        if (trimS > 0) args.AddRange(["-ss", postSs.ToString("0.000", CultureInfo.InvariantCulture)]);
        if (vfParts.Count > 0) args.AddRange(["-vf", string.Join(",", vfParts)]);
        if (afParts.Count > 0) args.AddRange(["-af", string.Join(",", afParts)]);
        return args;
    }

    /// <summary>
    /// TIGHT clips (several action clusters) record each cluster separately when the result is cut
    /// anyway: the auto-cut is on, the variant is not slow-mo (which keeps the full span), and no
    /// later variant needs the uncut raw capture.
    /// </summary>
    internal static bool ShouldRecordSegmentsOnly(HighlightItem h, AppSettings s, string variantId, string? keepRawIntoPath) =>
        s.AutoCutDeadTime && h.Segments.Count > 1 &&
        !variantId.Equals("slowmo", StringComparison.OrdinalIgnoreCase) &&
        string.IsNullOrEmpty(keepRawIntoPath);

    /// <summary>The ReShade folder to use for these settings, or null to record without it.</summary>
    private string? ResolveReShade(AppSettings s, Action<string>? log)
    {
        if (!ReShade.IsLook(s.ReShadeLook)) return null;
        var dir = _deps.FindReShade();
        if (dir == null) log?.Invoke("ReShade isn't installed, so this clip has no look applied. Install ReShade in Setup.");
        return dir;
    }

    private void KeepHlaeThatWorked(string? hlaeExe, string csgoDir, string? patchVersion)
    {
        // Stock it up for when this CS2 version is one of the saved old ones.
        if (hlaeExe != null && Cs2Launcher.IsLiveInstall(csgoDir)) _deps.KeepHlaeFor(patchVersion);
    }

    /// <summary>Writes the look's settings and returns the DLL for HLAE to inject.</summary>
    internal static string? PrepareReShade(string? dir, AppSettings s)
    {
        if (dir == null) return null;
        ReShade.Configure(dir, s.ReShadeLook);
        return ReShade.Dll(dir);
    }

    /// <summary>
    /// Preroll to trim from a cluster capture that ends at the cluster's end tick: raw duration
    /// minus the cluster length. Null when the duration is unknown or shorter than the cluster.
    /// </summary>
    internal static double? EndAlignedTrim(double? rawDurationS, ClipSegment seg, double tickRate)
    {
        if (rawDurationS is not { } raw || raw <= 0) return null;
        var segS = (seg.EndTick - seg.StartTick) / (tickRate > 0 ? tickRate : 64.0);
        var trim = raw - segS;
        return trim >= 0 ? Math.Round(trim, 3) : null;
    }

    /// <summary>A copy of <paramref name="h"/> covering only <paramref name="seg"/>.</summary>
    internal static HighlightItem SegmentHighlight(HighlightItem h, ClipSegment seg)
    {
        var json = JsonSerializer.Serialize(h, CoreJsonContext.Default.HighlightItem);
        var copy = JsonSerializer.Deserialize(json, CoreJsonContext.Default.HighlightItem)!;
        copy.StartTick = seg.StartTick;
        copy.EndTick = seg.EndTick;
        copy.Segments = [seg];
        copy.HasDeadTimeCut = false;
        return copy;
    }

    /// <summary>Trims each capture's preroll and joins them in order into one clip.</summary>
    private static async Task JoinCapturesAsync(
        string ffmpeg,
        List<(string Path, double TrimS)> captures,
        string outPath,
        EncoderInfo encoder,
        Action<string>? log,
        CancellationToken ct)
    {
        List<string> BuildArgs(IEnumerable<string> videoCodecArgs)
        {
            var args = new List<string> { "-y", "-hide_banner", "-loglevel", "warning" };
            var fc = new List<string>();
            var concat = new StringBuilder();
            for (int i = 0; i < captures.Count; i++)
            {
                args.AddRange(["-i", captures[i].Path]);
                var idx = i.ToString(CultureInfo.InvariantCulture);
                var start = Math.Max(0.0, captures[i].TrimS).ToString("0.000", CultureInfo.InvariantCulture);
                fc.Add($"[{idx}:v]trim=start={start},setpts=PTS-STARTPTS[v{idx}]");
                fc.Add($"[{idx}:a]atrim=start={start},asetpts=PTS-STARTPTS[a{idx}]");
                concat.Append($"[v{idx}][a{idx}]");
            }
            fc.Add($"{concat}concat=n={captures.Count.ToString(CultureInfo.InvariantCulture)}:v=1:a=1[vout][aout]");
            args.AddRange(["-filter_complex", string.Join(";", fc), "-map", "[vout]", "-map", "[aout]"]);
            args.AddRange(videoCodecArgs);
            args.AddRange(["-pix_fmt", "yuv420p", "-c:a", "aac", "-b:a", "256k", outPath]);
            return args;
        }

        string[] cpu = ["-c:v", "libx264", "-preset", "veryfast", "-crf", "12"];
        if (!encoder.IsHardware)
        {
            await RunProcessAsync(ffmpeg, BuildArgs(cpu), log, ct);
            return;
        }
        try
        {
            await RunProcessAsync(ffmpeg, BuildArgs(HardwareEncoderProbe.BuildVideoArgs(encoder.Encoder, quality: 12)), log, ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log?.Invoke($"GPU join ({encoder.Label}) failed ({ex.Message}). Retrying on the CPU...");
            try { if (File.Exists(outPath)) File.Delete(outPath); } catch { }
            await RunProcessAsync(ffmpeg, BuildArgs(cpu), log, ct);
        }
    }

    private static async Task StitchSegmentsAsync(
        string ffmpeg,
        string rawPath,
        double trimS,
        int baseStartTick,
        double tickRate,
        List<ClipSegment> segments,
        string outPath,
        Action<string>? log,
        CancellationToken ct)
    {
        double tr = tickRate > 0 ? tickRate : 64.0;
        var fc = new List<string>();
        var concatInputs = new List<string>();

        for (int i = 0; i < segments.Count; i++)
        {
            double sSec = Math.Max(0.0, trimS + (segments[i].StartTick - baseStartTick) / tr);
            double eSec = Math.Max(sSec + 0.5, trimS + (segments[i].EndTick - baseStartTick) / tr);
            var sStr = sSec.ToString("0.000", CultureInfo.InvariantCulture);
            var eStr = eSec.ToString("0.000", CultureInfo.InvariantCulture);
            var index = i.ToString(CultureInfo.InvariantCulture);
            fc.Add($"[0:v]trim=start={sStr}:end={eStr},setpts=PTS-STARTPTS[v{index}]");
            fc.Add($"[0:a]atrim=start={sStr}:end={eStr},asetpts=PTS-STARTPTS[a{index}]");
            concatInputs.Add($"[v{index}][a{index}]");
        }

        fc.Add($"{string.Join("", concatInputs)}concat=n={segments.Count.ToString(CultureInfo.InvariantCulture)}:v=1:a=1[vout][aout]");
        List<string> args =
        [
            "-n", "-hide_banner", "-loglevel", "warning",
            "-i", rawPath,
            "-filter_complex", string.Join(";", fc),
            "-map", "[vout]", "-map", "[aout]",
            "-c:v", "libx264", "-preset", "veryfast", "-crf", "12", "-pix_fmt", "yuv420p",
            "-c:a", "aac", "-b:a", "256k",
            outPath,
        ];
        await RunProcessAsync(ffmpeg, args, log, ct);
    }

    private static Cs2CleanupException Cs2CleanupError()
    {
        var ex = new Cs2CleanupException("Couldn't close CS2, so your settings aren't restored yet. The backup is kept.");
        ex.Data[Cs2CleanupFailedKey] = true;
        return ex;
    }

    private async Task<(string RawPath, double TrimS, double? TimelineStartTick)> CaptureRawFromCs2Async(
        HighlightItem h,
        AppSettings s,
        string csgoDir,
        string cs2Exe,
        string userCfgDir,
        string ffmpeg,
        string workDir,
        Action<string>? log,
        CancellationToken ct,
        RenderSessionManager? session = null)
    {
        var vidInfo = SteamEnvironment.ReadCs2VideoInfo(userCfgDir);
        int rw = vidInfo.Width, rh = vidInfo.Height;
        if (!string.IsNullOrWhiteSpace(s.RenderRes) && !s.RenderRes.Equals("auto", StringComparison.OrdinalIgnoreCase))
        {
            var sp = s.RenderRes.ToLowerInvariant().Split('x');
            if (sp.Length == 2 &&
                int.TryParse(sp[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var pw) &&
                int.TryParse(sp[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var ph))
            {
                rw = pw;
                rh = ph;
            }
        }

        var (screenW, screenH) = NativeMethods.GetPrimaryScreenSize();
        if (screenW >= 640 && screenH >= 480 && (rw > screenW || rh > screenH))
        {
            log?.Invoke($"Lowering capture resolution from {rw}x{rh} to your monitor's {screenW}x{screenH}...");
            rw = Math.Min(rw, screenW);
            rh = Math.Min(rh, screenH);
        }
        rw = Math.Max(640, rw & ~1);
        rh = Math.Max(480, rh & ~1);

        var sourceDemo = PathSafety.FullPath(h.DemoPath);
        if (!File.Exists(sourceDemo))
            throw new FileNotFoundException("The selected demo file no longer exists.", sourceDemo);

        string demoRel = "";
        string? copiedDemo = null;
        string cfgTmp = "";
        string conlogPath = "";
        string movieDir = "";
        string rawMp4 = "";
        int bitrate = s.Fps >= 120 ? 45 : 35;
        bool supportsRange = SteamEnvironment.SupportsPlaydemoRange(csgoDir);
        int expectedSkipTick = Math.Max(0, h.StartTick - (supportsRange ? 100 : 96));
        int slotIdx = Math.Max(0, h.PlayerSpecSlot - 1);

        // Session mode: the persistent session owns the demo copy, movie dir and config guard;
        // the take context supplies the paths. Single-take mode keeps the original per-render setup.
        if (session == null)
        {
            if (PathSafety.IsWithin(csgoDir, sourceDemo))
            {
                var relative = Path.GetRelativePath(csgoDir, sourceDemo);
                PathSafety.EnsureSafeRelativePath(relative);
                demoRel = relative.Replace('\\', '/');
            }
            else
            {
                var replaysDir = Path.Combine(csgoDir, "replays");
                Directory.CreateDirectory(replaysDir);
                var tempName = $"_clip_tmp_{Guid.NewGuid():N}.dem";
                copiedDemo = PathSafety.FullPath(Path.Combine(replaysDir, tempName));
                PathSafety.EnsureWithin(replaysDir, copiedDemo, "a temporary demo copy");
                File.Copy(sourceDemo, copiedDemo, overwrite: false);
                demoRel = $"replays/{tempName}";
            }

            cfgTmp = Path.Combine(csgoDir, "cfg", "ace_render_tmp.cfg");
            conlogPath = Path.Combine(csgoDir, "console.log");
            movieDir = Path.Combine(csgoDir, "movie_ace_tmp");
            rawMp4 = Path.Combine(movieDir, "clip_raw.mp4");
        }

        using var power = new PowerRequestScope();
        using var cfgGuard = session == null ? new SafeConfigGuard(userCfgDir) : null;
        cfgGuard?.Backup();
        // CS2 gets its own copy of the settings; the backup stays as a safety net.
        using var tempSettings = session == null ? TempCs2Settings.Create(userCfgDir, rw, rh, s.GraphicsPreset, reShade: ReShade.IsLook(s.ReShadeLook)) : null;
        var normCsgoDir = Path.GetFullPath(csgoDir);
        using var overlayGuard = session == null ? new GameInfoOverlayGuard(normCsgoDir) : null;
        if (overlayGuard != null &&
            !normCsgoDir.Contains(@"steamapps\common\counter-strike global offensive", StringComparison.OrdinalIgnoreCase))
        {
            var overlaySrcVpk = Path.Combine(Path.GetFullPath(Path.Combine(normCsgoDir, "..", "..")), "cs2clip_overlay_src", "pak02_dir.vpk");
            if (File.Exists(overlaySrcVpk) && overlayGuard.TryMountOverlay(overlaySrcVpk))
                log?.Invoke("Added the compact cosmetics pack for this saved CS2 version.");
        }

        Process? activeProc = null;
        Exception? pendingError = null;
        var cs2CleanupFailed = false;
        void StopActiveProcess()
        {
            var proc = activeProc;
            if (proc == null) return;
            activeProc = null;
            if (!KillAndWait(proc))
                cs2CleanupFailed = true;
            try { proc.Dispose(); } catch { }
        }

        try
        {
            if (session == null)
                Directory.CreateDirectory(Path.GetDirectoryName(cfgTmp)!);
            int? demoRenderFrames = null;
            SessionTakeContext? takeCtx = null;

            var reShade = ResolveReShade(s, log);
            var wantsHlae = s.HideSpecPanel || reShade != null;
            var buildPatch = SteamEnvironment.ReadPatchVersion(normCsgoDir);
            var buildHlae = wantsHlae && !Cs2Launcher.IsLiveInstall(normCsgoDir)
                ? await _deps.GetHlaeForBuildAsync(buildPatch, log, ct)
                : null;
            var hlaeExe = Cs2Launcher.ResolveHlae(wantsHlae, normCsgoDir, _deps.FindHlae(), log, buildHlae);
            // HLAE also keeps the interface at real speed (see UiClockCommands), so use it whenever it is there.
            if (!wantsHlae)
                hlaeExe = Cs2Launcher.IsLiveInstall(normCsgoDir) ? _deps.FindHlae() : _deps.FindHlaeForBuild(buildPatch);
            if (hlaeExe == null)
                log?.Invoke("Recording without HLAE, so interface animations such as the end-of-match cards play too fast in this clip. The game itself is not affected. Install HLAE in Setup.");

            for (int attempt = 1; attempt <= 2; attempt++)
            {
                if (attempt > 1 && hlaeExe != null)
                {
                    // A clip with the bar beats no clip when HLAE lags behind a CS2 update.
                    log?.Invoke("Retrying without HLAE, so the spectator bar stays visible and interface animations play too fast in this clip. If this keeps happening, update HLAE in Setup.");
                    hlaeExe = null;
                }
                Process proc;
                VConsoleClient vc;
                VConsoleClient? vcOwned = null;
                List<string> liveCmds;
                string? incompatibleError = null;

                if (session != null)
                {
                    if (attempt > 1)
                    {
                        log?.Invoke($"Retrying take in a fresh session (attempt {attempt}/2)...");
                        await session.CloseAsync("retrying the take after a failure", log);
                        await Task.Delay(3000, ct);
                    }
                    try
                    {
                        takeCtx = await session.BeginTakeAsync(h, s, csgoDir, cs2Exe, userCfgDir, ffmpeg, rw, rh, hlaeExe, log, ct, reShade);
                    }
                    catch (InvalidOperationException ex) when (hlaeExe != null && attempt == 1)
                    {
                        log?.Invoke($"CS2 didn't start through HLAE: {ex.Message}");
                        continue;
                    }
                    proc = takeCtx.Proc;
                    vc = takeCtx.Vc;
                    rawMp4 = takeCtx.RawMp4;
                    movieDir = takeCtx.MovieDir;
                    conlogPath = takeCtx.ConlogPath;
                    cfgTmp = takeCtx.CfgPath;
                    supportsRange = takeCtx.SupportsRange;
                    expectedSkipTick = takeCtx.ExpectedSkipTick;
                    slotIdx = takeCtx.SlotIdx;
                    liveCmds = takeCtx.LiveCmds;
                    demoRenderFrames = null;
                    log?.Invoke(takeCtx.LaunchedFresh
                        ? $"Take started in a fresh persistent CS2 session (attempt {attempt}/2)..."
                        : $"Take started in the open CS2: demo rewound, no relaunch (attempt {attempt}/2)...");
                }
                else
                {
                    StopActiveProcess();
                    if (cs2CleanupFailed)
                        throw Cs2CleanupError();
                    ct.ThrowIfCancellationRequested();
                    if (Directory.Exists(movieDir)) Directory.Delete(movieDir, true);
                    Directory.CreateDirectory(movieDir);
                    if (File.Exists(conlogPath)) { try { File.Delete(conlogPath); } catch { } }

                    liveCmds = BuildConvarList(s);
                    var playLine = supportsRange
                        ? FormattableString.Invariant($"playdemo \"{demoRel}\" start={h.StartTick} end={h.EndTick} --startmovie movie_ace_tmp/clip_raw mp4 framerate {s.Fps} bitrate {bitrate} no_unique_dir quit\n")
                        : FormattableString.Invariant($"playdemo \"{demoRel}\" --startmovie movie_ace_tmp/clip_raw mp4 framerate {s.Fps} bitrate {bitrate} no_unique_dir quit\n");

                    var cfgText = string.Join("\n", liveCmds) + "\n"
                                  + "demo_quitafterplayback 1\n"
                                  + FormattableString.Invariant($"host_framerate {s.Fps}\n")
                                  + playLine;
                    await File.WriteAllTextAsync(cfgTmp, cfgText, ct);

                    var launchArgs = new[] { "-steam", "-insecure", "-novid", "-vconsole", "-windowed", "-noborder", "-w", rw.ToString(CultureInfo.InvariantCulture), "-h", rh.ToString(CultureInfo.InvariantCulture), "-condebug", "+exec", "ace_render_tmp.cfg" };

                    var modeTag = supportsRange ? "" : ", legacy beta seek";
                    await SteamStarter.EnsureReadyAsync(log, ct).ConfigureAwait(false);
                    log?.Invoke($"Launching CS2 ({rw}x{rh} @ {s.Fps} FPS, {bitrate} Mbps{modeTag}, attempt {attempt}/2)...");
                    try
                    {
                        proc = await Cs2Launcher.StartAsync(cs2Exe, launchArgs, hlaeExe, ct, tempSettings?.Folder,
                        hlaeExe != null ? PrepareReShade(reShade, s) : null);
                    }
                    catch (InvalidOperationException ex) when (hlaeExe != null && attempt == 1)
                    {
                        log?.Invoke($"CS2 didn't start through HLAE: {ex.Message}");
                        continue;
                    }
                    activeProc = proc;
                    demoRenderFrames = null;
                    vcOwned = new VConsoleClient();
                    vc = vcOwned;
                }

                using (vcOwned)
                {
                    if (session == null && !await vc.ConnectAsync(TimeSpan.FromSeconds(35), ct))
                    {
                        try { proc.Kill(true); } catch { }
                        if (attempt == 1)
                        {
                            log?.Invoke("VConsole timed out on attempt 1; retrying in 3s...");
                            await Task.Delay(3000, ct);
                            continue;
                        }
                        throw new InvalidOperationException("Could not connect to CS2 VConsole (127.0.0.1:29000).");
                    }

                    // A re-take inside a persistent session reuses the same VConsoleClient, whose buffer
                    // already holds the previous take's lines. Start at the position captured before
                    // this take's commands were sent so stale lines never fire handlers and this
                    // take's first lines are never skipped.
                    int cursor = session != null ? takeCtx!.VcCursorStart : 0;
                    bool locked = false;
                    bool legacySeekSent = false;
                    bool legacySeekWaitLogged = false;
                    DateTime? legacySignonWaitStarted = null;
                    bool legacyStopping = false;
                    int pushBehindCount = 0;
                    DateTime? lastPushBehind = null;
                    DateTime? lastLegacyPoll = null;
                    var legacySeekGate = new LegacySeekRetryGate();
                    string? fatalPlaybackError = null;
                    DateTime? errorDetectedAt = null;
                    DateTime? playbackFinishedAt = null;
                    DateTime? vcClosedAt = null;
                    bool takeEnded = false; // session mode: set once this take's movie was ended

                    var skipPrefix = FormattableString.Invariant($"Demo Skipping finished at tick {expectedSkipTick}");
                    var t0 = DateTime.UtcNow;
                    var maxWait = TimeSpan.FromSeconds(Math.Max(600, ((h.EndTick - h.StartTick) / Math.Max(1.0, h.TickRate)) * (s.Fps / 15.0) + 180));

                    while (!proc.HasExited && !takeEnded)
                    {
                        var now = DateTime.UtcNow;
                        if (ct.IsCancellationRequested)
                        {
                            // Session mode: never kill the persistent process here — the catch
                            // below closes the session (quit + config restore) instead.
                            if (session == null) { try { proc.Kill(true); } catch { } }
                            ct.ThrowIfCancellationRequested();
                        }
                        if (now - t0 > maxWait)
                        {
                            if (session == null) { try { proc.Kill(true); } catch { } }
                            throw new TimeoutException($"CS2 render exceeded {maxWait.TotalSeconds:0}s timeout.");
                        }

                        if (s.BackgroundCs2 && pushBehindCount < 2 && (!lastPushBehind.HasValue || (now - lastPushBehind.Value).TotalSeconds >= 2.0))
                        {
                            NativeMethods.PushProcessWindowsBehind(proc.Id);
                            lastPushBehind = now;
                            pushBehindCount++;
                        }

                        if (ShouldPollLegacyPlayback(supportsRange, legacyStopping, locked) && (!lastLegacyPoll.HasValue || (now - lastLegacyPoll.Value).TotalSeconds >= 1.2))
                        {
                            vc.SendCommand("demo_goto");
                            lastLegacyPoll = now;
                        }

                        var (newLines, nextCursor) = vc.GetNewLines(cursor);
                        cursor = nextCursor;
                        foreach (var (ts, line) in newLines)
                        {
                            if (line.Contains("NETWORK_DISCONNECT_REPLAY_INCOMPATIBLE", StringComparison.OrdinalIgnoreCase) ||
                                line.Contains("is incompatible", StringComparison.OrdinalIgnoreCase))
                            {
                                incompatibleError = $"This CS2 version can't play the demo ({line}). Save or download a matching one.";
                                errorDetectedAt ??= now;
                                log?.Invoke($"CS2 ERROR: {line}");
                            }
                            else if (line.Contains("Error opening demo", StringComparison.OrdinalIgnoreCase) ||
                                     line.Contains("Couldn't open", StringComparison.OrdinalIgnoreCase) ||
                                     line.Contains("Failed to start recording movie", StringComparison.OrdinalIgnoreCase))
                            {
                                incompatibleError ??= $"CS2 failed to open/record demo: {line}";
                                errorDetectedAt ??= now;
                                log?.Invoke($"CS2 ERROR: {line}");
                            }
                            else if (IsFatalPlaybackError(line))
                            {
                                fatalPlaybackError ??= line;
                                errorDetectedAt ??= now;
                                log?.Invoke($"CS2 ERROR: {line}");
                            }

                            if (line.Contains("Demo Skipping finished") || line.Contains("TrueView") || line.Contains("Demo playback finished") || line.Contains("Finishing movie"))
                                log?.Invoke($"[{(ts - t0).TotalSeconds:0.0}s] {line}");

                            if (line.Contains("Demo playback finished", StringComparison.OrdinalIgnoreCase))
                                playbackFinishedAt ??= now;

                            var mf = RenderFramesRegex().Match(line);
                            if (mf.Success && int.TryParse(mf.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var rf))
                                demoRenderFrames = rf;

                            if (session != null && !takeEnded && line.Contains("Demo playback finished", StringComparison.OrdinalIgnoreCase))
                            {
                                // Session mode: stop demo playback so startmovie finalizes the
                                // MP4 (empirically, 'endmovie' is ignored by this CS2 build and
                                // the recording keeps growing; 'disconnect' finalizes within
                                // seconds while the process stays alive for the next take).
                                vc.SendCommand("disconnect");
                                takeEnded = true;
                                log?.Invoke($"Take recorded ({demoRenderFrames?.ToString(CultureInfo.InvariantCulture) ?? "?"} render frames). Saving the video; CS2 stays open for the next take.");
                            }

                            if (!supportsRange)
                            {
                                if (line.Contains("Demo Skipping:", StringComparison.OrdinalIgnoreCase))
                                    legacySeekGate.OnSkipStarted(now);
                                else if (line.Contains("Demo Skipping finished", StringComparison.OrdinalIgnoreCase))
                                    legacySeekGate.OnSkipFinished();

                                var mp = CurrentlyPlayingRegex().Match(line);
                                if (mp.Success &&
                                    int.TryParse(mp.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var curTick) &&
                                    int.TryParse(mp.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var totalTicks))
                                {
                                    if (!legacySeekSent && !locked && totalTicks > 0)
                                    {
                                        legacySignonWaitStarted ??= now;
                                        if (!ShouldSendInitialLegacySeek(curTick, totalTicks))
                                        {
                                            // demo_goto during signon can race the initial full entity update and
                                            // crash in CopyNewEntity. Wait until playback itself has advanced.
                                            if (HasLegacySignonTimedOut(now, legacySignonWaitStarted.Value))
                                                throw new InvalidOperationException($"CS2 demo playback remained at tick {curTick} for {LegacySignonTimeout.TotalSeconds:0}s while loading, so it never jumped to the highlight.");
                                            if (!legacySeekWaitLogged)
                                            {
                                                log?.Invoke($"Demo loaded ({totalTicks} ticks) . Waiting for playback before jumping to tick {expectedSkipTick}...");
                                                legacySeekWaitLogged = true;
                                            }
                                        }
                                        else
                                        {
                                            log?.Invoke($"Demo playback ready at tick {curTick} . Jumping to tick {expectedSkipTick}...");
                                            vc.SendCommand(FormattableString.Invariant($"demo_goto {expectedSkipTick}"));
                                            legacySeekSent = true;
                                            legacySeekGate.OnCommandSent(now);
                                        }
                                    }
                                    else if (legacySeekSent && legacySeekGate.ShouldRetry(now, curTick, expectedSkipTick, locked))
                                    {
                                        log?.Invoke($"Retrying seek to tick {expectedSkipTick} (currently at {curTick})...");
                                        vc.SendCommand(FormattableString.Invariant($"demo_goto {expectedSkipTick}"));
                                        legacySeekGate.OnCommandSent(now);
                                    }
                                    else if (legacySeekSent && !locked && curTick >= expectedSkipTick - 128)
                                    {
                                        vc.SendCommand(FormattableString.Invariant($"spec_lock_to_accountid {h.PlayerAccountId}"));
                                        vc.SendCommand(FormattableString.Invariant($"spec_player {h.PlayerSpecSlot}"));
                                        vc.SendCommand("spec_mode 2");
                                        foreach (var c in liveCmds) vc.SendCommand(c);
                                        locked = true;
                                    }

                                    if (locked && !legacyStopping && curTick >= h.EndTick)
                                    {
                                        log?.Invoke($"Reached the end of the clip. Saving the MP4...");
                                        if (session == null)
                                        {
                                            vc.SendCommand("disconnect");
                                            vc.SendCommand("quit");
                                        }
                                        else
                                        {
                                            // Session mode: stop playback so the movie finalizes;
                                            // the next take's exec rolls the replay back and re-records.
                                            vc.SendCommand("disconnect");
                                            takeEnded = true;
                                        }
                                        legacyStopping = true;
                                        playbackFinishedAt ??= now;
                                    }
                                }
                            }

                            if (!locked && (line.Contains(skipPrefix) || (expectedSkipTick > 100 && line.Contains("Demo Skipping finished at tick ") && !line.Contains("tick 0"))))
                            {
                                vc.SendCommand(FormattableString.Invariant($"spec_lock_to_accountid {h.PlayerAccountId}"));
                                vc.SendCommand(FormattableString.Invariant($"spec_player {h.PlayerSpecSlot}"));
                                vc.SendCommand("spec_mode 2");
                                foreach (var c in liveCmds) vc.SendCommand(c);
                                locked = true;
                            }

                            if (locked && line.Contains("TrueView active for slot ") && !line.Contains(FormattableString.Invariant($"slot {slotIdx}")))
                            {
                                vc.SendCommand(FormattableString.Invariant($"spec_lock_to_accountid {h.PlayerAccountId}"));
                                vc.SendCommand(FormattableString.Invariant($"spec_player {h.PlayerSpecSlot}"));
                                vc.SendCommand("spec_mode 2");
                            }
                        }

                        if (errorDetectedAt.HasValue && (now - errorDetectedAt.Value).TotalSeconds > 3.5)
                        {
                            log?.Invoke("CS2 froze while closing after it rejected the demo. Forcing it to close...");
                            if (session == null) { try { proc.Kill(true); } catch { } }
                            break;
                        }
                        if (playbackFinishedAt.HasValue && (now - playbackFinishedAt.Value).TotalSeconds > 25.0)
                        {
                            log?.Invoke("CS2 froze while closing. Forcing it to close...");
                            if (session == null) { try { proc.Kill(true); } catch { } }
                            break;
                        }
                        if (vc.IsClosed)
                        {
                            vcClosedAt ??= now;
                            if ((now - vcClosedAt.Value).TotalSeconds > 10.0)
                            {
                                log?.Invoke("CS2 froze while closing. Forcing it to close...");
                                if (session == null) { try { proc.Kill(true); } catch { } }
                                break;
                            }
                        }

                        await Task.Delay(50, ct);
                    }

                    if (incompatibleError != null)
                        throw new InvalidOperationException(incompatibleError);

                    if (fatalPlaybackError != null)
                    {
                        log?.Invoke("--- VConsole tail ---");
                        foreach (var (_, msg) in vc.GetTail(25))
                            log?.Invoke(msg);
                        if (attempt == 1)
                        {
                            log?.Invoke($"CS2 fatal error on attempt 1: {fatalPlaybackError}; retrying in 3s...");
                            await Task.Delay(3000, ct);
                            continue;
                        }
                        throw new InvalidOperationException($"CS2 fatal error: {fatalPlaybackError}");
                    }

                    // Session mode: the take ended cleanly (endmovie sent); finalization is awaited in
                    // CompleteTakeAsync, so do not misread a still-growing file as a crashed take.
                    if (session != null && takeEnded)
                        break;

                    if (File.Exists(rawMp4) && new FileInfo(rawMp4).Length > 0)
                        break;

                    log?.Invoke("--- VConsole tail ---");
                    foreach (var (_, msg) in vc.GetTail(25))
                        log?.Invoke(msg);

                    if (attempt == 1)
                    {
                        log?.Invoke($"CS2 exited unexpectedly (code {proc.ExitCode}); retrying in 3s...");
                        await Task.Delay(3000, ct);
                        continue;
                    }
                    throw new InvalidOperationException($"CS2 exited with code {proc.ExitCode}. The recording is missing or incomplete.");
                }
            }

            if (session != null && takeCtx != null)
            {
                // Session mode: the session owns the process, config guard and cleanup. Finalize
                // only this take (probe/trim/move) and leave CS2 open for the next re-take.
                var completed = await session.CompleteTakeAsync(takeCtx, h, s, demoRenderFrames, workDir, log, ct);
                KeepHlaeThatWorked(hlaeExe, normCsgoDir, buildPatch);
                return (completed.RawPath, completed.TrimS, completed.TimelineStartTick);
            }

            StopActiveProcess();
            if (cs2CleanupFailed)
                throw Cs2CleanupError();
            if (cfgGuard!.TryRestore())
                log?.Invoke("Your CS2 settings are restored.");
            else
                throw new InvalidOperationException(
                    "Couldn't confirm your CS2 settings were restored, so this render isn't marked done. The backup is kept.");

            var (rawDur, rawFps) = await DiscordCompressor.ProbeDurationAndFpsAsync(ffmpeg, rawMp4, ct);
            double effFps = rawFps ?? s.Fps;
            bool reliableTimeline = rawDur.HasValue && demoRenderFrames.HasValue &&
                                    effFps > 0 && !double.IsNaN(effFps) && !double.IsInfinity(effFps);
            double trimS = reliableTimeline
                ? Math.Round(Math.Max(0.0, rawDur.GetValueOrDefault() - (demoRenderFrames.GetValueOrDefault() / effFps)) + 0.5, 2)
                : 4.0;
            // start=/legacy demo_goto begins with engine preroll. The encoded MP4 starts
            // after trimS, so preserve that exact origin for later tick-aligned composition.
            double? timelineStartTick = ComputeTimelineStartTick(h.StartTick, expectedSkipTick, trimS, h.TickRate, supportsRange, reliableTimeline);
            log?.Invoke(FormattableString.Invariant(
                $"Timeline probe: rawDur={rawDur:0.###}s renderFrames={demoRenderFrames} fps={effFps:0.###} trimS={trimS:0.00}s range={supportsRange} originTick={timelineStartTick:0.###}"));

            var keptRaw = Path.Combine(workDir, "clip_raw.mp4");
            File.Move(rawMp4, keptRaw, overwrite: true);
            KeepHlaeThatWorked(hlaeExe, normCsgoDir, buildPatch);
            return (keptRaw, trimS, timelineStartTick);
        }
        catch (Exception ex)
        {
            pendingError = ex;
            if (session != null)
            {
                // A failed or cancelled take must not leave a half-configured game running:
                // close the session (quit + config restore) before propagating.
                try { await session.CloseAsync($"take failed: {ex.Message}", log); } catch { }
            }
            throw;
        }
        finally
        {
            // Session mode: the session owner closes the process/config on failure (catch above)
            // or keeps them held for the next take on success (CompleteTakeAsync already ran).
            if (session == null)
            {
                // This runs for Task.Delay cancellation as well as every error/exit path.
                StopActiveProcess();
                if (cs2CleanupFailed)
                {
                    if (pendingError != null)
                        pendingError.Data[Cs2CleanupFailedKey] = true;
                    // Do not delete files out from under a process that could not be stopped.
                    log?.Invoke("Couldn't finish cleaning up CS2. Your settings backup is kept.");
                    if (pendingError == null)
                        throw Cs2CleanupError();
                }
                else
                {
                    // Restoration is mandatory for a successful capture. If another exception is
                    // already in flight, retain it and attach the cleanup failure instead of masking it.
                    var restored = cfgGuard!.TryRestore();
                    if (!restored)
                    {
                        var restoreError = new InvalidOperationException(
                            "Couldn't confirm your CS2 settings were restored. The backup is kept.");
                        if (pendingError == null)
                            throw restoreError;
                        pendingError.Data["ClipSharp.ConfigRestoreFailed"] = true;
                        log?.Invoke($"ERROR: {restoreError.Message}");
                    }
                    else
                    {
                        try { if (File.Exists(cfgTmp)) File.Delete(cfgTmp); } catch { }
                        try { if (File.Exists(conlogPath)) File.Delete(conlogPath); } catch { }
                        try { if (copiedDemo != null && File.Exists(copiedDemo)) File.Delete(copiedDemo); } catch { }
                        try { if (Directory.Exists(movieDir)) Directory.Delete(movieDir, true); } catch { }
                    }
                }
            }
        }
    }

    internal static bool KillAndWait(Process? process)
    {
        if (process == null) return true;

        try
        {
            if (!process.HasExited)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
            }

            // Never let config cleanup race a process that is still exiting.
            return process.WaitForExit(10_000) && process.HasExited;
        }
        catch
        {
            return false;
        }
    }

    public static async Task RunProcessAsync(string exe, IEnumerable<string> args, Action<string>? log, CancellationToken ct)
    {
        var psi = new ProcessStartInfo(exe)
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        foreach (var a in args) psi.ArgumentList.Add(a);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException($"Failed to start '{exe}'.");
        try
        {
            p.OutputDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log?.Invoke(e.Data); };
            p.ErrorDataReceived += (_, e) => { if (!string.IsNullOrWhiteSpace(e.Data)) log?.Invoke(e.Data); };
            p.BeginOutputReadLine();
            p.BeginErrorReadLine();

            await p.WaitForExitAsync(ct);
            if (p.ExitCode != 0)
                throw new InvalidOperationException($"Process '{Path.GetFileName(exe)}' exited with code {p.ExitCode}.");
        }
        catch (Exception)
        {
            // Preserve the original cancellation/error after terminating the child process.
            KillAndWait(p);
            throw;
        }
    }

    internal static readonly TimeSpan LegacySignonTimeout = TimeSpan.FromSeconds(45);

    internal static bool ShouldSendInitialLegacySeek(int currentTick, int totalTicks) =>
        totalTicks > 0 && currentTick > 0;

    internal static bool HasLegacySignonTimedOut(DateTime now, DateTime startedAt) =>
        now - startedAt >= LegacySignonTimeout;

    internal static bool ShouldPollLegacyPlayback(bool supportsRange, bool legacyStopping, bool locked)
    {
        // POV lock must not stop tick polling: these responses drive end-tick shutdown.
        return !supportsRange && !legacyStopping;
    }

    internal static bool IsFatalPlaybackError(string line) =>
        line.Contains("FATAL ERROR:", StringComparison.OrdinalIgnoreCase);

    [GeneratedRegex(@"Demo playback finished\s*\([^,]+,\s*(\d+)\s+render frames")]
    private static partial Regex RenderFramesRegex();

    [GeneratedRegex(@"Currently playing\s+(\d+)\s+of\s+(\d+)\s+ticks")]
    private static partial Regex CurrentlyPlayingRegex();
}