using System.Diagnostics;
using System.Text.Json.Serialization;
using ClipSharp.Core.Config;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Win32;

namespace ClipSharp.Core.Recording;

public sealed class RenderJobStatus
{
    [JsonPropertyName("id")] public string Id { get; set; } = "";
    [JsonPropertyName("label")] public string Label { get; set; } = "";
    [JsonPropertyName("status")] public string Status { get; set; } = "pending";
    [JsonPropertyName("filename")] public string? Filename { get; set; }
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("elapsed_s")] public int ElapsedS { get; set; }
}

public sealed class RenderQueueSnapshot
{
    [JsonPropertyName("running")] public bool Running { get; set; }
    [JsonPropertyName("current_index")] public int CurrentIndex { get; set; }
    [JsonPropertyName("total_jobs")] public int TotalJobs { get; set; }
    [JsonPropertyName("current_label")] public string CurrentLabel { get; set; } = "";
    [JsonPropertyName("status_line")] public string StatusLine { get; set; } = "";
    [JsonPropertyName("error")] public string? Error { get; set; }
    [JsonPropertyName("jobs")] public List<RenderJobStatus> Jobs { get; set; } = [];
    [JsonPropertyName("logs")] public List<string> Logs { get; set; } = [];
    [JsonPropertyName("session_open")] public bool SessionOpen { get; set; }
    [JsonPropertyName("session_demo")] public string? SessionDemo { get; set; }
    [JsonPropertyName("session_pid")] public int? SessionPid { get; set; }
}

public sealed class RenderQueueService
{
    private sealed class MatchRenderState
    {
        public required HighlightItem Highlight { get; init; }
        public int Remaining { get; set; }
        public bool Failed { get; set; }
        public bool SkipMatchFinalization { get; set; }
    }

    private readonly ClipRecorderService _recorder;
    private readonly object _gate = new();
    private readonly AsyncLocal<bool> _batchContext = new();
    private CancellationTokenSource? _cts;
    private Task? _batchTask;
    private RenderQueueSnapshot _snap = new();
    private List<RenderRequestItem> _lastFailedItems = [];

    public event Action<RenderQueueSnapshot>? BatchFinished;

    public RenderQueueService(ClipRecorderService recorder)
    {
        _recorder = recorder;
    }

    public bool IsRunning
    {
        get { lock (_gate) return _snap.Running; }
    }

    public Task Completion
    {
        get { lock (_gate) return _batchTask ?? Task.CompletedTask; }
    }

    public RenderQueueSnapshot GetSnapshot()
    {
        lock (_gate)
        {
            return new RenderQueueSnapshot
            {
                Running = _snap.Running,
                CurrentIndex = _snap.CurrentIndex,
                TotalJobs = _snap.TotalJobs,
                CurrentLabel = _snap.CurrentLabel,
                StatusLine = _snap.StatusLine,
                Error = _snap.Error,
                Jobs = _snap.Jobs.Select(j => new RenderJobStatus
                {
                    Id = j.Id, Label = j.Label, Status = j.Status, Filename = j.Filename, Error = j.Error, ElapsedS = j.ElapsedS,
                }).ToList(),
                Logs = _snap.Logs.TakeLast(150).ToList(),
                SessionOpen = _recorder.HasOpenSession,
                SessionDemo = _recorder.OpenSessionDemo,
                SessionPid = _recorder.OpenSessionProcessId,
            };
        }
    }

    public void StartBatch(List<RenderRequestItem> items, AppSettings settings, EncoderInfo? cachedEncoder = null)
    {
        // #9 Batch-by-protocol ordering so archive overlays & shader caches stay warm
        var orderedItems = items
            .OrderByDescending(i => i.Highlight.NetworkProtocol ?? 0)
            .ThenBy(i => i.Highlight.DemoPath, StringComparer.OrdinalIgnoreCase)
            .ToList();
        var matchStates = new Dictionary<string, MatchRenderState>(StringComparer.OrdinalIgnoreCase);

        lock (_gate)
        {
            if (_snap.Running || _batchTask is { IsCompleted: false })
                throw new InvalidOperationException("A render is already running or finishing up.");
            _cts?.Dispose();

            _lastFailedItems = [];
            var jobs = new List<RenderJobStatus>();
            foreach (var it in orderedItems)
            {
                // Capture-changing variants run before a compatible live -> slowmo raw reuse.
                it.Variants = it.Variants
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .OrderBy(v => ReusesRawCapture(v) ? 1 : 0)
                    .ToList();

                foreach (var v in it.Variants)
                {
                    jobs.Add(new RenderJobStatus
                    {
                        Id = $"{it.Highlight.Id}_{v}",
                        Label = $"{it.Highlight.MapDisplay} R{it.Highlight.Round} {it.Highlight.Label} ({v})",
                        Status = "pending",
                    });
                }

                if (it.Variants.Count > 0)
                {
                    var key = GetMatchKey(it.Highlight);
                    if (!matchStates.TryGetValue(key, out var state))
                    {
                        state = new MatchRenderState
                        {
                            Highlight = it.Highlight,
                            SkipMatchFinalization = it.SkipMatchFinalization,
                        };
                        matchStates.Add(key, state);
                    }
                    else
                    {
                        state.SkipMatchFinalization &= it.SkipMatchFinalization;
                    }
                    state.Remaining += it.Variants.Count;
                }
            }

            _cts = new CancellationTokenSource();
            _snap = new RenderQueueSnapshot
            {
                Running = true,
                CurrentIndex = 0,
                TotalJobs = jobs.Count,
                CurrentLabel = "Starting renders...",
                StatusLine = "Preparing...",
                Jobs = jobs,
                Logs = [],
            };

            var token = _cts.Token;
            // Assign the task while holding the same lock used by Cancel so window-close
            // cancellation cannot miss a batch that is just being started.
            _batchTask = Task.Run(() => RunBatchAsync(orderedItems, settings, cachedEncoder, token, matchStates));
        }
    }

    private async Task RunBatchAsync(
        List<RenderRequestItem> items,
        AppSettings settings,
        EncoderInfo? cachedEncoder,
        CancellationToken token,
        Dictionary<string, MatchRenderState> matchStates)
    {
        _batchContext.Value = true;
        var jobIndexes = new List<List<(string Variant, int Index)>>();
        var nextJob = 0;
        foreach (var item in items)
        {
            var indexes = new List<(string Variant, int Index)>();
            foreach (var variant in item.Variants)
                indexes.Add((variant, nextJob++));
            jobIndexes.Add(indexes);
        }

        var succeededJobs = new HashSet<int>();
        var failedJobs = new HashSet<int>();
        Exception? fatalError = null;
        var cancelled = false;
        try
        {
            for (var itemIndex = 0; itemIndex < items.Count; itemIndex++)
            {
                var item = items[itemIndex];
                var itemSettings = SettingsForItem(settings, item);
                var matchKey = GetMatchKey(item.Highlight);
                // Only an unmodified live capture is a safe source for raw-reusing variants.
                bool needsRawReuse = item.Variants.Count > 1
                    && item.Variants.Any(v => v.Equals("live", StringComparison.OrdinalIgnoreCase))
                    && item.Variants.Any(ReusesRawCapture);
                string? rawCachePath = null;
                double rawCacheTrimS = 0.0;
                double? rawCacheOrigin = null;
                var sharedRawTarget = needsRawReuse
                    ? Path.Combine(Path.GetTempPath(), $"cs2clip_raw_{Guid.NewGuid():N}.mp4")
                    : null;
                try
                {
                    var itemJobs = jobIndexes[itemIndex];
                    for (var pos = 0; pos < itemJobs.Count; pos++)
                    {
                        var (v, curIdx) = itemJobs[pos];
                        // The next recording after this one: another variant of this highlight, or
                        // the next queued highlight. CS2 is closed right after capture unless it
                        // exists and needs the same CS2 version.
                        var nextRecording = pos + 1 < itemJobs.Count ? item : (itemIndex + 1 < items.Count ? items[itemIndex + 1] : null);
                        var closeAfterCapture = ShouldCloseSessionAfter(item, nextRecording);
                        var sw = Stopwatch.StartNew();
                        var succeeded = false;
                        try
                        {
                            token.ThrowIfCancellationRequested();
                            UpdateJob(curIdx, "running", null, null, 0, $"[{curIdx + 1}/{nextJob}]");

                            var useCached = ReusesRawCapture(v) && rawCachePath != null && File.Exists(rawCachePath)
                                ? rawCachePath
                                : null;
                            var keepInto = v.Equals("live", StringComparison.OrdinalIgnoreCase)
                                && useCached == null && sharedRawTarget != null && rawCachePath == null
                                ? sharedRawTarget
                                : null;
                            var res = await _recorder.CaptureAndEncodeAsync(
                                item.Highlight, v, itemSettings,
                                cachedRawPath: useCached,
                                cachedTrimS: rawCacheTrimS,
                                cachedTimelineStartTick: rawCacheOrigin,
                                keepRawIntoPath: keepInto,
                                preProbedEncoder: cachedEncoder,
                                log: line => AppendLog(line),
                                ct: token,
                                closeCs2AfterCapture: closeAfterCapture);
                            if (keepInto != null && res.RawCapturePath != null && File.Exists(res.RawCapturePath))
                            {
                                rawCachePath = res.RawCapturePath;
                                rawCacheTrimS = res.TrimS;
                                rawCacheOrigin = res.TimelineStartTick;
                            }
                            UpdateJob(curIdx, "done", Path.GetFileName(res.OutputPath), null, (int)sw.Elapsed.TotalSeconds, "Done");
                            succeededJobs.Add(curIdx);
                            succeeded = true;
                        }
                        catch (OperationCanceledException)
                        {
                            UpdateJob(curIdx, "cancelled", null, "Cancelled", (int)sw.Elapsed.TotalSeconds, "Cancelled");
                            throw;
                        }
                        catch (Exception ex) when (ex is Cs2CleanupException
                            || ex.Data[ClipRecorderService.Cs2CleanupFailedKey] is true
                            || IsCs2RunningSafe())
                        {
                            // Never start another capture after a cleanup failure or while CS2 is alive.
                            failedJobs.Add(curIdx);
                            AppendLog($"ERROR: {ex.Message}");
                            UpdateJob(curIdx, "failed", null, ex.Message, (int)sw.Elapsed.TotalSeconds, $"Error: {ex.Message}");
                            throw;
                        }
                        catch (Exception ex)
                        {
                            failedJobs.Add(curIdx);
                            Diagnostics.AppLog.Error($"Render failed for {item.Highlight.Id} ({v})", ex);
                            AppendLog($"ERROR: {ex.Message}");
                            UpdateJob(curIdx, "failed", null, ex.Message, (int)sw.Elapsed.TotalSeconds, $"Error: {ex.Message}");
                        }
                        finally
                        {
                            CompleteVariant(matchStates, matchKey, succeeded, itemSettings, token);
                        }
                    }
                }
                finally
                {
                    if (sharedRawTarget != null)
                    {
                        try { if (File.Exists(sharedRawTarget)) File.Delete(sharedRawTarget); } catch { }
                    }
                }

                // Keep CS2 open only while the next queued recording can reuse it (same demo
                // version). Nothing left, or the next one needs another CS2 build: close it now.
                var next = itemIndex + 1 < items.Count ? items[itemIndex + 1] : null;
                if (ShouldCloseSessionAfter(item, next) && _recorder.HasOpenSession)
                {
                    token.ThrowIfCancellationRequested();
                    await _recorder.CloseOpenSessionAsync(
                        next == null ? "no more recordings queued" : "next recording needs a different CS2 version",
                        AppendLog).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException)
        {
            cancelled = true;
        }
        catch (Exception ex)
        {
            fatalError = ex;
        }
        finally
        {
            RecordRetryItems(items, jobIndexes, succeededJobs, failedJobs, includeUnfinished: fatalError != null);
            lock (_gate)
            {
                _snap.Running = false;
                if (cancelled)
                {
                    // Cleanup may have been deferred after a failed kill; do not claim config restoration.
                    _snap.StatusLine = "Render cancelled.";
                    foreach (var j in _snap.Jobs.Where(j => j.Status is "pending" or "running"))
                        j.Status = "cancelled";
                }
                else if (fatalError != null)
                {
                    _snap.Error = fatalError.Message;
                    _snap.StatusLine = $"Render failed: {fatalError.Message}";
                    foreach (var j in _snap.Jobs.Where(j => j.Status is "pending" or "running"))
                    {
                        j.Status = "failed";
                        j.Error ??= fatalError.Message;
                    }
                }
                else
                {
                    _snap.Error = null;
                    _snap.StatusLine = _snap.Jobs.Any(j => j.Status == "failed")
                        ? "Finished, but some clips failed."
                        : "All clips rendered.";
                }
            }
            try { BatchFinished?.Invoke(GetSnapshot()); }
            catch (Exception ex) { Diagnostics.AppLog.Error("Render completion notification failed", ex); }
        }
    }

    private void RecordRetryItems(
        List<RenderRequestItem> items,
        List<List<(string Variant, int Index)>> jobIndexes,
        HashSet<int> succeededJobs,
        HashSet<int> failedJobs,
        bool includeUnfinished)
    {
        lock (_gate)
        {
            for (var i = 0; i < items.Count; i++)
            {
                var indexes = jobIndexes[i];
                var hasFailure = indexes.Any(x => failedJobs.Contains(x.Index));
                if (!hasFailure && !includeUnfinished) continue;
                var retryVariants = indexes
                    .Where(x => !succeededJobs.Contains(x.Index))
                    .Select(x => x.Variant)
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (retryVariants.Count > 0)
                    _lastFailedItems.Add(new RenderRequestItem
                    {
                        Highlight = items[i].Highlight,
                        Variants = retryVariants,
                        DisableAutoCut = items[i].DisableAutoCut,
                        SkipMatchFinalization = items[i].SkipMatchFinalization,
                    });
            }
        }
    }

    private void CompleteVariant(
        Dictionary<string, MatchRenderState> matchStates,
        string matchKey,
        bool succeeded,
        AppSettings settings,
        CancellationToken token)
    {
        if (!matchStates.TryGetValue(matchKey, out var state)) return;

        state.Remaining = Math.Max(0, state.Remaining - 1);
        if (!succeeded) state.Failed = true;
        if (state.Remaining != 0 || state.Failed || token.IsCancellationRequested || state.SkipMatchFinalization)
            return;

        try
        {
            // Mark rendered only after all variants/highlights for the match succeed. Demo
            // deletion is optional and is handled against the active archive root.
            _recorder.FinalizeMatchRenderCore(state.Highlight, settings.DeleteDemoAfterRender, settings.VaultInsteadOfDelete, AppendLog);
        }
        catch (Exception ex)
        {
            state.Failed = true;
            AppendLog($"ERROR: Couldn't finish cleaning up after the render: {ex.Message}");
        }
    }

    /// <summary>
    /// True when CS2 should be closed after <paramref name="current"/>: no recording is queued
    /// after it, or the next one is for a different demo version (network protocol).
    /// </summary>
    internal static bool ShouldCloseSessionAfter(RenderRequestItem current, RenderRequestItem? next) =>
        next == null || (next.Highlight.NetworkProtocol ?? 0) != (current.Highlight.NetworkProtocol ?? 0);

    internal static AppSettings SettingsForItem(AppSettings settings, RenderRequestItem item)
    {
        if (!item.DisableAutoCut || !settings.AutoCutDeadTime)
            return settings;
        var clone = settings.Clone();
        clone.AutoCutDeadTime = false;
        return clone;
    }

    private static bool ReusesRawCapture(string variantId) =>
        VariantDefinitions.All.FirstOrDefault(d => d.Id.Equals(variantId, StringComparison.OrdinalIgnoreCase))?.ReusesRawCapture == true;

    private bool IsCs2RunningSafe()
    {
        // Our own persistent render session (kept open for fast re-takes) is not foreign.
        try { return _recorder.IsForeignCs2Running(); }
        catch { return true; }
    }

    /// <summary>An open persistent render session exists (CS2 kept alive between renders).</summary>
    public bool HasOpenSession => _recorder.HasOpenSession;

    public int? OpenSessionProcessId => _recorder.OpenSessionProcessId;

    public Task CloseOpenSessionAsync(string reason, Action<string>? log) =>
        _recorder.CloseOpenSessionAsync(reason, log);

    /// <summary>True when a CS2 process is running that is not our own session.</summary>
    public bool IsForeignCs2Running() => _recorder.IsForeignCs2Running();

    private static string GetMatchKey(HighlightItem h)
    {
        if (!string.IsNullOrWhiteSpace(h.MatchId)) return $"id:{h.MatchId.Trim()}";
        if (!string.IsNullOrWhiteSpace(h.DemoPath))
        {
            try { return $"demo:{Path.GetFullPath(h.DemoPath.Trim())}"; }
            catch { return $"demo:{h.DemoPath.Trim()}"; }
        }
        return $"highlight:{h.Id}";
    }

    public List<RenderRequestItem> GetLastFailedItems()
    {
        lock (_gate) return _lastFailedItems.ToList();
    }

    /// <summary>Requests cancellation without blocking the UI/message thread.</summary>
    public void Cancel()
    {
        CancellationTokenSource? cts;
        lock (_gate) cts = _cts;
        try { cts?.Cancel(); } catch { }
    }

    /// <summary>
    /// Requests cancellation and asynchronously waits for recorder cleanup. Window close and
    /// service disposal use this instead of synchronously joining a render on the UI thread.
    /// </summary>
    public async Task CancelAsync()
    {
        Task? batch;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _cts;
            batch = _batchTask;
        }
        try { cts?.Cancel(); } catch { }
        if (batch == null || batch.IsCompleted || _batchContext.Value || Task.CurrentId == batch.Id) return;
        try { await batch.ConfigureAwait(false); } catch { }
    }

    /// <summary>
    /// Releases the worker cancellation source once the batch is fully quiescent. Called by the
    /// app composition root when the archive-root service bundle is swapped; a no-op while a
    /// batch is still finishing so an in-flight completion path never observes a disposed source.
    /// </summary>
    public void DisposeWorkerState()
    {
        lock (_gate)
        {
            if (_batchTask is { IsCompleted: false }) return;
            _cts?.Dispose();
            _cts = null;
        }
    }

    private void UpdateJob(int idx, string status, string? filename, string? error, int elapsedS, string statusLine)
    {
        lock (_gate)
        {
            _snap.CurrentIndex = idx + 1;
            var j = _snap.Jobs[idx];
            j.Status = status;
            if (filename != null) j.Filename = filename;
            if (error != null) j.Error = error;
            j.ElapsedS = elapsedS;
            _snap.CurrentLabel = j.Label;
            _snap.StatusLine = statusLine;
        }
    }

    private void AppendLog(string line)
    {
        lock (_gate)
        {
            _snap.Logs.Add(line);
            if (_snap.Logs.Count > 300)
                _snap.Logs.RemoveAt(0);
            _snap.StatusLine = line.Length > 100 ? line[..100] + "..." : line;
        }
    }
}
