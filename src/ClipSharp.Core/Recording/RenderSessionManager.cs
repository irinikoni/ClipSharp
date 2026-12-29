using System.Diagnostics;
using System.Globalization;
using ClipSharp.Core.Config;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Win32;

namespace ClipSharp.Core.Recording;

/// <summary>Everything the monitor loop needs for one take inside a persistent session.</summary>
public sealed record SessionTakeContext
{
    public required Process Proc { get; init; }
    public required VConsoleClient Vc { get; init; }
    public required string RawMp4 { get; init; }
    public required string MovieDir { get; init; }
    public required string ConlogPath { get; init; }
    public required string CfgPath { get; init; }
    public required int ExpectedSkipTick { get; init; }
    public required bool SupportsRange { get; init; }
    public required List<string> LiveCmds { get; init; }
    public required int SlotIdx { get; init; }
    public required bool LaunchedFresh { get; init; }
    /// <summary>VConsole buffer position when this take started; the monitor cursor begins here.</summary>
    public required int VcCursorStart { get; init; }
}

/// <summary>
/// Owns a persistent render CS2 process so repeated renders of a replay do not close and
/// re-open the game: each take re-issues playdemo (rolling the replay back to tick 0) through
/// the VConsole command channel with a freshly written cfg built from the CURRENT settings,
/// then records with startmovie. The process, VConsole connection and config backup stay held
/// between takes; incompatible requests (different build, resolution or graphics preset)
/// recycle the session automatically, and cancel/close/shutdown restore the user config.
/// </summary>
public sealed class RenderSessionManager : IDisposable
{
    private readonly object _gate = new();
    private readonly SemaphoreSlim _takeGate = new(1, 1);
    private Process? _proc;
    private VConsoleClient? _vc;
    private SafeConfigGuard? _cfgGuard;
    private TempCs2Settings? _tempSettings;
    private string? _csgoDir;
    private string? _cs2Exe;
    private string? _cfgDir;
    private string? _ffmpeg;
    private string? _demoRel;
    private string? _sourceDemo;
    private string? _copiedDemo;
    private string? _movieDir;
    private string? _conlogPath;
    private string? _graphicsPreset;
    private string? _hlaeExe;
    private int _rw;
    private int _rh;
    private bool _supportsRange;
    private int _takeCounter;
    private bool _recording;
    private DateTime _lastActiveUtc;
    private int _idleMinutes = 30;
    private Timer? _idleTimer;
    private bool _disposed;

    public bool HasActiveSession
    {
        get { lock (_gate) return _proc is { HasExited: false }; }
    }

    public int? ProcessId
    {
        get { lock (_gate) return _proc is { HasExited: false } p ? p.Id : null; }
    }

    public string? SessionDemoDescription
    {
        get { lock (_gate) return _proc is { HasExited: false } ? _demoRel : null; }
    }

    public string? ActiveCsgoDir
    {
        get { lock (_gate) return _proc is { HasExited: false } ? _csgoDir : null; }
    }

    public bool IsRecording
    {
        get { lock (_gate) return _recording; }
    }

    /// <summary>True when the given process id is this session's own CS2 process.</summary>
    public bool OwnsProcess(int pid)
    {
        lock (_gate) return _proc is { HasExited: false } p && p.Id == pid;
    }

    private static bool Matches(string? a, string? b) =>
        string.Equals(a, b, StringComparison.OrdinalIgnoreCase);

    private bool IsCompatibleLocked(string csgoDir, int rw, int rh, string? graphicsPreset, string sourceDemo, string? hlaeExe) =>
        IsCompatible(_csgoDir, _rw, _rh, _graphicsPreset, _sourceDemo, csgoDir, rw, rh, graphicsPreset, sourceDemo) &&
        Matches(_hlaeExe, hlaeExe); // HLAE can only be attached at launch

    /// <summary>
    /// A take can reuse the open session only when build dir, resolution, graphics preset AND
    /// the loaded demo all match — otherwise the exec would re-record the wrong demo/settings.
    /// </summary>
    internal static bool IsCompatible(
        string? sessionCsgoDir, int sessionRw, int sessionRh, string? sessionPreset, string? sessionSourceDemo,
        string csgoDir, int rw, int rh, string? graphicsPreset, string sourceDemo) =>
        Matches(sessionCsgoDir, csgoDir) && sessionRw == rw && sessionRh == rh &&
        Matches(sessionPreset, graphicsPreset) && Matches(sessionSourceDemo, sourceDemo);

    /// <summary>
    /// Begins a take: reuses the open session when compatible (rolling the replay back via a
    /// fresh playdemo exec built from the current settings), otherwise closes any stale session
    /// and launches a fresh one. Returns the context the monitor loop drives.
    /// </summary>
    public async Task<SessionTakeContext> BeginTakeAsync(
        HighlightItem h,
        AppSettings s,
        string csgoDir,
        string cs2Exe,
        string cfgDir,
        string ffmpeg,
        int rw,
        int rh,
        string? hlaeExe,
        Action<string>? log,
        CancellationToken ct, string? reShadeDir = null)
    {
        await _takeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ct.ThrowIfCancellationRequested();
            // The loaded demo is part of compatibility: a take for a different demo must
            // recycle the session, otherwise the exec would re-record the previous demo.
            var sourceDemo = PathSafety.FullPath(h.DemoPath);
            bool reuse;
            lock (_gate)
            {
                ThrowIfDisposed();
                reuse = _proc is { HasExited: false } && _vc is { IsClosed: false } &&
                        IsCompatibleLocked(csgoDir, rw, rh, LaunchPreset(s), sourceDemo, hlaeExe);
            }

            SessionTakeContext ctx;
            if (reuse)
            {
                ctx = await ExecTakeAsync(h, s, log, ct).ConfigureAwait(false);
            }
            else
            {
                await CloseAsync("take requires a different build/resolution or no session is open", log).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
                ctx = await LaunchFreshAsync(h, s, csgoDir, cs2Exe, cfgDir, ffmpeg, rw, rh, hlaeExe, log, ct, reShadeDir).ConfigureAwait(false);
            }

            lock (_gate)
            {
                _recording = true;
                _lastActiveUtc = DateTime.UtcNow;
                _idleMinutes = Math.Clamp(s.SessionIdleMinutes, 1, 24 * 60);
                ArmIdleTimerLocked();
            }
            return ctx;
        }
        finally
        {
            _takeGate.Release();
        }
    }

    private static string LaunchPreset(AppSettings s) => $"{s.GraphicsPreset}|{s.ReShadeLook}";

    private async Task<SessionTakeContext> LaunchFreshAsync(
        HighlightItem h, AppSettings s, string csgoDir, string cs2Exe, string cfgDir, string ffmpeg,
        int rw, int rh, string? hlaeExe, Action<string>? log, CancellationToken ct, string? reShadeDir)
    {
        var guard = new SafeConfigGuard(cfgDir);
        guard.Backup();
        Process? proc = null;
        TempCs2Settings? tempSettings = null;
        VConsoleClient? vc = null;
        string? copiedDemo = null;
        string? cfgPath = null;
        try
        {
            tempSettings = TempCs2Settings.Create(cfgDir, rw, rh, s.GraphicsPreset, reShade: reShadeDir != null);

            string demoRel;
            var sourceDemo = PathSafety.FullPath(h.DemoPath);
            if (!File.Exists(sourceDemo))
                throw new FileNotFoundException("The selected demo file no longer exists.", sourceDemo);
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

            var movieDir = Path.Combine(csgoDir, "movie_ace_tmp");
            var conlogPath = Path.Combine(csgoDir, "console.log");
            if (Directory.Exists(movieDir)) Directory.Delete(movieDir, true);
            Directory.CreateDirectory(movieDir);
            if (File.Exists(conlogPath)) { try { File.Delete(conlogPath); } catch { } }

            var supportsRange = SteamEnvironment.SupportsPlaydemoRange(csgoDir);
            const int takeIndex = 1;
            var rawName = $"take{takeIndex}_raw.mp4";
            var rawMp4 = Path.Combine(movieDir, rawName);
            cfgPath = Path.Combine(csgoDir, "cfg", "ace_render_tmp.cfg");
            var cfgText = BuildTakeCfg(h, s, demoRel, rawName, supportsRange, demoQuitafterPlayback: 0, includeQuit: false);
            await File.WriteAllTextAsync(cfgPath, cfgText, ct).ConfigureAwait(false);

            var launchArgs = new[] { "-steam", "-insecure", "-novid", "-vconsole", "-windowed", "-noborder", "-w", rw.ToString(CultureInfo.InvariantCulture), "-h", rh.ToString(CultureInfo.InvariantCulture), "-condebug", "+exec", "ace_render_tmp.cfg" };

            var modeTag = supportsRange ? "" : ", legacy beta seek";
            await SteamStarter.EnsureReadyAsync(log, ct).ConfigureAwait(false);
            log?.Invoke($"Launching CS2 ({rw}x{rh} @ {s.Fps} FPS{modeTag}, CS2 stays open, so the next take starts without relaunching)...");
            proc = await Cs2Launcher.StartAsync(cs2Exe, launchArgs, hlaeExe, ct, tempSettings.Folder,
                hlaeExe != null ? ClipRecorderService.PrepareReShade(reShadeDir, s) : null).ConfigureAwait(false);
            vc = new VConsoleClient();
            if (!await vc.ConnectAsync(TimeSpan.FromSeconds(35), ct).ConfigureAwait(false))
                throw new InvalidOperationException("Could not connect to CS2 VConsole (127.0.0.1:29000).");

            lock (_gate)
            {
                ThrowIfDisposed();
                _proc = proc;
                _vc = vc;
                _cfgGuard = guard;
                _tempSettings = tempSettings;
                _csgoDir = csgoDir;
                _cs2Exe = cs2Exe;
                _cfgDir = cfgDir;
                _ffmpeg = ffmpeg;
                _demoRel = demoRel;
                _sourceDemo = sourceDemo;
                _copiedDemo = copiedDemo;
                _movieDir = movieDir;
                _conlogPath = conlogPath;
                _graphicsPreset = LaunchPreset(s);
                _hlaeExe = hlaeExe;
                _rw = rw;
                _rh = rh;
                _supportsRange = supportsRange;
                _takeCounter = takeIndex;
                _lastActiveUtc = DateTime.UtcNow;
            }

            return new SessionTakeContext
            {
                Proc = proc,
                Vc = vc,
                RawMp4 = rawMp4,
                MovieDir = movieDir,
                ConlogPath = conlogPath,
                CfgPath = cfgPath,
                ExpectedSkipTick = Math.Max(0, h.StartTick - (supportsRange ? 100 : 96)),
                SupportsRange = supportsRange,
                LiveCmds = ClipRecorderService.BuildConvarList(s),
                SlotIdx = Math.Max(0, h.PlayerSpecSlot - 1),
                LaunchedFresh = true,
                VcCursorStart = 0,
            };
        }
        catch
        {
            // Launch failed before the session took ownership: undo everything so the user's
            // config is never left overridden and no process/files leak.
            try { if (proc is { HasExited: false }) proc.Kill(entireProcessTree: true); } catch { }
            try { vc?.Dispose(); } catch { }
            try { proc?.Dispose(); } catch { }
            try { guard.TryRestore(); } catch { }
            try { guard.Dispose(); } catch { }
            tempSettings?.Dispose();
            if (cfgPath != null) { try { File.Delete(cfgPath); } catch { } }
            if (copiedDemo != null) { try { File.Delete(copiedDemo); } catch { } }
            throw;
        }
    }

    private async Task<SessionTakeContext> ExecTakeAsync(
        HighlightItem h, AppSettings s, Action<string>? log, CancellationToken ct)
    {
        Process proc; VConsoleClient vc; string csgoDir; string movieDir; string conlogPath;
        string demoRel; bool supportsRange; int takeIndex;
        lock (_gate)
        {
            ThrowIfDisposed();
            proc = _proc!; vc = _vc!; csgoDir = _csgoDir!; movieDir = _movieDir!; conlogPath = _conlogPath!;
            demoRel = _demoRel!; supportsRange = _supportsRange;
            takeIndex = ++_takeCounter;
        }

        ct.ThrowIfCancellationRequested();
        // Capture the buffer position BEFORE sending any take commands so the monitor never
        // re-processes previous takes' lines nor skips this take's first lines.
        int vcCursorStart = vc.LineCount;
        // A previous take may have left the demo paused at its rolled-back position.
        vc.SendCommand("demo_resume");
        if (Directory.Exists(movieDir)) Directory.Delete(movieDir, true);
        Directory.CreateDirectory(movieDir);
        if (File.Exists(conlogPath)) { try { File.Delete(conlogPath); } catch { } }

        var rawName = $"take{takeIndex}_raw.mp4";
        var rawMp4 = Path.Combine(movieDir, rawName);
        var cfgName = $"ace_render_take{takeIndex}.cfg";
        var cfgPath = Path.Combine(csgoDir, "cfg", cfgName);
        var cfgText = BuildTakeCfg(h, s, demoRel, rawName, supportsRange, demoQuitafterPlayback: 0, includeQuit: false);
        await File.WriteAllTextAsync(cfgPath, cfgText, ct).ConfigureAwait(false);

        log?.Invoke($"CS2 is already open. Rewinding the demo to record take {takeIndex} with your current settings...");
        vc.SendCommand($"exec {cfgName}");

        return new SessionTakeContext
        {
            Proc = proc,
            Vc = vc,
            RawMp4 = rawMp4,
            MovieDir = movieDir,
            ConlogPath = conlogPath,
            CfgPath = cfgPath,
            ExpectedSkipTick = Math.Max(0, h.StartTick - (supportsRange ? 100 : 96)),
            SupportsRange = supportsRange,
            LiveCmds = ClipRecorderService.BuildConvarList(s),
            SlotIdx = Math.Max(0, h.PlayerSpecSlot - 1),
            LaunchedFresh = false,
            VcCursorStart = vcCursorStart,
        };
    }

    /// <summary>Builds one take's cfg. Session takes never quit the process themselves.</summary>
    internal static string BuildTakeCfg(HighlightItem h, AppSettings s, string demoRel, string rawName, bool supportsRange, int demoQuitafterPlayback, bool includeQuit)
    {
        var liveCmds = ClipRecorderService.BuildConvarList(s);
        int bitrate = s.Fps >= 120 ? 45 : 35;
        var quitSuffix = includeQuit ? " quit" : "";
        var playLine = supportsRange
            ? FormattableString.Invariant($"playdemo \"{demoRel}\" start={h.StartTick} end={h.EndTick} --startmovie movie_ace_tmp/{rawName} mp4 framerate {s.Fps} bitrate {bitrate} no_unique_dir{quitSuffix}\n")
            : FormattableString.Invariant($"playdemo \"{demoRel}\" --startmovie movie_ace_tmp/{rawName} mp4 framerate {s.Fps} bitrate {bitrate} no_unique_dir{quitSuffix}\n");
        return string.Join("\n", liveCmds) + "\n"
               + FormattableString.Invariant($"demo_quitafterplayback {demoQuitafterPlayback}\n")
               + FormattableString.Invariant($"host_framerate {s.Fps}\n")
               + playLine;
    }

    /// <summary>
    /// Completes a take after the monitor loop ended it: waits for the raw MP4 to finalize,
    /// probes it, computes the trim/timeline origin with the same formulas as single takes,
    /// moves the raw into the caller's work dir, and rolls the replay back to the highlight
    /// start (paused) so the open session visibly sits at the re-take position.
    /// </summary>
    public async Task<(string RawPath, double TrimS, double? TimelineStartTick)> CompleteTakeAsync(
        SessionTakeContext ctx,
        HighlightItem h,
        AppSettings s,
        int? demoRenderFrames,
        string workDir,
        Action<string>? log,
        CancellationToken ct)
    {
        string ffmpeg;
        bool supportsRange;
        lock (_gate) { ffmpeg = _ffmpeg!; supportsRange = _supportsRange; }

        // Unlike a single take (where CS2 quits and process exit guarantees the MP4 is
        // finalized), a session take stops playback with 'disconnect' while the game stays
        // alive — empirically 'endmovie' is ignored by current CS2 builds (the recording
        // keeps growing) whereas 'disconnect' finalizes the moov atom within seconds.
        // Wait until the file is actually playable, re-sending disconnect in case the first
        // command was lost, and fail loudly rather than handing a corrupt raw to the encoder.
        if (!await WaitForPlayableMp4Async(ffmpeg, ctx.RawMp4, ctx.Vc, log, ct).ConfigureAwait(false))
            throw new InvalidOperationException(
                $"The raw capture '{Path.GetFileName(ctx.RawMp4)}' wasn't saved by CS2 in time, so this take was thrown out.");

        var (rawDur, rawFps) = await DiscordCompressor.ProbeDurationAndFpsAsync(ffmpeg, ctx.RawMp4, ct).ConfigureAwait(false);
        if (!rawDur.HasValue)
            throw new InvalidOperationException("Couldn't read the recording after CS2 saved it, so this take was thrown out.");
        double effFps = rawFps ?? s.Fps;
        bool reliableTimeline = rawDur.HasValue && demoRenderFrames.HasValue &&
                                effFps > 0 && !double.IsNaN(effFps) && !double.IsInfinity(effFps);
        double trimS = reliableTimeline
            ? Math.Round(Math.Max(0.0, rawDur.GetValueOrDefault() - (demoRenderFrames.GetValueOrDefault() / effFps)) + 0.5, 2)
            : 4.0;
        double? timelineStartTick = ClipRecorderService.ComputeTimelineStartTick(h.StartTick, ctx.ExpectedSkipTick, trimS, h.TickRate, supportsRange, reliableTimeline);
        log?.Invoke(FormattableString.Invariant(
            $"Timeline probe: rawDur={rawDur:0.###}s renderFrames={demoRenderFrames} fps={effFps:0.###} trimS={trimS:0.00}s range={supportsRange} originTick={timelineStartTick:0.###}"));

        var keptRaw = Path.Combine(workDir, "clip_raw.mp4");
        File.Move(ctx.RawMp4, keptRaw, overwrite: true);

        lock (_gate)
        {
            _recording = false;
            _lastActiveUtc = DateTime.UtcNow;
            ArmIdleTimerLocked();
        }
        // Post-take state: playback was stopped with 'disconnect', so CS2 sits at the main
        // menu with the process, VConsole and config backup still held. The next take's
        // exec issues a fresh playdemo built from the CURRENT settings — that is the
        // replay rollback — so no per-take seek commands are needed here.
        try
        {
            if (ctx.Proc is { HasExited: false } p)
                NativeMethods.PushProcessWindowsBehind(p.Id);
        }
        catch { }
        log?.Invoke("CS2 is still open. Change settings and render again without relaunching.");
        return (keptRaw, trimS, timelineStartTick);
    }

    internal static async Task WaitForFileStableAsync(string path, CancellationToken ct)
    {
        long lastLength = -1;
        var stableChecks = 0;
        var deadline = DateTime.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            long length = -1;
            try { if (File.Exists(path)) length = new FileInfo(path).Length; } catch { }
            if (length > 0 && length == lastLength)
            {
                if (++stableChecks >= 3) return;
            }
            else
            {
                stableChecks = 0;
                lastLength = length;
            }
            await Task.Delay(250, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Waits until CS2 has finalized the take's MP4 (moov atom written) by polling ffprobe.
    /// Re-sends 'disconnect' every few seconds in case the original command was lost
    /// ('endmovie' is ignored by current CS2 builds — verified empirically — so playback
    /// stop via disconnect is what finalizes the recording). Size stability alone is NOT
    /// sufficient: the file size does not change while the moov atom is still pending.
    /// </summary>
    internal static async Task<bool> WaitForPlayableMp4Async(
        string ffmpeg, string path, VConsoleClient? vc, Action<string>? log, CancellationToken ct,
        TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(90));
        var nextDisconnectResend = DateTime.UtcNow + TimeSpan.FromSeconds(4);
        var announced = false;
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                if (File.Exists(path) && new FileInfo(path).Length > 4096)
                {
                    var (dur, _) = await DiscordCompressor.ProbeDurationAndFpsAsync(ffmpeg, path, ct).ConfigureAwait(false);
                    if (dur.HasValue && dur.Value > 0)
                    {
                        if (!announced) log?.Invoke("Recording saved. Checking its timing...");
                        return true;
                    }
                }
            }
            catch { }
            if (vc != null && DateTime.UtcNow >= nextDisconnectResend)
            {
                try { vc.SendCommand("disconnect"); } catch { }
                nextDisconnectResend = DateTime.UtcNow + TimeSpan.FromSeconds(4);
                if (!announced) { log?.Invoke("Waiting for CS2 to finish saving the video..."); announced = true; }
            }
            await Task.Delay(500, ct).ConfigureAwait(false);
        }
        return false;
    }

    /// <summary>Gracefully closes the session: endmovie, quit, wait, restore config, cleanup.</summary>
    public Task CloseAsync(string reason, Action<string>? log)
    {
        Process? proc; VConsoleClient? vc; SafeConfigGuard? guard; TempCs2Settings? tempSettings;
        string? movieDir, conlogPath, copiedDemo, csgoDir;
        List<string> cfgFiles = [];
        lock (_gate)
        {
            if (_proc == null) return Task.CompletedTask;
            proc = _proc; vc = _vc; guard = _cfgGuard; tempSettings = _tempSettings;
            movieDir = _movieDir; conlogPath = _conlogPath; copiedDemo = _copiedDemo; csgoDir = _csgoDir;
            if (csgoDir != null)
                try
                {
                    cfgFiles = Directory.GetFiles(Path.Combine(csgoDir, "cfg"), "ace_render_*.cfg").ToList();
                }
                catch { }
            ClearStateLocked();
        }

        log?.Invoke($"Closing CS2 ({reason})...");
        try { vc?.SendCommand("disconnect"); } catch { }
        try { vc?.SendCommand("quit"); } catch { }
        var exited = false;
        try { exited = proc.WaitForExit(10_000); } catch { }
        if (!exited)
            ClipRecorderService.KillAndWait(proc);
        try { vc?.Dispose(); } catch { }
        try { proc.Dispose(); } catch { }

        var restored = false;
        try { restored = guard?.TryRestore() ?? true; } catch { }
        if (!restored)
            log?.Invoke("ERROR: CS2 config restoration could not be verified after closing CS2. The backup is kept so it can be restored.");
        else
            log?.Invoke("Your CS2 settings are restored.");

        foreach (var f in cfgFiles) { try { File.Delete(f); } catch { } }
        try { if (conlogPath != null && File.Exists(conlogPath)) File.Delete(conlogPath); } catch { }
        try { if (copiedDemo != null && File.Exists(copiedDemo)) File.Delete(copiedDemo); } catch { }
        try { if (movieDir != null && Directory.Exists(movieDir)) Directory.Delete(movieDir, true); } catch { }
        try { guard?.Dispose(); } catch { }
        tempSettings?.Dispose();
        return Task.CompletedTask;
    }

    private void ClearStateLocked()
    {
        _proc = null;
        _vc = null;
        _cfgGuard = null;
        _csgoDir = null;
        _cs2Exe = null;
        _cfgDir = null;
        _ffmpeg = null;
        _demoRel = null;
        _sourceDemo = null;
        _copiedDemo = null;
        _movieDir = null;
        _conlogPath = null;
        _graphicsPreset = null;
        _hlaeExe = null;
        _rw = 0;
        _rh = 0;
        _takeCounter = 0;
        _recording = false;
        TryDisarmIdleTimerLocked();
    }

    private void ArmIdleTimerLocked()
    {
        TryDisarmIdleTimerLocked();
        var idle = TimeSpan.FromMinutes(Math.Clamp(_idleMinutes, 1, 24 * 60));
        var remaining = idle - (DateTime.UtcNow - _lastActiveUtc);
        if (remaining < TimeSpan.FromSeconds(1)) remaining = TimeSpan.FromSeconds(1);
        _idleTimer = new Timer(_ =>
        {
            Task.Run(async () =>
            {
                try
                {
                    DateTime last;
                    int idleMinutes;
                    bool busy;
                    lock (_gate)
                    {
                        busy = _proc is not { HasExited: false } || _recording;
                        last = _lastActiveUtc;
                        idleMinutes = _idleMinutes;
                    }
                    if (busy)
                    {
                        // Fired mid-take: re-arm so the idle close still happens later.
                        lock (_gate) { if (_proc is { HasExited: false }) ArmIdleTimerLocked(); }
                        return;
                    }
                    var remaining = TimeSpan.FromMinutes(idleMinutes) - (DateTime.UtcNow - last);
                    if (remaining > TimeSpan.Zero)
                    {
                        lock (_gate) { if (_proc is { HasExited: false }) ArmIdleTimerLocked(); }
                        return;
                    }
                    await CloseAsync("idle timeout", line => Diagnostics.AppLog.Info(line)).ConfigureAwait(false);
                }
                catch (Exception ex) { Diagnostics.AppLog.Warn($"Session idle close failed: {ex.Message}"); }
            });
        }, null, remaining, Timeout.InfiniteTimeSpan);
    }

    private void TryDisarmIdleTimerLocked()
    {
        try { _idleTimer?.Dispose(); } catch { }
        _idleTimer = null;
    }

    private void ThrowIfDisposed()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(RenderSessionManager));
    }

    public void Dispose()
    {
        lock (_gate) { _disposed = true; TryDisarmIdleTimerLocked(); }
        try { CloseAsync("dispose", null).GetAwaiter().GetResult(); } catch { }
    }
}
