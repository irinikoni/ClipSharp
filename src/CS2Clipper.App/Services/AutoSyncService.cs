using CS2Clipper.Core.Diagnostics;
using CS2Clipper.Core.Win32;

namespace CS2Clipper.App;

/// <summary>
/// Periodically crawls for new Valve MM demos while the app (or headless --background daemon)
/// is running, triggers an immediate sync shortly after foreign CS2 exits, and opportunistically
/// snapshots live CS2 updates while idle. Always yields to active renders, manual syncs, and
/// archive acquisitions through StartReservedOperation.
/// </summary>
internal sealed class AutoSyncService : IAppWorker
{
    private readonly AppServiceRegistry _registry;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _loop;
    private volatile bool _pendingGsiSync;

    public bool IsActive => false; // Sleeping timer must never block archive-root swaps.

    internal AutoSyncService(AppServiceRegistry registry)
    {
        _registry = registry;
        _registry.RegisterWorker(this);
    }

    internal void Start()
    {
        lock (_gate)
        {
            if (_loop != null) return;
            _cts = new CancellationTokenSource();
            var ct = _cts.Token;
            _loop = Task.Run(() => RunLoopAsync(ct));
        }
    }

    internal void TriggerNow()
    {
        _ = Task.Run(() => TryRunSync("tray sync"));
    }

    internal void NotifyGsiMatchEnded(string mapName)
    {
        _pendingGsiSync = true;
        if (IsForeignCs2Running())
        {
            AppLog.Info($"GSI queued sync for match end on {mapName}; will run once CS2 exits.");
            return;
        }
        _ = Task.Run(async () =>
        {
            var ct = _cts?.Token ?? CancellationToken.None;
            try { await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false); }
            catch (OperationCanceledException) { return; }
            if (TryRunSync($"GSI match end ({mapName})"))
                _pendingGsiSync = false;
        });
    }

    private async Task RunLoopAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { return; }

        bool wasCs2Running = IsForeignCs2Running();
        var lastAttemptUtc = DateTimeOffset.MinValue;
        var nextRetryUtc = DateTimeOffset.MinValue;

        if (_registry.CurrentSettings.AutoSyncEnabled && !wasCs2Running)
        {
            if (TryRunSync("startup"))
                lastAttemptUtc = DateTimeOffset.UtcNow;
            else
                nextRetryUtc = DateTimeOffset.UtcNow.AddMinutes(2);
        }

        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30));
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
                    break;
            }
            catch (OperationCanceledException) { break; }

            try
            {
                var settings = _registry.CurrentSettings;
                bool cs2Running = IsForeignCs2Running();
                bool cs2JustExited = wasCs2Running && !cs2Running;
                wasCs2Running = cs2Running;

                if (!cs2Running && settings.AutoSnapshotLive)
                    TrySnapshotLiveIfUpdated(ct);

                if (!settings.AutoSyncEnabled) continue;

                var now = DateTimeOffset.UtcNow;
                int intervalMin = Math.Clamp(settings.AutoSyncIntervalMinutes, 5, 240);
                bool intervalDue = (now - lastAttemptUtc) >= TimeSpan.FromMinutes(intervalMin) && now >= nextRetryUtc;

                if (cs2JustExited)
                {
                    var reason = _pendingGsiSync ? "GSI match end + CS2 exit" : "CS2 exit";
                    if (TryRunSync(reason))
                    {
                        lastAttemptUtc = now;
                        _pendingGsiSync = false;
                    }
                    else
                        nextRetryUtc = now.AddMinutes(2);
                }
                else if ((_pendingGsiSync || intervalDue) && !cs2Running && now >= nextRetryUtc)
                {
                    var reason = _pendingGsiSync ? "GSI match end" : "interval";
                    if (TryRunSync(reason))
                    {
                        lastAttemptUtc = now;
                        _pendingGsiSync = false;
                    }
                    else
                        nextRetryUtc = now.AddMinutes(2);
                }
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex)
            {
                AppLog.Warn($"Auto-sync tick skipped: {ex.Message}");
            }
        }
    }

    private void TrySnapshotLiveIfUpdated(CancellationToken ct)
    {
        try
        {
            var steamPath = SteamEnvironment.FindSteamPath();
            var liveCsgo = SteamEnvironment.FindCsgoDir(steamPath, _registry.CurrentSettings.CsgoDirOverride);
            if (string.IsNullOrEmpty(liveCsgo)) return;
            var appState = SteamEnvironment.ReadSteamAppState(liveCsgo, steamPath);
            if (!appState.IsKnown || appState.Updating || !string.IsNullOrEmpty(appState.BetaKey)) return;
            var proto = SteamEnvironment.PatchVersionToProtocol(SteamEnvironment.ReadPatchVersion(liveCsgo));
            if (!proto.HasValue) return;

            var svc = _registry.CurrentBundle;
            if (svc.Pool.HasCompleteSnapshot(proto.Value, $"live_{proto.Value}")) return;
            if (svc.Queue.IsRunning || svc.Fetcher.CurrentStatus.Running || svc.Guided.CurrentStatus.Running) return;

            _registry.StartReservedOperation(svc,
                () => svc.Pool.TrySnapshotLiveCs2(liveCsgo, proto.Value, ct: ct),
                () => Task.CompletedTask);
        }
        catch (OperationCanceledException) { }
        catch (ObjectDisposedException) { }
        catch (InvalidOperationException) { }
        catch (Exception ex)
        {
            AppLog.Warn($"In-tray auto-snapshot skipped: {ex.Message}");
        }
    }

    private bool TryRunSync(string reason)
    {
        try
        {
            var settings = _registry.CurrentSettings;
            var sec = _registry.Secrets.Load();
            if (string.IsNullOrWhiteSpace(sec.MatchAuthCode)) return false;
            if (string.IsNullOrWhiteSpace(settings.ProxyUrl) && string.IsNullOrWhiteSpace(sec.SteamWebApiKey)) return false;
            if (!_registry.Steam.IsLoggedOn && string.IsNullOrWhiteSpace(sec.SteamRefreshToken)) return false;
            if (IsForeignCs2Running()) return false;

            var steamPath = SteamEnvironment.FindSteamPath();
            var activeSid = _registry.Steam.SteamId64 is > 0
                ? _registry.Steam.SteamId64.Value
                : SteamEnvironment.DetectSteamAccounts(steamPath).FirstOrDefault()?.SteamId64 ?? 0;
            if (activeSid == 0) return false;

            // Background sync requires an established crawl seed (never prompts or clips clipboard).
            if (string.IsNullOrWhiteSpace(_registry.Ledger.GetLastShareCode(activeSid))) return false;

            var svc = _registry.CurrentBundle;
            if (svc.Fetcher.CurrentStatus.Running || svc.Fetcher.ActiveSync is { IsCompleted: false }) return false;

            bool started = _registry.StartReservedOperation(svc, () =>
            {
                AppLog.Info($"Auto-sync started ({reason}).");
                svc.Fetcher.StartSync(activeSid, null, settings, svc.Pool.StagingDir);
            }, () => svc.Fetcher.ActiveSync ?? Task.CompletedTask);
            if (!started) AppLog.Info($"Auto-sync deferred ({reason}): bundle swapped.");
            return started;
        }
        catch (ObjectDisposedException) { return false; }
        catch (InvalidOperationException)
        {
            // Expected when a render, manual sync, or archive acquisition already holds the reservation.
            return false;
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Auto-sync ({reason}) skipped: {ex.Message}");
            return false;
        }
    }

    private bool IsForeignCs2Running()
    {
        try
        {
            var ownPid = _registry.RenderSessions.ProcessId;
            foreach (var pid in SteamEnvironment.GetCs2ProcessIds())
            {
                if (!ownPid.HasValue || pid != ownPid.Value)
                    return true;
            }
            return false;
        }
        catch { return false; }
    }

    public async Task ShutdownAsync()
    {
        Task? loop;
        lock (_gate)
        {
            try { _cts?.Cancel(); } catch { }
            loop = _loop;
        }
        if (loop != null)
        {
            try { await Task.WhenAny(loop, Task.Delay(TimeSpan.FromSeconds(10))).ConfigureAwait(false); }
            catch { }
        }
        lock (_gate)
        {
            _cts?.Dispose();
            _cts = null;
            _loop = null;
        }
    }
}
