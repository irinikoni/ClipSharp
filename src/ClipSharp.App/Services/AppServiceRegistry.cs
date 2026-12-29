using ClipSharp.Core.Archive;
using ClipSharp.Core.Config;
using ClipSharp.Core.Data;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Deps;
using ClipSharp.Core.Diagnostics;
using ClipSharp.Core.Recording;
using ClipSharp.Core.Steam;
using ClipSharp.Core.Win32;

namespace ClipSharp.App;

/// <summary>
/// A registered application worker whose lifetime is coordinated with the service bundle.
/// Cancellation is started by <see cref="ShutdownAsync"/>; the registry awaits every worker
/// before disposing shared Steam and ledger state.
/// </summary>
internal interface IAppWorker
{
    bool IsActive { get; }
    Task ShutdownAsync();
}

/// <summary>
/// Per-archive-root services. User operations and startup work are counted separately so a
/// slow remote blueprint refresh cannot block rendering or match sync.
/// </summary>
internal sealed record ServicesBundle(
    CasPoolManager Pool,
    DemoVaultService Vault,
    GuidedSnapshotManager Guided,
    ProtocolRouter Router,
    DemoTriageService Triage,
    MatchFetcherService Fetcher,
    ClipRecorderService Recorder,
    RenderQueueService Queue)
{
    // Access is protected by AppServiceRegistry's private service gate.
    public int ActiveOperations { get; set; }
    public int StartupOperations { get; set; }
}

/// <summary>
/// Composition and lifetime root for the App project. Feature services own their own state;
/// this type owns shared dependencies, archive-root bundle swaps, operation reservations,
/// startup, and ordered shutdown. It deliberately uses no reflection or runtime DI so the
/// Native AOT publication model remains unchanged.
/// </summary>
internal sealed class AppServiceRegistry : IDisposable
{
    private sealed class ServiceReservation
    {
        public required ServicesBundle Bundle { get; init; }
        public bool IsStartup { get; init; }
        public bool Released { get; set; }
    }

    private readonly Action<string, string> _notify;
    private readonly Action<string> _onOutputDirChanged;
    private readonly List<string> _startupWarnings = [];
    private readonly object _serviceGate = new();
    private readonly object _settingsGate = new();
    private readonly List<IAppWorker> _workers = [];
    // Registry-level so a persistent render session survives settings saves (bundle swaps).
    private readonly RenderSessionManager _renderSessions = new();

    private volatile ServicesBundle _svc = null!;
    private volatile HardwareProfile _hardware;
    private bool _disposed;
    private Task? _startupTask;
    private CancellationTokenSource? _startupCts;
    private Task? _disposeTask;

    internal HardwareProfile Hardware => _hardware;

    internal RenderSessionManager RenderSessions => _renderSessions;
    internal object SettingsGate => _settingsGate;
    internal SettingsStore Settings { get; }
    internal MatchLedgerStore Ledger { get; }
    internal SecretStore Secrets { get; }
    internal DependencyService Dependencies { get; }
    internal DemoAnalyzer Analyzer { get; }
    internal BlueprintService Blueprints { get; }
    internal SteamSessionManager Steam { get; }
    internal IReadOnlyList<string> StartupWarnings => _startupWarnings;
    internal AppSettings CurrentSettings => Settings.Current;
    internal string OutputDir => Settings.Current.OutputDir;
    internal string ThumbsDir => Path.Combine(SteamEnvironment.GetAppDataDir(), "thumbs");

    internal event Action? SettingsSaved;
    internal event Action? BundleChanged;
    internal event Action<RenderQueueSnapshot>? RenderBatchFinished;

    internal ServicesBundle CurrentBundle
    {
        get
        {
            lock (_serviceGate)
            {
                ThrowIfDisposed();
                return _svc;
            }
        }
    }

    internal AppServiceRegistry(
        Action<string, string> notify,
        Action<string> onOutputDirChanged,
        bool recoveredConfigWarning)
    {
        _notify = notify;
        _onOutputDirChanged = onOutputDirChanged;
        if (recoveredConfigWarning)
            _startupWarnings.Add("Your CS2 settings were restored after an interrupted session.");

        Settings = new SettingsStore();
        if (Settings.RecoveredFromCorruptFile)
            _startupWarnings.Add("Your ClipSharp settings couldn't be read, so the defaults are in use. The old file was kept as settings.json.bad.");
        _hardware = HardwareAutoTuner.Detect();
        AppLog.Info($"Hardware profile (boot): {_hardware.Summary}");
        Ledger = new MatchLedgerStore();
        Secrets = new SecretStore();
        Dependencies = new DependencyService();
        Analyzer = new DemoAnalyzer();
        Blueprints = new BlueprintService(embeddedLoader: MainWindow.LoadEmbeddedBlueprints);
        Steam = new SteamSessionManager(Secrets);
        Directory.CreateDirectory(ThumbsDir);

        _svc = CreateServicesBundle(ResolveEffectiveArchiveRoot(Settings.Current));
    }

    /// <summary>Starts background work after all feature workers have been registered.</summary>
    internal void StartStartup()
    {
        lock (_serviceGate)
        {
            ThrowIfDisposed();
            if (_startupTask != null) return;
            var startupSvc = _svc;
            var reservation = ReserveStartupLocked(startupSvc);
            try
            {
                _startupCts = new CancellationTokenSource();
                var startupCt = _startupCts.Token;
                _startupTask = Task.Run(() => RunStartupAsync(startupSvc, startupCt));
                TrackOperation(reservation, _startupTask);
            }
            catch
            {
                ReleaseOperation(reservation);
                throw;
            }
        }
    }

    internal void ThrowIfDisposed()
    {
        // Keep the original public error contract stable for IPC callers.
        if (_disposed) throw new ObjectDisposedException(nameof(IpcBridge));
    }

    internal T ExecuteServiceExclusive<T>(Func<T> action)
    {
        lock (_serviceGate)
        {
            ThrowIfDisposed();
            return action();
        }
    }

    internal void ExecuteServiceExclusive(Action action)
    {
        lock (_serviceGate)
        {
            ThrowIfDisposed();
            action();
        }
    }

    internal void RegisterWorker(IAppWorker worker)
    {
        lock (_serviceGate)
        {
            ThrowIfDisposed();
            if (!_workers.Contains(worker)) _workers.Add(worker);
        }
    }

    internal void NotifyOutputDirChanged(string directory) => _onOutputDirChanged(directory);

    // MainWindow's timer used this without an IPC disposed check; preserve that public behavior.
    internal RenderQueueSnapshot GetRenderSnapshot()
    {
        lock (_serviceGate) return _svc.Queue.GetSnapshot();
    }

    private static string ResolveEffectiveArchiveRoot(AppSettings settings)
    {
        var steamPath = SteamEnvironment.FindSteamPath();
        var liveCsgo = SteamEnvironment.FindCsgoDir(steamPath, settings.CsgoDirOverride);
        return string.IsNullOrWhiteSpace(settings.ArchiveRoot)
            ? CasPoolManager.DefaultArchiveRoot(liveCsgo)
            : settings.ArchiveRoot;
    }

    /// <summary>
    /// Serializes a read/merge/validate/write settings sequence with operation startup and
    /// bundle replacement. Both callbacks run under both gates; update must return an unsaved
    /// settings object and validate runs after the root-busy check but before persistence.
    /// </summary>
    internal AppSettings SaveSettings(
        Func<AppSettings, AppSettings> update,
        Action<AppSettings> validate)
    {
        lock (_serviceGate)
        {
            ThrowIfDisposed();
            lock (_settingsGate)
            {
                var previousRoot = ResolveEffectiveArchiveRoot(Settings.Current);
                var next = update(Settings.Current);
                var nextRoot = ResolveEffectiveArchiveRoot(next);
                bool rootChanged = !string.Equals(
                    PathSafety.FullPath(previousRoot),
                    PathSafety.FullPath(nextRoot),
                    StringComparison.OrdinalIgnoreCase);
                if (rootChanged && IsServicePoolBusyLocked())
                    throw new InvalidOperationException(
                        "You can't change the archive or CS2 folder while a render, sync or download is running. " +
                        "Wait for it to finish, then save again. Nothing was saved.");

                validate(next);
                var saved = SaveSettingsLocked(next);
                _onOutputDirChanged(saved.OutputDir);
                if (rootChanged) ReplaceBundleLocked(nextRoot);
                return saved;
            }
        }
    }

    /// <summary>
    /// Moves the archive folder on the same NTFS volume while holding ServiceGate and SettingsGate.
    /// Persists ArchiveRoot and swaps the service bundle only after the directory move succeeds.
    /// </summary>
    internal ArchiveMoveResult MoveArchiveRoot(string destination)
    {
        lock (_serviceGate)
        {
            ThrowIfDisposed();
            lock (_settingsGate)
            {
                var currentRoot = ResolveEffectiveArchiveRoot(Settings.Current);
                if (IsServicePoolBusyLocked() || _renderSessions.HasActiveSession)
                {
                    return new ArchiveMoveResult(
                        Ok: false,
                        Source: currentRoot,
                        Destination: destination,
                        CrossVolume: false,
                        Message: "Before moving the archive, let scans, renders, syncs and vaulting finish, and close CS2.",
                        CommandHint: null);
                }

                var liveCsgo = SteamEnvironment.FindCsgoDir(SteamEnvironment.FindSteamPath(), Settings.Current.CsgoDirOverride);
                var moveResult = ArchiveHealthService.MoveArchiveSameVolume(
                    currentRoot,
                    destination,
                    isCs2Running: SteamEnvironment.IsCs2Running,
                    hasActiveJobs: false,
                    liveCsgoDir: liveCsgo);
                if (!moveResult.Ok)
                    return moveResult;

                bool dbRewritten = false;
                try
                {
                    Ledger.RewritePathPrefix(moveResult.Source, moveResult.Destination);
                    dbRewritten = true;

                    var next = Settings.Current.Clone();
                    next.ArchiveRoot = moveResult.Destination;
                    for (int i = 0; i < next.ExtraArchivedBuilds.Count; i++)
                    {
                        var rewritten = MatchLedgerStore.TryRewritePathPrefix(
                            next.ExtraArchivedBuilds[i],
                            moveResult.Source,
                            moveResult.Destination);
                        if (rewritten != null)
                            next.ExtraArchivedBuilds[i] = rewritten;
                    }
                    Settings.Save(next);
                }
                catch (Exception ex)
                {
                    var rollbackErrors = new List<string>();
                    if (dbRewritten)
                    {
                        try
                        {
                            Ledger.RewritePathPrefix(moveResult.Destination, moveResult.Source);
                        }
                        catch (Exception dbEx)
                        {
                            rollbackErrors.Add($"couldn't undo the database change: {dbEx.Message}");
                        }
                    }

                    try
                    {
                        Directory.Move(moveResult.Destination, moveResult.Source);
                    }
                    catch (Exception dirEx)
                    {
                        rollbackErrors.Add($"couldn't move the folder back ({moveResult.Destination} -> {moveResult.Source}): {dirEx.Message}");
                    }

                    var message = rollbackErrors.Count == 0
                        ? $"Couldn't save the new location, so the archive was moved back: {ex.Message}"
                        : $"Archive move failed ({ex.Message}) and couldn't be fully undone ({string.Join("; ", rollbackErrors)}). Folder may remain at '{moveResult.Destination}'.";
                    AppLog.Error(message, ex);
                    return new ArchiveMoveResult(
                        Ok: false,
                        Source: moveResult.Source,
                        Destination: moveResult.Destination,
                        CrossVolume: false,
                        Message: message,
                        CommandHint: null);
                }

                SettingsSaved?.Invoke();
                ReplaceBundleLocked(moveResult.Destination);
                return moveResult;
            }
        }
    }

    /// <summary>
    /// Persists settings while the caller holds SettingsGate. Used by atomic multi-store
    /// transactions such as Steam auth + proxy. Invalidates environment-derived scan state.
    /// </summary>
    internal AppSettings SaveSettingsLocked(AppSettings next)
    {
        var saved = Settings.Save(next);
        SettingsSaved?.Invoke();
        return saved;
    }

    internal AppSettings ResetSettings(Func<string?, string?> validateProxy)
    {
        lock (_serviceGate)
        {
            ThrowIfDisposed();
            lock (_settingsGate)
            {
                // Reset preserves every path, so it cannot swap the service bundle.
                validateProxy(Settings.Current.ProxyUrl);
                var reset = Settings.Reset(preservePaths: true);
                _onOutputDirChanged(reset.OutputDir);
                return reset;
            }
        }
    }

    internal void SaveWindowBounds(int left, int top, int width, int height)
    {
        // UI-thread WM_CLOSE path: never validates ProxyUrl and never enters a service.
        lock (_settingsGate)
        {
            var next = Settings.Current.Clone();
            next.WindowLeft = left;
            next.WindowTop = top;
            next.WindowWidth = width;
            next.WindowHeight = height;
            Settings.Save(next);
        }
    }

    /// <summary>Replaces the current bundle. Caller must hold ServiceGate.</summary>
    private void ReplaceBundleLocked(string archiveRoot)
    {
        var previous = _svc;
        _svc = CreateServicesBundle(archiveRoot);
        // SaveSettings' busy check guarantees no operation is in flight, and DisposeWorkerState
        // no-ops in the rare wind-down race, so the old bundle's cancellation sources are
        // released here instead of leaking to GC finalization. The fetcher disposes its own
        // source when its worker retires, so it needs no explicit call.
        previous.Queue.DisposeWorkerState();
        previous.Guided.DisposeWorkerState();
        BundleChanged?.Invoke();
    }

    private ServicesBundle CreateServicesBundle(string archiveRoot)
    {
        var pool = new CasPoolManager(archiveRoot, Ledger);
        var vault = new DemoVaultService(archiveRoot, Ledger);
        var guided = new GuidedSnapshotManager(pool);
        var router = new ProtocolRouter(pool, Blueprints);
        var triage = new DemoTriageService(Analyzer, Ledger, archiveRoot);
        var fetcher = new MatchFetcherService(Steam, Secrets, Ledger, triage);
        fetcher.NotableHighlightFound += outcome =>
        {
            var best = outcome.Gate.BestHighlight;
            if (best != null)
                _notify("ClipSharp: new highlight", $"{best.MapDisplay} R{best.Round} {best.Label} ({best.PlayerName}) ready to render.");
        };

        var recorder = new ClipRecorderService(Dependencies, Ledger, router, pool.DemosDir, _renderSessions, vault);
        var queue = new RenderQueueService(recorder);
        queue.BatchFinished += snap =>
        {
            int ok = snap.Jobs.Count(j => j.Status == "done");
            int err = snap.Jobs.Count(j => j.Status == "failed");
            _notify("ClipSharp: render finished", err > 0 ? $"{ok} done, {err} failed." : $"{ok} clip(s) saved.");
            RenderBatchFinished?.Invoke(snap);
        };

        return new ServicesBundle(pool, vault, guided, router, triage, fetcher, recorder, queue);
    }

    /// <summary>
    /// Tests the graphics card and, once per new installation, picks matching video settings. The test
    /// needs FFmpeg, so a first run without it leaves a marker and Setup calls this again after installing.
    /// </summary>
    internal void TuneHardware(bool firstRun = false)
    {
        try
        {
            var ff = Dependencies.FindFfmpeg();
            if (string.IsNullOrEmpty(ff))
            {
                if (!firstRun) return;
                lock (_settingsGate)
                {
                    var next = Settings.Current.Clone();
                    next.HardwareTuningPending = true;
                    Settings.Save(next);
                }
                return;
            }
            var enc = HardwareEncoderProbe.Detect(ff, allowGpu: true);
            _hardware = HardwareAutoTuner.Detect(enc.IsHardware, enc.Label);
            AppLog.Info($"Hardware auto-tune complete: {_hardware.Summary}");
            lock (_settingsGate)
            {
                if (!firstRun && !Settings.Current.HardwareTuningPending) return;
                var tuned = HardwareAutoTuner.ApplyFirstRunDefaults(Settings.Current, _hardware);
                tuned.HardwareTuningPending = false;
                Settings.Save(tuned);
                AppLog.Info("Applied first-run hardware defaults.");
            }
        }
        catch (Exception ex) { AppLog.Warn($"Hardware auto-tune skipped: {ex.Message}"); }
    }

    private async Task RunStartupAsync(ServicesBundle svc, CancellationToken ct)
    {
        if (ct.IsCancellationRequested) return;
        TuneHardware(firstRun: Settings.IsFirstRun);

        if (ct.IsCancellationRequested) return;
        try { AppLog.CleanupOrphanedTempFiles(svc.Pool.StagingDir); }
        catch (Exception ex) { AppLog.Warn($"Startup temp cleanup skipped: {ex.Message}"); }
        try
        {
            var (gcFiles, gcBytes) = svc.Pool.GarbageCollectPool();
            if (gcFiles > 0)
                AppLog.Info($"Startup Pool GC removed {gcFiles} orphan blob(s) ({gcBytes / 1e6:0.1} MB).");
        }
        catch (Exception ex) { AppLog.Warn($"Startup Pool GC skipped: {ex.Message}"); }
        if (ct.IsCancellationRequested) return;
        try
        {
            if (Settings.Current.AutoSnapshotLive)
            {
                var steamPath = SteamEnvironment.FindSteamPath();
                var liveCsgo = SteamEnvironment.FindCsgoDir(steamPath, Settings.Current.CsgoDirOverride);
                var appState = SteamEnvironment.ReadSteamAppState(liveCsgo, steamPath);
                var proto = SteamEnvironment.PatchVersionToProtocol(SteamEnvironment.ReadPatchVersion(liveCsgo));
                if (!string.IsNullOrEmpty(liveCsgo) && proto.HasValue && appState.IsKnown &&
                    !appState.Updating && string.IsNullOrEmpty(appState.BetaKey))
                {
                    StartReservedOperation(svc,
                        () => svc.Pool.TrySnapshotLiveCs2(liveCsgo, proto.Value, ct: ct),
                        () => Task.CompletedTask);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
        catch (Exception ex) { AppLog.Warn($"Auto-snapshot skipped: {ex.Message}"); }

        if (ct.IsCancellationRequested) return;
        try
        {
            if (!string.IsNullOrWhiteSpace(Settings.Current.BlueprintRemoteBaseUrl))
                await Blueprints.RefreshFromRemoteAsync(Settings.Current.BlueprintRemoteBaseUrl, svc.Pool.ArchiveRoot, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex) { AppLog.Warn($"Blueprint refresh skipped: {ex.Message}"); }
    }

    private ServiceReservation ReserveOperationLocked(ServicesBundle svc)
    {
        ThrowIfDisposed();
        svc.ActiveOperations++;
        return new ServiceReservation { Bundle = svc };
    }

    private ServiceReservation ReserveStartupLocked(ServicesBundle svc)
    {
        ThrowIfDisposed();
        svc.StartupOperations++;
        return new ServiceReservation { Bundle = svc, IsStartup = true };
    }

    private void ReleaseOperation(ServiceReservation reservation)
    {
        lock (_serviceGate)
        {
            if (reservation.Released) return;
            reservation.Released = true;
            if (reservation.IsStartup)
                reservation.Bundle.StartupOperations = Math.Max(0, reservation.Bundle.StartupOperations - 1);
            else
                reservation.Bundle.ActiveOperations = Math.Max(0, reservation.Bundle.ActiveOperations - 1);
        }
    }

    private async Task ReleaseWhenCompleteAsync(ServiceReservation reservation, Task completion)
    {
        try { await completion.ConfigureAwait(false); }
        catch { /* the service records its own status/error */ }
        finally { ReleaseOperation(reservation); }
    }

    private void TrackOperation(ServiceReservation reservation, Task completion)
    {
        _ = ReleaseWhenCompleteAsync(reservation, completion);
    }

    internal bool StartReservedOperation(ServicesBundle svc, Action start, Func<Task> completion)
    {
        ServiceReservation reservation;
        lock (_serviceGate)
        {
            ThrowIfDisposed();
            // Resolution and settings reads happen outside the gate. Never start an old
            // bundle after a root swap.
            if (!ReferenceEquals(svc, _svc)) return false;
            if (svc.ActiveOperations != 0)
                throw new InvalidOperationException("A render, sync or download is already running. Try again when it's done.");
            reservation = ReserveOperationLocked(svc);
        }

        // Completion callbacks take service locks and then release reservations through the
        // registry gate, so never hold that gate while entering a service.
        try
        {
            start();
            TrackOperation(reservation, completion());
            return true;
        }
        catch
        {
            ReleaseOperation(reservation);
            throw;
        }
    }

    internal T WithReservedOperation<T>(Func<ServicesBundle, T> action)
    {
        while (true)
        {
            var svc = CurrentBundle;
            var result = default(T)!;
            if (!StartReservedOperation(svc, () => result = action(svc), () => Task.CompletedTask))
                continue;
            return result;
        }
    }

    /// <summary>
    /// Runs an asynchronous user operation while holding the same archive-root reservation as
    /// rendering. The returned task is awaited by the caller; the registry separately observes
    /// it so the reservation is released on every success, failure, or cancellation path.
    /// </summary>
    internal async Task<T> WithReservedOperationAsync<T>(Func<ServicesBundle, Task<T>> action)
    {
        while (true)
        {
            var svc = CurrentBundle;
            Task<T>? operation = null;
            if (!StartReservedOperation(svc, () => operation = action(svc), () => operation!))
                continue;
            return await operation!.ConfigureAwait(false);
        }
    }

    /// <summary>Caller must hold ServiceGate.</summary>
    private bool IsServicePoolBusyLocked()
    {
        var svc = _svc;
        bool workerActive = false;
        foreach (var worker in _workers)
            workerActive |= worker.IsActive;
        return workerActive || svc.ActiveOperations > 0 ||
               svc.Queue.IsRunning || svc.Fetcher.CurrentStatus.Running || svc.Guided.CurrentStatus.Running;
    }

    internal Task DisposeAsync()
    {
        lock (_serviceGate)
        {
            if (_disposeTask != null) return _disposeTask;
            _disposed = true;
            var svc = _svc;
            var workers = _workers.ToArray();
            // Cancellation and its callbacks must run outside ServiceGate.
            _disposeTask = Task.Run(() => DisposeCoreAsync(svc, workers));
            return _disposeTask;
        }
    }

    private async Task DisposeCoreAsync(ServicesBundle svc, IAppWorker[] workers)
    {
        try { _startupCts?.Cancel(); } catch { }

        var pending = new List<Task>();
        foreach (var worker in workers)
        {
            try { pending.Add(worker.ShutdownAsync()); }
            catch (Exception ex) { AppLog.Warn($"Worker shutdown failed: {ex.Message}"); }
        }
        pending.Add(svc.Queue.CancelAsync());
        pending.Add(svc.Fetcher.CancelAsync());
        pending.Add(svc.Guided.CancelAsync());
        if (_startupTask != null) pending.Add(_startupTask);

        try { await Task.WhenAll(pending).ConfigureAwait(false); }
        catch (Exception ex) { AppLog.Warn($"One or more workers did not shut down cleanly: {ex.Message}"); }

        // Close any persistent render session only after the queue has unwound, so a
        // mid-take monitor loop is never pulled out from under a live capture.
        try
        {
            try
            {
                var batch = svc.Queue.Completion;
                await Task.WhenAny(batch, Task.Delay(TimeSpan.FromSeconds(20))).ConfigureAwait(false);
            }
            catch { }
            try { await _renderSessions.CloseAsync("app shutdown", msg => AppLog.Warn(msg)).ConfigureAwait(false); }
            catch (Exception ex) { AppLog.Warn($"Render session close failed: {ex.Message}"); }
        }
        finally
        {
            try { Steam.Dispose(); } catch (Exception ex) { AppLog.Warn($"Steam disposal failed: {ex.Message}"); }
            try { Ledger.Dispose(); } catch (Exception ex) { AppLog.Warn($"Ledger disposal failed: {ex.Message}"); }
            _startupCts?.Dispose();
            _startupCts = null;
        }
    }

    public void Dispose() => DisposeAsync().GetAwaiter().GetResult();
}
