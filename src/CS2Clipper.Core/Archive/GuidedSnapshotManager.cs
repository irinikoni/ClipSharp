using System.Diagnostics;
using CS2Clipper.Core.Win32;

namespace CS2Clipper.Core.Archive;

/// <summary>
/// Coordinates checkpoint acquisition into anchors\branch_&lt;name&gt;\.
/// Guided mode watches appmanifest_730.acf while the user selects a Steam beta; automatic mode
/// (in GuidedSnapshotManager.Automatic.cs) prepares a confirmed nearest-pack depot delta.
/// Both publish verified snapshots and share cancellation, status, and worker lifetime.
/// </summary>
public sealed partial class GuidedSnapshotManager
{
    private readonly CasPoolManager _pool;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _workerTask;
    private volatile bool _skipRequested;
    private GuidedSnapshotStatus _status = new(false, "idle", "", 0, 0, "Idle", null);

    public GuidedSnapshotStatus CurrentStatus
    {
        get { lock (_gate) return _status; }
    }

    public Task Completion
    {
        get { lock (_gate) return _workerTask ?? Task.CompletedTask; }
    }

    public GuidedSnapshotManager(CasPoolManager pool)
    {
        _pool = pool;
    }

    public void Skip()
    {
        if (CurrentStatus.Mode == "automatic") Cancel();
        else _skipRequested = true;
    }

    public void Cancel()
    {
        CancellationTokenSource? cts;
        TaskCompletionSource<bool>? confirmation;
        lock (_gate)
        {
            cts = _cts;
            confirmation = _autoConfirmation;
        }
        try { cts?.Cancel(); } catch { }
        confirmation?.TrySetCanceled();
    }

    public async Task CancelAsync()
    {
        Task? worker;
        CancellationTokenSource? cts;
        TaskCompletionSource<bool>? confirmation;
        lock (_gate)
        {
            cts = _cts;
            worker = _workerTask;
            confirmation = _autoConfirmation;
        }
        try { cts?.Cancel(); } catch { }
        confirmation?.TrySetCanceled();
        if (worker == null || worker.IsCompleted || Task.CurrentId == worker.Id) return;
        try { await worker.ConfigureAwait(false); } catch { }
    }

    /// <summary>
    /// Releases the worker cancellation source once the guided snapshot is fully quiescent.
    /// Called by the app composition root when the archive-root service bundle is swapped; a
    /// no-op while the worker is still finishing so an in-flight path never observes a
    /// disposed source.
    /// </summary>
    public void DisposeWorkerState()
    {
        lock (_gate)
        {
            if (_workerTask is { IsCompleted: false }) return;
            _cts?.Dispose();
            _cts = null;
        }
    }

    public void Start(string branchName, int targetProtocol, string? csgoDirOverride)
    {
        if (string.IsNullOrWhiteSpace(branchName))
            throw new ArgumentException("A Steam beta branch name is required.", nameof(branchName));
        CancellationToken ct;
        lock (_gate)
        {
            if (_status.Running || _workerTask is { IsCompleted: false })
                throw new InvalidOperationException("A snapshot acquisition is already running.");
            _cts?.Dispose();
            _cts = new CancellationTokenSource();
            ct = _cts.Token;
            _skipRequested = false;
            ResetAutomaticStateLocked();
            _status = new GuidedSnapshotStatus(true, "waiting_steam", branchName, targetProtocol, 0,
                $"Opening CS2 Properties — select Betas → '{branchName}' to begin download.", null);
        var worker = Task.Run(async () =>
        {
            try
            {
                try
                {
                    Process.Start(new ProcessStartInfo("steam://gameproperties/730") { UseShellExecute = true });
                }
                catch { }

                var steamPath = SteamEnvironment.FindSteamPath();
                var liveCsgo = SteamEnvironment.FindCsgoDir(steamPath, csgoDirOverride)
                               ?? throw new InvalidOperationException("Live CS2 folder not found.");

                // Phase 1: Wait until Steam finishes installing the selected Beta branch.
                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    if (_skipRequested)
                    {
                        SetStatus(false, "cancelled", branchName, targetProtocol, 0, "Skipped.", null);
                        return;
                    }

                    var st = SteamEnvironment.ReadSteamAppState(liveCsgo, steamPath);
                    if (!st.IsKnown)
                    {
                        SetStatus(true, "waiting_steam", branchName, targetProtocol, 0,
                            "Waiting for Steam's app manifest to become readable so the download state can be verified.", null);
                        await Task.Delay(1500, ct);
                        continue;
                    }
                    bool betaMatches = !string.IsNullOrEmpty(st.BetaKey) &&
                                       string.Equals(st.BetaKey, branchName, StringComparison.OrdinalIgnoreCase);
                    bool publicMatches = branchName.Equals("public", StringComparison.OrdinalIgnoreCase) &&
                                         string.IsNullOrEmpty(st.BetaKey);
                    bool branchMatch = betaMatches ||
                                       (targetProtocol > 0 && st.Protocol == targetProtocol && (!string.IsNullOrEmpty(st.BetaKey) || publicMatches));

                    if (branchMatch && !st.Updating && st.StateFlags == 4)
                        break;

                    if (branchMatch && st.Updating)
                    {
                        int pct = (int)Math.Clamp(st.ProgressPct, 0, 99);
                        SetStatus(true, "waiting_steam", branchName, targetProtocol, pct,
                            $"Steam downloading CS2 {branchName}... {st.ProgressPct:0.0}%", null);
                    }
                    else
                    {
                        SetStatus(true, "waiting_steam", branchName, targetProtocol, 0,
                            $"Waiting for Steam: CS2 → Properties → Betas → '{branchName}'", null);
                    }

                    await Task.Delay(1500, ct);
                }

                // Phase 2: Snapshot into CAS/anchor folder with 0-byte NTFS hardlinks.
                SetStatus(true, "snapshotting", branchName, targetProtocol, 90,
                    $"Creating 0-byte NTFS hardlink snapshot for CS2 {branchName}...", null);

                int proto = targetProtocol > 0
                    ? targetProtocol
                    : SteamEnvironment.PatchVersionToProtocol(SteamEnvironment.ReadPatchVersion(liveCsgo)) ?? 0;

                var snapshotFolder = $"branch_{branchName}";
                bool created = _pool.TrySnapshotLiveCs2(liveCsgo, proto, minFreeFraction: 0.05, customFolderName: snapshotFolder);
                if (!_pool.HasCompleteSnapshot(proto, snapshotFolder))
                    throw new InvalidOperationException(
                        $"CS2 {branchName} did not produce a complete snapshot. Check the existing snapshot folder and ensure at least 5% free drive space, then try again.");
                _skipRequested = false;

                // Phase 3: Prompt user to switch Betas back to None before matchmaking.
                SetStatus(true, "waiting_restore", branchName, proto, 95,
                    created
                        ? $"Snapshot saved for {branchName}! Switch Betas back to 'None' in Steam (or click Done)."
                        : $"Existing snapshot for {branchName} was verified. Switch Betas back to 'None' in Steam (or click Done).",
                    null);

                while (true)
                {
                    ct.ThrowIfCancellationRequested();
                    var st = SteamEnvironment.ReadSteamAppState(liveCsgo, steamPath);
                    if (!st.IsKnown)
                    {
                        SetStatus(true, "waiting_restore", branchName, proto, 95,
                            "Steam's app manifest is unavailable. The render will resume when the restore state can be verified.", null);
                        await Task.Delay(1500, ct);
                        continue;
                    }
                    // Done/Skip may bypass the beta-selection prompt, but never bypass an
                    // active Steam write. Automatic render resume must wait for stable files.
                    if (ShouldFinishRestoreWait(st, _skipRequested)) break;
                    if (_skipRequested)
                        SetStatus(true, "waiting_restore", branchName, proto, 95,
                            "Steam is not ready yet. The render will resume when CS2 finishes updating and reaches a ready state.", null);
                    await Task.Delay(1500, ct);
                }

                SetStatus(false, "done", branchName, proto, 100,
                    $"CS2 {branchName} archived and ready!", null);
            }
            catch (OperationCanceledException)
            {
                SetStatus(false, "cancelled", branchName, targetProtocol, 0, "Cancelled.", null);
            }
            catch (Exception ex)
            {
                SetStatus(false, "error", branchName, targetProtocol, 0, ex.Message, ex.Message);
            }
        });
            _workerTask = worker;
        }
    }

    private static bool ShouldFinishRestoreWait(SteamAppState state, bool skipRequested) =>
        state.IsKnown &&
        ((string.IsNullOrEmpty(state.BetaKey) && !state.Updating && state.StateFlags == 4) ||
         (skipRequested && state.StateFlags == 4 && !state.Updating));

    private void SetStatus(bool running, string phase, string branch, int proto, int pct, string msg, string? err)
    {
        lock (_gate) _status = new GuidedSnapshotStatus(running, phase, branch, proto, pct, msg, err);
    }
}
