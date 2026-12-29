using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClipSharp.Core.Config;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Diagnostics;
using ClipSharp.Core.Win32;
using ClipSharp.Core.Recording;

namespace ClipSharp.App;

/// <summary>
/// Owns demo discovery, the versioned scan worker, parsed-match cache, explicitly added demos,
/// and the scan-status projection. Render resolution reads only immutable snapshots of the
/// parsed cache through <see cref="GetParsedMatches"/>.
/// </summary>
internal sealed class ScanService : IAppWorker
{
    private readonly AppServiceRegistry _registry;
    private readonly object _scanGate = new();
    private bool _scanRunning;
    private int _scanRequestedVersion;
    private int _scanCompletedVersion;
    private int _scanRequestedLimit = 20;
    private int _scanWorkerGeneration;
    private Task? _scanWorkerTask;
    private CancellationTokenSource? _scanCts;
    private int _scanDone;
    private int _scanTotal;
    private string _scanMessage = "Idle";
    private string? _scanError;
    // Demos that could not be read, by path. Guarded by _scanGate; shown in the UI so they don't just go missing.
    private readonly HashSet<string> _unreadable = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxParsedCacheEntries = 64;
    private readonly Dictionary<string, (long Size, long MtimeTicks, bool IncludeWarmup, ParsedMatch Match)> _parsedCache = new(StringComparer.OrdinalIgnoreCase);
    // Demos parsed this session but older than everything the full cache holds. Remembering them
    // avoids re-parsing the tail of a large archive on every scan. Guarded by _scanGate.
    private readonly Dictionary<string, (long Size, long MtimeTicks, bool IncludeWarmup)> _evictedParses = new(StringComparer.OrdinalIgnoreCase);

    // MainWindow dispatches every IPC message on its own thread-pool thread. Serialize status
    // builds so overlapping polls never duplicate expensive Steam cache reads concurrently.
    private readonly object _scanStatusGate = new();
    private volatile ScanEnvSnapshot? _scanEnvCache;
    private HashSet<string>? _renderedIdsCache;
    private DateTime _renderedIdsCachedUtc;
    private static readonly TimeSpan RenderedIdsCacheTtl = TimeSpan.FromSeconds(2);

    private sealed record ScanEnvSnapshot(
        string? SteamPath,
        string? LiveCsgo,
        List<SteamAccountInfo> Accounts,
        List<Cs2BetaBranch> BetaBranches,
        DateTime CapturedUtc);

    private static readonly TimeSpan ScanEnvCacheTtl = TimeSpan.FromSeconds(5);

    internal ScanService(AppServiceRegistry registry)
    {
        _registry = registry;
        _registry.SettingsSaved += InvalidateEnvironmentCache;
        _registry.BundleChanged += ClearParsedCache;
        _registry.RegisterWorker(this);
    }

    public bool IsActive
    {
        get
        {
            lock (_scanGate) return _scanWorkerTask is { IsCompleted: false };
        }
    }

    /// <summary>
    /// Copies picked/dropped demos into the archive (the only folder scans read). The originals
    /// stay where the user keeps them. Returns the archive paths.
    /// </summary>
    internal List<string> AddExtraDemos(IEnumerable<string> paths)
    {
        var demosDir = _registry.CurrentBundle.Pool.DemosDir;
        var imported = new List<string>();
        foreach (var p in paths)
        {
            try { imported.Add(ArchiveDemoImporter.Import(p, demosDir, move: false)); }
            catch (Exception ex) { AppLog.Warn($"Could not copy {p} into the archive: {ex.Message}"); }
        }
        return imported;
    }

    private static List<string> ListArchiveDemos(ServicesBundle svc) =>
        Directory.Exists(svc.Pool.DemosDir)
            ? Directory.EnumerateFiles(svc.Pool.DemosDir, "*.dem", SearchOption.AllDirectories).ToList()
            : [];

    internal List<ParsedMatch> GetParsedMatches()
    {
        lock (_scanGate)
            return _parsedCache.Values.Select(v => v.Match).ToList();
    }

    internal void InvalidateEnvironmentCache()
    {
        lock (_scanStatusGate)
        {
            _scanEnvCache = null;
            _renderedIdsCache = null;
        }
    }

    private void ClearParsedCache()
    {
        lock (_scanGate)
        {
            _parsedCache.Clear();
            _evictedParses.Clear();
        }
    }

    /// <summary>The least recently played match, so a full cache always keeps the newest demos.</summary>
    internal static string? PickEvictionVictim(IEnumerable<(string Path, long PlayedAtUnix)> entries)
    {
        string? victim = null;
        long oldest = 0;
        foreach (var (path, playedAt) in entries)
        {
            if (victim == null || playedAt < oldest ||
                (playedAt == oldest && string.Compare(path, victim, StringComparison.OrdinalIgnoreCase) < 0))
            {
                victim = path;
                oldest = playedAt;
            }
        }
        return victim;
    }

    private static long PlayedAt(ParsedMatch match) =>
        DemoAnalyzer.TryGetMatchUnixTime(match.MatchId) ?? match.MtimeUnix;

    internal JsonObject StartScan(JsonElement args)
    {
        int limit = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("limit", out var l)
            ? Math.Max(1, l.GetInt32())
            : Math.Max(1, _registry.Settings.Current.ScanLimit);

        return _registry.ExecuteServiceExclusive(() =>
        {
            var svc = _registry.CurrentBundle;
            lock (_scanGate)
            {
                _scanRequestedVersion++;
                _scanRequestedLimit = limit;
                _scanError = null;
                if (_scanWorkerTask is { IsCompleted: false })
                {
                    // Version increment is the queue item. The current worker observes it
                    // before it can retire, or this call starts a new worker after retirement.
                    _scanRunning = true;
                    _scanMessage = "Scan queued...";
                    return new JsonObject { ["started"] = false, ["queued"] = true };
                }

                _scanRunning = true;
                _scanDone = 0;
                _scanTotal = 0;
                _scanMessage = "Scanning demos...";
                _scanCts?.Dispose();
                _scanCts = new CancellationTokenSource();
                var generation = ++_scanWorkerGeneration;
                var ct = _scanCts.Token;
                _scanWorkerTask = Task.Run(() => RunScanWorkerAsync(svc, generation, ct));
                return new JsonObject { ["started"] = true };
            }
        });
    }

    private async Task RunScanWorkerAsync(ServicesBundle svc, int generation, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                int limit;
                lock (_scanGate)
                {
                    if (_scanCompletedVersion == _scanRequestedVersion)
                    {
                        // Retire under the same lock used by StartScan. A new request either
                        // increments the version before this check or sees _scanWorkerTask=null
                        // afterwards and starts a new worker; neither interleaving loses work.
                        if (_scanWorkerGeneration == generation)
                        {
                            _scanWorkerTask = null;
                            _scanRunning = false;
                            _scanMessage = _scanError ?? "Scan complete";
                        }
                        return;
                    }
                    _scanCompletedVersion = _scanRequestedVersion;
                    limit = _scanRequestedLimit;
                    _scanRunning = true;
                    _scanMessage = "Scanning demos...";
                }

                await RunScanPassAsync(svc, limit, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            lock (_scanGate)
            {
                if (_scanWorkerGeneration == generation)
                {
                    _scanWorkerTask = null;
                    _scanRunning = false;
                    _scanMessage = "Scan cancelled";
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Error("Demo scan failed", ex);
            lock (_scanGate)
            {
                if (_scanWorkerGeneration == generation)
                {
                    _scanError = ex.Message;
                    _scanWorkerTask = null;
                    _scanRunning = false;
                    _scanMessage = $"Scan failed: {ex.Message}";
                }
            }
        }
    }

    private async Task RunScanPassAsync(ServicesBundle svc, int limit, CancellationToken ct)
    {
        // The archive is the single demo source: ReplayImportService moves new CS2 replays into it
        // and picked/dropped demos are copied in. The whole archive is scanned (no scan_limit cap).
        var files = ListArchiveDemos(svc);

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        lock (_scanGate)
        {
            files = files.Where(File.Exists).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var f in files) seen.Add(f);
            foreach (var stale in _parsedCache.Keys.Where(k => !File.Exists(k)).ToList())
                _parsedCache.Remove(stale);
            // Room again (demos were deleted or vaulted): let older demos back in.
            if (_parsedCache.Count < MaxParsedCacheEntries)
                _evictedParses.Clear();
            _scanDone = 0;
            _scanTotal = files.Count;
        }

        int AddCandidates(IEnumerable<string> candidates)
        {
            var added = 0;
            lock (_scanGate)
            {
                foreach (var f in candidates)
                {
                    if (!File.Exists(f) || !seen.Add(f)) continue;
                    files.Add(f);
                    added++;
                }
                _scanTotal = files.Count;
            }
            return added;
        }

        bool incWarmup = _registry.Settings.Current.IncludeWarmup;
        int maxParallel = Math.Clamp(_registry.Hardware.ScanParallelism, 1, 8);
        int processedCount = 0;
        var dispatched = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var batch = new List<string>();
            lock (_scanGate)
            {
                _scanTotal = files.Count;

                foreach (var f in files)
                {
                    if (dispatched.Add(f))
                        batch.Add(f);
                }
            }

            if (batch.Count == 0)
            {
                // Catch files that appeared in watched directories while this pass was busy.
                if (AddCandidates(ListArchiveDemos(svc)) > 0)
                    continue;
                break;
            }

            var toParse = new List<(string Path, FileInfo Info)>();
            foreach (var fp in batch)
            {
                var fi = new FileInfo(fp);
                bool needParse;
                lock (_scanGate)
                {
                    needParse = _parsedCache.TryGetValue(fp, out var c)
                        ? c.Size != fi.Length || c.MtimeTicks != fi.LastWriteTimeUtc.Ticks || c.IncludeWarmup != incWarmup
                        : !_evictedParses.TryGetValue(fp, out var e) ||
                          e != (fi.Length, fi.LastWriteTimeUtc.Ticks, incWarmup);
                    if (needParse)
                        _parsedCache.Remove(fp); // never serve an old parse after a failed reparse
                }
                if (needParse)
                    toParse.Add((fp, fi));
                else
                {
                    var done = Interlocked.Increment(ref processedCount);
                    lock (_scanGate) _scanDone = done;
                }
            }

            if (toParse.Count > 0)
            {
                int ledgerWrites = 0;
                try
                {
                    // Parse uncached demos in parallel (bounded to ProcessorCount/2, max 4) to keep
                    // peak RAM tight while utilizing multiple CPU cores on NVMe/SSD drives.
                    await Parallel.ForEachAsync(
                        toParse,
                        new ParallelOptions { MaxDegreeOfParallelism = maxParallel, CancellationToken = ct },
                        async (item, itemCt) =>
                        {
                            var (fp, fi) = item;
                            lock (_scanGate) _scanMessage = $"Parsing {fi.Name}";
                            try
                            {
                                var parsed = await _registry.Analyzer.ParseAsync(fp, incWarmup, itemCt).ConfigureAwait(false);
                                if (parsed.PlayerStats is { Count: > 0 })
                                {
                                    try
                                    {
                                        _registry.Ledger.UpsertPlayerMatchStats(parsed.PlayerStats);
                                        Interlocked.Increment(ref ledgerWrites);
                                    }
                                    catch (Exception lex) { AppLog.Warn($"Coaching stats save skipped for {fp}: {lex.Message}"); }
                                }
                                var cachedMatch = MatchRounds.KeepOnlyRoundLogs(parsed);
                                lock (_scanGate)
                                {
                                    _parsedCache[fp] = (fi.Length, fi.LastWriteTimeUtc.Ticks, incWarmup, cachedMatch);
                                    _evictedParses.Remove(fp);
                                    _unreadable.Remove(fp);
                                    while (_parsedCache.Count > MaxParsedCacheEntries)
                                    {
                                        var victim = PickEvictionVictim(_parsedCache.Select(kv => (kv.Key, PlayedAt(kv.Value.Match))));
                                        if (victim == null || !_parsedCache.Remove(victim, out var evicted)) break;
                                        _evictedParses[victim] = (evicted.Size, evicted.MtimeTicks, evicted.IncludeWarmup);
                                    }
                                }
                            }
                            catch (OperationCanceledException) when (itemCt.IsCancellationRequested) { throw; }
                            catch (Exception ex)
                            {
                                lock (_scanGate)
                                {
                                    _parsedCache.Remove(fp);
                                    _unreadable.Add(fp);
                                }
                                AppLog.Warn($"Failed to parse {fp}: {ex.Message}");
                            }
                            finally
                            {
                                var done = Interlocked.Increment(ref processedCount);
                                lock (_scanGate) _scanDone = done;
                            }
                        }).ConfigureAwait(false);
                }
                finally
                {
                    if (Interlocked.Exchange(ref ledgerWrites, 0) > 0)
                        SuiteBridge.SignalLedgerUpdated();
                }
                // Reclaim transient DemoFile LOH/Gen2 buffers and working-set pages promptly.
                HardwareAutoTuner.TrimWorkingSet();
            }
        }

        lock (_scanStatusGate) _renderedIdsCache = null;
    }


    internal JsonObject GetStatus(JsonElement args)
    {
        // Capture the bundle before taking _scanStatusGate. Settings saves take the registry
        // gate and then invalidate this cache, so acquiring it in the opposite order while
        // holding _scanStatusGate could deadlock.
        var svc = _registry.CurrentBundle;
        // app.js polls every 400ms. Serializing builds prevents overlapping polls from
        // duplicating the expensive Steam cache reads concurrently.
        lock (_scanStatusGate)
            return BuildStatus(args, svc);
    }

    private ScanEnvSnapshot GetEnvironmentCached()
    {
        lock (_scanStatusGate)
        {
            var cached = _scanEnvCache;
            if (cached != null && DateTime.UtcNow - cached.CapturedUtc < ScanEnvCacheTtl)
                return cached;

            var steamPath = SteamEnvironment.FindSteamPath();
            var snap = new ScanEnvSnapshot(
                steamPath,
                SteamEnvironment.FindCsgoDir(steamPath, _registry.Settings.Current.CsgoDirOverride),
                SteamEnvironment.DetectSteamAccounts(steamPath),
                SteamEnvironment.DetectCs2BetaBranches(steamPath),
                DateTime.UtcNow);
            _scanEnvCache = snap;
            return snap;
        }
    }

    private static readonly string[] ExportVariantIds = VariantDefinitions.All.Select(d => d.Id).ToArray();

    /// <summary>Names of the .mp4 clips directly in the Exports (output) folder.</summary>
    private static HashSet<string> ListExportedClipNames(string? outputDir)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (!string.IsNullOrWhiteSpace(outputDir) && Directory.Exists(outputDir))
                foreach (var f in Directory.EnumerateFiles(outputDir, "*.mp4", SearchOption.TopDirectoryOnly))
                    set.Add(Path.GetFileName(f));
        }
        catch (Exception ex) { AppLog.Warn($"Could not list exported clips: {ex.Message}"); }
        return set;
    }

    private JsonObject BuildStatus(JsonElement args, ServicesBundle svc)
    {
        var playerQuery = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("player", out var pq) ? pq.GetString() ?? "" : "";
        int minKills = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("min_kills", out var mk) ? mk.GetInt32() : _registry.Settings.Current.MinKills;

        var env = GetEnvironmentCached();
        var liveCsgo = env.LiveCsgo;
        var accounts = env.Accounts;
        var localSids = accounts.Select(a => a.SteamId64).ToHashSet();

        var exportedNames = ListExportedClipNames(_registry.OutputDir);

        HashSet<string> renderedIds;
        if (_renderedIdsCache != null && DateTime.UtcNow - _renderedIdsCachedUtc < RenderedIdsCacheTtl)
        {
            renderedIds = _renderedIdsCache;
        }
        else
        {
            renderedIds = _registry.Ledger.ListMatches(500)
                .Where(m => m.Status == "rendered")
                .Select(m => m.MatchId)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            _renderedIdsCache = renderedIds;
            _renderedIdsCachedUtc = DateTime.UtcNow;
        }

        List<ParsedMatch> matches;
        bool running; int done; int total; string msg; int hiddenOlder; int failed;
        lock (_scanGate)
        {
            running = _scanRunning; done = _scanDone; total = _scanTotal; msg = _scanMessage;
            foreach (var stale in _parsedCache.Keys.Where(k => !File.Exists(k)).ToList())
                _parsedCache.Remove(stale);
            matches = _parsedCache.Values.Select(v => v.Match).ToList();
            hiddenOlder = _evictedParses.Keys.Count(File.Exists);
            failed = _unreadable.Count(File.Exists);
        }

        IReadOnlyCollection<ulong>? filterSids = null;
        if (playerQuery == "__all__") filterSids = null;
        else if (ulong.TryParse(playerQuery, out var parsedSid)) filterSids = [parsedSid];
        else if (localSids.Count > 0) filterSids = localSids;

        var highlights = new List<HighlightItem>();
        var playerStats = new Dictionary<ulong, (string Name, int Matches, int Clips, HashSet<string> Aliases)>();
        var betaBranches = env.BetaBranches;
        var extraBuilds = _registry.Settings.Current.ExtraArchivedBuilds;
        // ClassifyStatus does file I/O (steam.inf, archived-build discovery, blueprint loads);
        // memoize per protocol so matches sharing a protocol don't repeat it within one build.
        var protoStatusCache = new Dictionary<int, string>();

        var demosArr = new JsonArray();
        // CS2 sometimes downloads one match twice under two names; list its rounds once.
        foreach (var m in matches.OrderBy(m => m.MatchId, StringComparer.Ordinal).DistinctBy(m => (m.MapName, m.PlaybackTicks, m.Rounds.Count, Sum: m.Players.Aggregate(0UL, (s, p) => s ^ p.SteamId64))))
        {
            // The rounds are shown from one side: the chosen player, or you when everyone is listed.
            var viewer = m.Players.FirstOrDefault(p => !p.IsBot && (filterSids ?? localSids).Contains(p.SteamId64))?.SteamId64 ?? 0;
            var roundsArr = new JsonArray();
            foreach (var r in MatchRounds.For(m, viewer))
                IpcJson.AddObj(roundsArr, new JsonObject { ["n"] = r.Round, ["k"] = r.Kills, ["d"] = r.Died, ["w"] = r.Won, ["s"] = r.Side });
            IpcJson.AddObj(demosArr, new JsonObject
            {
                ["path"] = m.DemoPath, ["map"] = m.MapName, ["protocol"] = m.NetworkProtocol, ["mtime"] = m.MtimeUnix,
                ["match_id"] = m.MatchId, ["map_display"] = m.MapDisplay, ["mtime_str"] = m.MtimeStr, ["has_viewer"] = viewer != 0, ["rounds"] = roundsArr,
            });
            var protoKey = m.NetworkProtocol ?? 0;
            if (!protoStatusCache.TryGetValue(protoKey, out var protoStatus))
            {
                protoStatus = svc.Router.ClassifyStatus(m.NetworkProtocol, liveCsgo, betaBranches, extraBuilds);
                protoStatusCache[protoKey] = protoStatus;
            }
            foreach (var p in m.Players.Where(p => p.SteamId64 != 0 && !p.IsBot))
            {
                var cur = playerStats.TryGetValue(p.SteamId64, out var existing)
                    ? existing
                    : (Name: p.Name, Matches: 0, Clips: 0, Aliases: new HashSet<string>(StringComparer.OrdinalIgnoreCase));
                if (!string.IsNullOrWhiteSpace(p.Name)) cur.Aliases.Add(p.Name);
                if (p.Aliases != null)
                {
                    foreach (var al in p.Aliases)
                        if (!string.IsNullOrWhiteSpace(al)) cur.Aliases.Add(al);
                }
                playerStats[p.SteamId64] = (p.Name, cur.Matches + 1, cur.Clips, cur.Aliases);
            }

            var extracted = DemoAnalyzer.ExtractHighlights(
                m, filterSids, minKills,
                _registry.Settings.Current.LeadSec, _registry.Settings.Current.TailSec,
                protoStatus,
                _registry.Settings.Current.SmartTrim,
                _registry.Settings.Current.AutoCutDeadTime);

            foreach (var h in extracted)
            {
                var item = h;
                var nudge = _registry.Settings.Current.GetHighlightNudge(item.Id);
                if (nudge != null && (nudge.PreDeltaS != 0.0 || nudge.PostDeltaS != 0.0))
                {
                    var maxTick = m.PlaybackTicks > 0 ? m.PlaybackTicks : Math.Max(item.EndTick, item.StartTick + 1);
                    item = DemoAnalyzer.ApplyHighlightNudge(item, nudge.PreDeltaS, nudge.PostDeltaS, maxTick);
                }
                item.IsRendered = renderedIds.Contains(item.MatchId);
                item.ExportedVariants = ClipRecorderService.FindExportedVariants(item, exportedNames, ExportVariantIds);
                if (playerStats.TryGetValue(item.PlayerSteamId64, out var ps))
                    playerStats[item.PlayerSteamId64] = (ps.Name, ps.Matches, ps.Clips + 1, ps.Aliases);
                highlights.Add(item);
            }
        }

        var sortedHl = highlights.OrderByDescending(h => h.Score).ThenByDescending(h => h.Mtime).ToList();
        var primarySid = accounts.FirstOrDefault()?.SteamId64;
        var playersArr = new JsonArray();
        foreach (var kv in playerStats
            .OrderByDescending(kv => primarySid == kv.Key)
            .ThenByDescending(kv => localSids.Contains(kv.Key))
            .ThenByDescending(kv => kv.Value.Clips)
            .ThenByDescending(kv => kv.Value.Matches))
        {
            var alArr = new JsonArray();
            foreach (var a in kv.Value.Aliases.OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) IpcJson.AddStr(alArr, a);
            IpcJson.AddObj(playersArr, new JsonObject
            {
                ["steamid64"] = kv.Key.ToString(CultureInfo.InvariantCulture),
                ["name"] = kv.Value.Name,
                ["aliases"] = alArr,
                ["matches"] = kv.Value.Matches,
                ["clips"] = kv.Value.Clips,
                ["is_primary"] = primarySid == kv.Key,
                ["is_local"] = localSids.Contains(kv.Key),
            });
        }

        return new JsonObject
        {
            ["scan"] = new JsonObject { ["running"] = running, ["done"] = done, ["total"] = total, ["message"] = msg, ["hidden_older"] = hiddenOlder, ["failed"] = failed },
            ["demos"] = demosArr,
            ["highlights"] = JsonSerializer.SerializeToNode(sortedHl, CoreJsonContext.Default.ListHighlightItem),
            ["nudges"] = JsonSerializer.SerializeToNode(_registry.Settings.Current.HighlightNudges, CoreJsonContext.Default.DictionaryStringHighlightNudge),
            ["players"] = playersArr,
            ["default_player"] = localSids.Count > 0 ? "" : "__all__",
        };
    }

    public async Task ShutdownAsync()
    {
        Task? scan;
        CancellationTokenSource? scanCts;
        lock (_scanGate)
        {
            scanCts = _scanCts;
            scan = _scanWorkerTask;
        }
        try { scanCts?.Cancel(); } catch { }
        try
        {
            if (scan != null) await scan.ConfigureAwait(false);
        }
        finally
        {
            lock (_scanGate)
            {
                if (ReferenceEquals(_scanCts, scanCts))
                {
                    _scanCts?.Dispose();
                    _scanCts = null;
                }
            }
        }
    }
}
