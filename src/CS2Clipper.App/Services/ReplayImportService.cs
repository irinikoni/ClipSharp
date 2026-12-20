using CS2Clipper.Core.Demos;
using CS2Clipper.Core.Diagnostics;
using CS2Clipper.Core.Win32;

namespace CS2Clipper.App;

/// <summary>
/// Watches CS2's <c>game/csgo/replays</c> folder and moves every finished demo into the archive
/// (<c>demos/&lt;protocol&gt;/</c>) as soon as CS2 releases it, then queues a scan. The archive is the
/// only folder the app reads demos from. A 10 s sweep backs up the watcher (missed events, files
/// still locked by a download or by CS2 playing them).
/// </summary>
internal sealed class ReplayImportService : IAppWorker
{
    private readonly AppServiceRegistry _registry;
    private readonly ScanService _scan;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _sweepLock = new(1, 1);
    private FileSystemWatcher? _watcher;
    private string? _watchedDir;
    private Timer? _sweepTimer;
    private Timer? _debounce;
    private volatile bool _importing;
    private bool _stopped;

    public bool IsActive => _importing;

    internal ReplayImportService(AppServiceRegistry registry, ScanService scan)
    {
        _registry = registry;
        _scan = scan;
        _registry.RegisterWorker(this);
        _registry.SettingsSaved += () => { lock (_gate) if (!_stopped) RebuildWatcher(); };
    }

    internal void Start()
    {
        lock (_gate)
        {
            if (_stopped || _sweepTimer != null) return;
            RebuildWatcher();
            _sweepTimer = new Timer(_ => _ = SweepAsync(), null, TimeSpan.Zero, TimeSpan.FromSeconds(10));
        }
    }

    private static string? ResolveReplaysDir(AppServiceRegistry registry)
    {
        var csgo = SteamEnvironment.FindCsgoDir(SteamEnvironment.FindSteamPath(), registry.CurrentSettings.CsgoDirOverride);
        return string.IsNullOrEmpty(csgo) ? null : Path.Combine(csgo, "replays");
    }

    private void RebuildWatcher()
    {
        var dir = ResolveReplaysDir(_registry);
        if (string.Equals(dir, _watchedDir, StringComparison.OrdinalIgnoreCase) && _watcher != null) return;
        _watcher?.Dispose();
        _watcher = null;
        _watchedDir = dir;
        if (dir == null || !Directory.Exists(dir)) return;
        try
        {
            var w = new FileSystemWatcher(dir, "*.dem")
            {
                NotifyFilter = NotifyFilters.FileName | NotifyFilters.Size | NotifyFilters.LastWrite,
                IncludeSubdirectories = false,
            };
            w.Created += (_, _) => Poke();
            w.Changed += (_, _) => Poke();
            w.Renamed += (_, _) => Poke();
            w.EnableRaisingEvents = true;
            _watcher = w;
            AppLog.Info($"Replay import watching {dir}");
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Replay watcher unavailable for {dir}: {ex.Message}; relying on the periodic sweep.");
        }
    }

    // Coalesce bursts of watcher events (a download fires many Changed events) into one sweep
    // shortly after the last write.
    private void Poke()
    {
        lock (_gate)
        {
            if (_stopped) return;
            _debounce ??= new Timer(_ => _ = SweepAsync(), null, Timeout.Infinite, Timeout.Infinite);
            _debounce.Change(TimeSpan.FromSeconds(2), Timeout.InfiniteTimeSpan);
        }
    }

    private async Task SweepAsync()
    {
        if (!await _sweepLock.WaitAsync(0).ConfigureAwait(false)) return;
        try
        {
            var dir = ResolveReplaysDir(_registry);
            if (dir == null || !Directory.Exists(dir)) return;
            var demosDir = _registry.CurrentBundle.Pool.DemosDir;
            int imported = 0;
            foreach (var f in Directory.EnumerateFiles(dir, "*.dem", SearchOption.TopDirectoryOnly).ToList())
            {
                if (_stopped) break;
                // Renders copy archive demos into replays as _clip_tmp_*.dem for CS2 to play;
                // those belong to the renderer and must never be imported or moved.
                if (!ArchiveDemoImporter.IsImportCandidate(f) || !ArchiveDemoImporter.IsReady(f)) continue;
                _importing = true;
                try
                {
                    var dest = ArchiveDemoImporter.Import(f, demosDir, move: true);
                    imported++;
                    AppLog.Info($"Imported replay {Path.GetFileName(f)} -> {dest}");
                }
                catch (Exception ex)
                {
                    AppLog.Warn($"Replay import failed for {f}: {ex.Message}");
                }
            }
            if (imported > 0)
                _scan.StartScan(default);
        }
        catch (Exception ex)
        {
            AppLog.Warn($"Replay import sweep skipped: {ex.Message}");
        }
        finally
        {
            _importing = false;
            _sweepLock.Release();
        }
    }

    public async Task ShutdownAsync()
    {
        lock (_gate)
        {
            _stopped = true;
            _watcher?.Dispose();
            _watcher = null;
            _sweepTimer?.Dispose();
            _debounce?.Dispose();
        }
        // Let an in-flight move finish so no demo is left half-transferred.
        if (await _sweepLock.WaitAsync(TimeSpan.FromSeconds(30)).ConfigureAwait(false))
            _sweepLock.Release();
    }
}
