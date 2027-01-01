using System.Diagnostics;
using ClipSharp.Core.Archive;
using ClipSharp.Core.Config;
using ClipSharp.Core.Data;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Deps;
using ClipSharp.Core.Recording;
using ClipSharp.Core.Steam;
using ClipSharp.Core.Win32;

namespace ClipSharp.Avalonia;

public sealed record MatchView(
    string MatchId,
    string MapName,
    string MapDisplay,
    string MtimeStr,
    long MtimeUnix,
    string? DemPath,
    string? VaultPath,
    string? VaultSha256,
    int? NetworkProtocol,
    string Status,
    int BestKills,
    int BestScore,
    List<RoundLine> Rounds,
    List<HighlightItem> Highlights);

public sealed record ClipFileView(string Name, string FullPath, long SizeBytes, DateTime LastWriteTime);

public sealed class LinuxClipSharpHost : IDisposable
{
    private readonly object _gate = new();
    private readonly Dictionary<string, (long Size, long MtimeTicks, bool IncludeWarmup, ParsedMatch Match)> _parseCache = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _scanCts;

    public SettingsStore SettingsStore { get; }
    public SecretStore Secrets { get; }
    public MatchLedgerStore Ledger { get; }
    public DependencyService Dependencies { get; }
    public CasPoolManager Pool { get; }
    public DemoVaultService Vault { get; }

    public AppSettings Settings => SettingsStore.Current;
    public string? SteamPath { get; private set; }
    public string? CsgoDir { get; private set; }
    public List<SteamAccountInfo> Accounts { get; private set; } = [];
    public string? FfmpegPath { get; private set; }
    public List<MatchView> Matches { get; private set; } = [];
    public List<ClipFileView> Clips { get; private set; } = [];
    public List<string> ScanErrors { get; private set; } = [];
    public bool IsScanning { get; private set; }
    public string ScanMessage { get; private set; } = "";
    public double ScanProgress { get; private set; }

    public LinuxClipSharpHost()
    {
        SettingsStore = new SettingsStore();
        Secrets = new SecretStore();
        Ledger = new MatchLedgerStore();
        Dependencies = new DependencyService();
        RefreshEnvironment();

        var archiveRoot = !string.IsNullOrWhiteSpace(Settings.ArchiveRoot)
            ? Settings.ArchiveRoot
            : CasPoolManager.DefaultArchiveRoot(CsgoDir);
        Pool = new CasPoolManager(archiveRoot, Ledger);
        Vault = new DemoVaultService(Pool.ArchiveRoot, Ledger);
    }

    public void RefreshEnvironment()
    {
        SteamPath = SteamEnvironment.FindSteamPath();
        CsgoDir = SteamEnvironment.FindCsgoDir(SteamPath, Settings.CsgoDirOverride);
        Accounts = SteamEnvironment.DetectSteamAccounts(SteamPath);
        FfmpegPath = Dependencies.FindFfmpeg();
    }

    public void SaveSettings(Action<AppSettings> mutate)
    {
        var next = Settings.Clone();
        mutate(next);
        next.MinKills = Math.Clamp(next.MinKills, 1, 5);
        next.ScanLimit = Math.Clamp(next.ScanLimit, 1, 200);
        next.LeadSec = double.IsFinite(next.LeadSec) ? Math.Clamp(next.LeadSec, 0.5, 30.0) : 6.5;
        next.TailSec = double.IsFinite(next.TailSec) ? Math.Clamp(next.TailSec, 0.5, 30.0) : 5.0;
        next.DiscordWebhookMaxMb = next.DiscordWebhookMaxMb switch { <= 20 => 20, <= 50 => 50, _ => 100 };
        SettingsStore.Save(next);
        RefreshEnvironment();
    }

    public HighlightNudge GetNudge(string highlightId)
    {
        if (Settings.HighlightNudges != null && Settings.HighlightNudges.TryGetValue(highlightId, out var n) && n != null)
            return n.Clamped();
        return new HighlightNudge();
    }

    public void SetNudge(string highlightId, double preDeltaS, double postDeltaS)
    {
        var clamped = new HighlightNudge(preDeltaS, postDeltaS).Clamped();
        SaveSettings(s =>
        {
            var map = new Dictionary<string, HighlightNudge>(StringComparer.OrdinalIgnoreCase);
            if (s.HighlightNudges != null)
                foreach (var kv in s.HighlightNudges) map[kv.Key] = kv.Value;
            if (clamped.PreDeltaS == 0.0 && clamped.PostDeltaS == 0.0) map.Remove(highlightId);
            else map[highlightId] = clamped;
            s.HighlightNudges = map;
        });
    }

    public void LoadFromLedger()
    {
        var records = Ledger.ListMatches(limit: 250);
        var byId = new Dictionary<string, MatchView>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in records)
        {
            ParsedMatch? parsed = null;
            if (!string.IsNullOrEmpty(r.DemPath))
            {
                lock (_gate)
                {
                    if (_parseCache.TryGetValue(r.DemPath, out var cached))
                        parsed = cached.Match;
                }
            }

            var view = BuildMatchView(r, parsed, targetSteamId: ResolvePlayerSteamId());
            if (!byId.TryGetValue(view.MatchId, out var existing) || view.MtimeUnix >= existing.MtimeUnix)
                byId[view.MatchId] = view;
        }

        Matches = byId.Values.OrderByDescending(m => m.MtimeUnix).ToList();
        RefreshClips();
    }

    public ulong ResolvePlayerSteamId()
    {
        var mostRecent = Accounts.FirstOrDefault(a => a.MostRecent) ?? Accounts.FirstOrDefault();
        return mostRecent?.SteamId64 ?? 0;
    }

    public string GetDiscordWebhookUrl()
    {
        try { return Secrets.Load().DiscordWebhookUrl ?? ""; }
        catch { return ""; }
    }

    public void SetDiscordWebhookUrl(string url)
    {
        var payload = Secrets.Load();
        payload.DiscordWebhookUrl = string.IsNullOrWhiteSpace(url) ? null : url.Trim();
        Secrets.Save(payload);
    }

    public void RefreshClips()
    {
        var dir = Settings.OutputDir;
        if (string.IsNullOrWhiteSpace(dir))
            dir = Path.Combine(SteamEnvironment.GetAppDataDir(create: false), "exports");

        Clips = Directory.Exists(dir)
            ? Directory.EnumerateFiles(dir, "*.mp4", SearchOption.TopDirectoryOnly)
                .Select(p => new FileInfo(p))
                .Where(f => !f.Name.StartsWith(".", StringComparison.Ordinal) &&
                            !f.Name.EndsWith(".tmp.mp4", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(f => f.LastWriteTimeUtc)
                .Select(f => new ClipFileView(f.Name, f.FullName, f.Length, f.LastWriteTime))
                .ToList()
            : [];
    }

    public async Task ScanAsync(Action? onProgress = null, CancellationToken externalCt = default)
    {
        CancellationTokenSource cts;
        lock (_gate)
        {
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = CancellationTokenSource.CreateLinkedTokenSource(externalCt);
            cts = _scanCts;
        }

        IsScanning = true;
        ScanErrors = [];
        ScanProgress = 0;
        ScanMessage = "Looking for demo files...";
        onProgress?.Invoke();

        try
        {
            var demoPaths = CollectDemoPaths().Take(Settings.ScanLimit).ToList();
            if (demoPaths.Count == 0)
            {
                ScanMessage = "No demo files found.";
                ScanProgress = 1;
                LoadFromLedger();
                return;
            }

            var analyzer = new DemoAnalyzer();
            var errors = new List<string>();
            var done = 0;
            var targetSid = ResolvePlayerSteamId();

            foreach (var path in demoPaths)
            {
                cts.Token.ThrowIfCancellationRequested();
                var fileName = Path.GetFileName(path);
                ScanMessage = $"Reading {fileName} ({done + 1} of {demoPaths.Count})...";
                ScanProgress = (double)done / demoPaths.Count;
                onProgress?.Invoke();

                try
                {
                    var fi = new FileInfo(path);
                    if (!fi.Exists) { done++; continue; }

                    ParsedMatch? parsed;
                    lock (_gate)
                    {
                        parsed = _parseCache.TryGetValue(path, out var hit) &&
                                 hit.Size == fi.Length &&
                                 hit.MtimeTicks == fi.LastWriteTimeUtc.Ticks &&
                                 hit.IncludeWarmup == Settings.IncludeWarmup
                            ? hit.Match
                            : null;
                    }

                    if (parsed == null)
                    {
                        parsed = await analyzer.ParseAsync(path, Settings.IncludeWarmup, cts.Token).ConfigureAwait(false);
                        var trimmed = MatchRounds.KeepOnlyRoundLogs(parsed);
                        lock (_gate)
                        {
                            _parseCache[path] = (fi.Length, fi.LastWriteTimeUtc.Ticks, Settings.IncludeWarmup, trimmed);
                        }

                        var highlights = ExtractHighlightsFor(parsed, targetSid);
                        var bestKills = highlights.Count > 0 ? highlights.Max(h => h.KillsCount) : 0;
                        var bestScore = highlights.Count > 0 ? highlights.Max(h => h.Score) : 0;
                        Ledger.UpsertMatch(new MatchRecord(
                            parsed.MatchId,
                            targetSid != 0 ? targetSid : null,
                            null,
                            "local",
                            parsed.MtimeUnix,
                            parsed.MapName,
                            parsed.NetworkProtocol,
                            "parsed",
                            bestScore,
                            bestKills,
                            "[]",
                            path,
                            null));
                    }
                }
                catch (OperationCanceledException) { throw; }
                catch (Exception ex)
                {
                    errors.Add($"{fileName}: {ex.Message}");
                }

                done++;
                ScanProgress = (double)done / demoPaths.Count;
                onProgress?.Invoke();
            }

            ScanErrors = errors;
            ScanMessage = errors.Count == 0
                ? $"Read {demoPaths.Count} {(demoPaths.Count == 1 ? "demo" : "demos")}."
                : $"Read {demoPaths.Count - errors.Count} of {demoPaths.Count} demos ({errors.Count} unreadable).";
            LoadFromLedger();
        }
        catch (OperationCanceledException)
        {
            ScanMessage = "Scan stopped.";
        }
        finally
        {
            IsScanning = false;
            onProgress?.Invoke();
        }
    }

    public List<string> ImportDemos(IEnumerable<string> paths)
    {
        Directory.CreateDirectory(Pool.DemosDir);
        var imported = new List<string>();
        foreach (var p in paths)
        {
            try { imported.Add(ArchiveDemoImporter.Import(p, Pool.DemosDir, move: false)); }
            catch { }
        }
        return imported;
    }

    public Task<VaultEntry> CompressDemoAsync(string matchId, string demPath, int protocol, CancellationToken ct = default)
        => Vault.VaultAsync(matchId, demPath, protocol, ct);

    public Task<string> RestoreDemoAsync(string matchId, CancellationToken ct = default)
    {
        Directory.CreateDirectory(Pool.DemosDir);
        return Vault.RestoreAsync(matchId, Pool.DemosDir, ct);
    }

    public (long PoolBytes, long DemosBytes, long FreeBytes, long TotalBytes) GetDiskUsage()
        => Pool.GetDiskUsageSummary();

    public (int DeletedFiles, long ReclaimedBytes) RunPoolGc()
        => Pool.GarbageCollectPool();

    public Task<ArchiveHealthReport> ScanHealthAsync(CancellationToken ct = default)
        => ArchiveHealthService.ScanAsync(Pool.ArchiveRoot, ct, liveCsgoDir: CsgoDir);

    public Task<ArchiveRepairResult> RepairHealthAsync(CancellationToken ct = default)
        => ArchiveHealthService.RepairAsync(Pool.ArchiveRoot, ct, liveCsgoDir: CsgoDir);

    public async Task<string> TrimClipAsync(string fullPath, double startS, double endS, CancellationToken ct = default)
    {
        var ff = FfmpegPath ?? throw new InvalidOperationException("FFmpeg isn't installed. Install it with your package manager (for example: sudo apt install ffmpeg).");
        var outPath = await DiscordCompressor.TrimLosslessAsync(ff, fullPath, startS, endS, ct).ConfigureAwait(false);
        RefreshClips();
        return outPath;
    }

    public async Task<string> CreateDiscordCopyAsync(string fullPath, double targetMb, CancellationToken ct = default)
    {
        var ff = FfmpegPath ?? throw new InvalidOperationException("FFmpeg isn't installed.");
        var outPath = await DiscordCompressor.CreateDiscordCopyAsync(ff, "libx264", fullPath, targetMb, ct: ct).ConfigureAwait(false);
        RefreshClips();
        return outPath;
    }

    public async Task<DiscordUploadResult> SendClipToDiscordAsync(string fullPath, CancellationToken ct = default)
    {
        var url = DiscordWebhookClient.ValidateWebhookUrl(GetDiscordWebhookUrl());
        return await DiscordWebhookClient.SendClipAsync(url, fullPath, Settings.DiscordWebhookMaxMb, ffmpegPath: FfmpegPath, ct: ct).ConfigureAwait(false);
    }

    public void DeleteClip(string fullPath)
    {
        if (File.Exists(fullPath)) File.Delete(fullPath);
        RefreshClips();
    }

    private List<string> CollectDemoPaths()
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var list = new List<string>();
        void AddDir(string? dir)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) return;
            foreach (var f in Directory.EnumerateFiles(dir, "*.dem", SearchOption.AllDirectories))
            {
                if (seen.Add(f)) list.Add(f);
            }
        }

        AddDir(Pool.DemosDir);
        if (!string.IsNullOrWhiteSpace(CsgoDir))
            AddDir(Path.Combine(CsgoDir, "replays"));

        return list
            .OrderByDescending(p => { try { return File.GetLastWriteTimeUtc(p); } catch { return DateTime.MinValue; } })
            .ToList();
    }

    private MatchView BuildMatchView(MatchRecord r, ParsedMatch? parsed, ulong targetSteamId)
    {
        var highlights = parsed != null ? ExtractHighlightsFor(parsed, targetSteamId) : [];
        var rounds = parsed != null ? MatchRounds.For(parsed, targetSteamId) : [];
        var dt = r.PlayedAtUtc.HasValue
            ? DateTimeOffset.FromUnixTimeSeconds(r.PlayedAtUtc.Value).ToLocalTime().ToString("yyyy-MM-dd HH:mm")
            : "";

        return new MatchView(
            r.MatchId,
            r.MapName,
            DemoAnalyzer.PrettyMapName(r.MapName),
            dt,
            r.PlayedAtUtc ?? 0,
            r.DemPath,
            r.VaultPath,
            r.VaultSha256,
            r.NetworkProtocol,
            r.Status,
            highlights.Count > 0 ? highlights.Max(h => h.KillsCount) : r.BestKills,
            highlights.Count > 0 ? highlights.Max(h => h.Score) : r.BestScore,
            rounds,
            highlights);
    }

    private List<HighlightItem> ExtractHighlightsFor(ParsedMatch parsed, ulong targetSteamId)
    {
        IReadOnlyCollection<ulong>? target = targetSteamId != 0 ? [targetSteamId] : null;
        var list = DemoAnalyzer.ExtractHighlights(
            parsed,
            target,
            minKills: 1,
            leadSec: Settings.LeadSec,
            tailSec: Settings.TailSec,
            protocolStatus: "ready",
            smartTrim: Settings.SmartTrim,
            autoCutDeadTime: Settings.AutoCutDeadTime);

        var maxTick = parsed.PlaybackTicks > 0 ? parsed.PlaybackTicks : int.MaxValue;
        for (var i = 0; i < list.Count; i++)
        {
            var n = GetNudge(list[i].Id);
            if (n.PreDeltaS != 0.0 || n.PostDeltaS != 0.0)
                list[i] = DemoAnalyzer.ApplyHighlightNudge(list[i], n.PreDeltaS, n.PostDeltaS, maxTick);
        }
        return list;
    }

    public static void OpenWithOs(string pathOrUrl)
    {
        try
        {
            if (OperatingSystem.IsWindows())
                Process.Start(new ProcessStartInfo { FileName = pathOrUrl, UseShellExecute = true });
            else
                Process.Start(new ProcessStartInfo("xdg-open") { ArgumentList = { pathOrUrl }, UseShellExecute = false });
        }
        catch { }
    }

    public static void RevealInFolder(string path)
    {
        var dir = Directory.Exists(path) ? path : Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(dir)) OpenWithOs(dir);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            _scanCts?.Cancel();
            _scanCts?.Dispose();
            _scanCts = null;
        }
        Ledger.Dispose();
    }
}
