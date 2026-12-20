using System.Globalization;
using System.Text.Json;
using CS2Clipper.Core.Config;
using CS2Clipper.Core.Data;
using CS2Clipper.Core.Demos;

namespace CS2Clipper.Core.Steam;

public sealed record SyncStatus(
    bool Running,
    int Checked,
    int Kept,
    int Discarded,
    int Expired,
    string Message,
    string? Error);

/// <summary>
/// Crawls forward from last known CSGO share code via Cloudflare Worker proxy (or direct Web API key),
/// resolves replay URLs through the native Steam GC session, stream-decompresses .dem.bz2,
/// runs the Leanest Value Gate, and discards low-value demos automatically.
/// </summary>
public sealed class MatchFetcherService
{
    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(10) };

    private readonly SteamSessionManager _steam;
    private readonly SecretStore _secrets;
    private readonly MatchLedgerStore _ledger;
    private readonly DemoTriageService _triage;
    private readonly object _gate = new();
    private CancellationTokenSource? _cts;
    private Task? _worker;
    private SyncStatus _status = new(false, 0, 0, 0, 0, "Idle", null);

    public event Action<TriageOutcome>? NotableHighlightFound;

    public SyncStatus CurrentStatus
    {
        get { lock (_gate) return _status; }
    }

    public MatchFetcherService(
        SteamSessionManager steam,
        SecretStore secrets,
        MatchLedgerStore ledger,
        DemoTriageService triage)
    {
        _steam = steam;
        _secrets = secrets;
        _ledger = ledger;
        _triage = triage;
    }

    public void StartSync(ulong steamId64, string? seedShareCode, AppSettings settings, string stagingDir)
    {
        Task worker;
        lock (_gate)
        {
            if (_status.Running)
                throw new InvalidOperationException("A match sync is already running.");
            // A previous worker can still be winding down (final games-played clear) after the
            // status flipped to not-running; never run two sync workers concurrently.
            if (_worker is { IsCompleted: false })
                throw new InvalidOperationException("The previous match sync is still finishing cleanup.");

            var cts = new CancellationTokenSource();
            _cts?.Dispose();
            _cts = cts;
            _status = new SyncStatus(true, 0, 0, 0, 0, "Starting match sync...", null);
            worker = Task.Run(() => RunSyncAsync(steamId64, seedShareCode, settings, stagingDir, cts.Token));
            _worker = worker;
        }

        // Retire the worker handle once it finishes so Cancel/StartSync never observe a stale task.
        _ = worker.ContinueWith(
            _ => RetireWorker(worker),
            CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously,
            TaskScheduler.Default);
    }

    /// <summary>
    /// Demos that triage discarded before coaching stats were persisted left no Coach data behind.
    /// While Valve still serves them (~30 days), download each again and re-triage it: triage
    /// persists the stats and re-applies the keep/discard gate. Failures never block the crawl.
    /// </summary>
    private async Task BackfillDiscardedCoachStatsAsync(
        ulong steamId64, AppSettings settings, string stagingDir, ValueGatePolicy policy, CancellationToken ct)
    {
        List<(string MatchId, string ShareCode)> pending;
        try
        {
            pending = _ledger.ListDiscardedMatchesMissingCoachStats(
                steamId64, DateTimeOffset.UtcNow.AddDays(-31).ToUnixTimeSeconds());
        }
        catch (Exception ex)
        {
            Diagnostics.AppLog.Warn($"Coach backfill query failed: {ex.Message}");
            return;
        }

        int done = 0;
        foreach (var (matchId, shareCode) in pending)
        {
            ct.ThrowIfCancellationRequested();
            done++;
            SetStatus(true, 0, 0, 0, 0, $"Coach backfill {done}/{pending.Count}: re-reading discarded match...");
            string? bz2Path = null, demPath = null;
            try
            {
                var decoded = ShareCodeCodec.Decode(shareCode);
                var matchList = await _steam.RequestMatchInfoAsync(decoded, ct);
                if (matchList == null) return; // GC unavailable: retry on the next sync.
                var info = matchList.Matches.FirstOrDefault(m => m.MatchId == decoded.MatchId);
                var demoUrl = info?.RoundStatsAll.LastOrDefault(rs => !string.IsNullOrEmpty(rs.Map) && rs.Map.Contains("http"))?.Map
                              ?? info?.RoundStatsLegacy?.Map;
                if (info == null || string.IsNullOrWhiteSpace(demoUrl) || !demoUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    continue;

                var demoFileName = DemoAnalyzer.CreateDemoFileName(decoded.MatchId, decoded.OutcomeId, decoded.Token);
                bz2Path = Path.Combine(stagingDir, $"{demoFileName}.bz2");
                demPath = Path.Combine(stagingDir, demoFileName);
                using (var resp = await Http.GetAsync(demoUrl, HttpCompletionOption.ResponseHeadersRead, ct))
                {
                    if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) continue;
                    resp.EnsureSuccessStatusCode();
                    await using var fs = File.Create(bz2Path);
                    await resp.Content.CopyToAsync(fs, ct);
                }
                await DemoTriageService.DecompressBzip2Async(bz2Path, demPath, ct);
                await _triage.TriageAsync(matchId, shareCode, "valve", info.MatchTime,
                    demPath, [steamId64], policy, settings.IncludeWarmup, demoFileName, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                Diagnostics.AppLog.Warn($"Coach backfill skipped {matchId}: {ex.Message}");
            }
            finally
            {
                try { if (bz2Path != null && File.Exists(bz2Path)) File.Delete(bz2Path); } catch { }
                // Triage moves kept demos away and deletes discarded ones; clean up on failure.
                try { if (demPath != null && File.Exists(demPath)) File.Delete(demPath); } catch { }
            }
        }
    }

    private async Task RunSyncAsync(ulong steamId64, string? seedShareCode, AppSettings settings, string stagingDir, CancellationToken ct)
    {
        int checkedCount = 0, kept = 0, discarded = 0, expired = 0;
        try
        {
            var sec = _secrets.Load();
            if (string.IsNullOrWhiteSpace(sec.MatchAuthCode))
                throw new InvalidOperationException("Missing Steam Match Authentication Code in Settings.");

            var currentCode = (!string.IsNullOrWhiteSpace(seedShareCode)
                ? seedShareCode.Trim()
                : _ledger.GetLastShareCode(steamId64)) ?? "";

            ValidateSeedShareCode(currentCode);

            var policy = ValueGatePolicy.FromSettings(settings);
            Directory.CreateDirectory(stagingDir);

            await BackfillDiscardedCoachStatsAsync(steamId64, settings, stagingDir, policy, ct);

            string? incompleteReason = null;
            while (!ct.IsCancellationRequested)
            {
                SetStatus(true, checkedCount, kept, discarded, expired, $"Checking next match after {currentCode[..10]}...");
                var nextCode = await GetNextShareCodeAsync(steamId64, sec.MatchAuthCode, currentCode, settings.ProxyUrl, sec.SteamWebApiKey, ct);
                if (IsCrawlComplete(nextCode, currentCode))
                {
                    // A valid seed is still a confirmed crawl position even when Valve has no
                    // newer match. Persist it so the first sync does not ask again after restart.
                    _ledger.UpsertAccount(steamId64, (uint)(steamId64 - Win32.SteamEnvironment.SteamId64Base),
                        sec.SteamUsername ?? steamId64.ToString(CultureInfo.InvariantCulture), currentCode);
                    break;
                }

                DecodedShareCode decoded;
                try
                {
                    decoded = ShareCodeCodec.Decode(nextCode);
                }
                catch (FormatException)
                {
                    // Never advance past an unreadable code: doing so could skip a valid match.
                    // Stop with an actionable error so the user can replace the seed or fix the
                    // proxy/API response instead of repeatedly failing without an explanation.
                    incompleteReason = "The API returned a malformed next share code. Sync stopped without advancing the saved position. Enter a different seed share code or fix the proxy/API response.";
                    break;
                }
                var matchId = DemoAnalyzer.CreateMatchId(decoded.MatchId, decoded.OutcomeId, decoded.Token);
                var demoFileName = DemoAnalyzer.CreateDemoFileName(decoded.MatchId, decoded.OutcomeId, decoded.Token);

                if (!_ledger.HasMatch(matchId))
                {
                    checkedCount++;
                    SetStatus(true, checkedCount, kept, discarded, expired, $"Querying CS2 GC for match {decoded.MatchId}...");
                    var matchList = await _steam.RequestMatchInfoAsync(decoded, ct);
                    if (matchList == null)
                    {
                        // Transient GC failure: do NOT advance the persisted position; stop here
                        // so this match is retried on the next sync instead of being skipped.
                        incompleteReason = $"GC timed out for match {decoded.MatchId}; will retry next sync.";
                        break;
                    }

                    // Validate the reply actually belongs to the requested match before using it.
                    var info = matchList.Matches.FirstOrDefault(m => m.MatchId == decoded.MatchId);
                    if (info == null)
                    {
                        incompleteReason = $"GC returned no data for match {decoded.MatchId}; will retry next sync.";
                        break;
                    }

                    var demoUrl = info.RoundStatsAll.LastOrDefault(rs => !string.IsNullOrEmpty(rs.Map) && rs.Map.Contains("http"))?.Map
                                  ?? info.RoundStatsLegacy?.Map;

                    if (string.IsNullOrWhiteSpace(demoUrl) || !demoUrl.StartsWith("http", StringComparison.OrdinalIgnoreCase))
                    {
                        expired++;
                        _ledger.UpsertMatch(new MatchRecord(matchId, steamId64, nextCode, "valve", info.MatchTime, "unknown", null, "expired", 0, 0, "[]", null, null));
                    }
                    else
                    {
                        var bz2Path = Path.Combine(stagingDir, $"{demoFileName}.bz2");
                        var demPath = Path.Combine(stagingDir, demoFileName);
                        try
                        {
                            SetStatus(true, checkedCount, kept, discarded, expired, $"Downloading match {decoded.MatchId}...");
                            using var resp = await Http.GetAsync(demoUrl, HttpCompletionOption.ResponseHeadersRead, ct);
                            if (resp.StatusCode == System.Net.HttpStatusCode.NotFound)
                            {
                                expired++;
                                _ledger.UpsertMatch(new MatchRecord(matchId, steamId64, nextCode, "valve", info.MatchTime, "unknown", null, "expired", 0, 0, "[]", null, null));
                            }
                            else
                            {
                                resp.EnsureSuccessStatusCode();
                                await using (var fs = File.Create(bz2Path))
                                {
                                    await resp.Content.CopyToAsync(fs, ct);
                                }

                                SetStatus(true, checkedCount, kept, discarded, expired, $"Decompressing & evaluating {decoded.MatchId}...");
                                await DemoTriageService.DecompressBzip2Async(bz2Path, demPath, ct);
                                try { File.Delete(bz2Path); } catch { }

                                var outcome = await _triage.TriageAsync(
                                    matchId, nextCode, "valve", info.MatchTime,
                                    demPath, [steamId64], policy, settings.IncludeWarmup, demoFileName, ct);

                                if (outcome.Kept)
                                {
                                    kept++;
                                    if (outcome.Gate.BestKills >= 4)
                                        NotableHighlightFound?.Invoke(outcome);
                                }
                                else discarded++;
                            }
                        }
                        catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                        catch (Exception ex)
                        {
                            // Transient download/decompression/parse failure: keep the persisted
                            // position unchanged and stop so the match is retried on the next sync.
                            incompleteReason = $"Failed to process match {decoded.MatchId}: {ex.Message} Will retry next sync.";
                            break;
                        }
                        finally
                        {
                            try { if (File.Exists(bz2Path)) File.Delete(bz2Path); } catch { }
                        }
                    }
                }

                // The match reached a definitive state (already in the ledger, expired, kept or
                // discarded). Only now is it safe to persist the crawl position; every transient
                // failure path above breaks out before this point and is retried on the next sync,
                // so a later success can never skip an earlier failed match.
                currentCode = nextCode;
                _ledger.UpsertAccount(steamId64, (uint)(steamId64 - Win32.SteamEnvironment.SteamId64Base),
                    sec.SteamUsername ?? steamId64.ToString(CultureInfo.InvariantCulture), currentCode);
            }

            SetStatus(false, checkedCount, kept, discarded, expired,
                incompleteReason == null
                    ? $"Sync complete: {kept} kept, {discarded} discarded, {expired} expired."
                    : $"Sync incomplete: {incompleteReason} ({kept} kept, {discarded} discarded, {expired} expired before pausing).",
                incompleteReason);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            SetStatus(false, checkedCount, kept, discarded, expired, "Sync cancelled.");
        }
        catch (Exception ex)
        {
            SetStatus(false, checkedCount, kept, discarded, expired, ex.Message, ex.Message);
        }
        finally
        {
            // Leave no Steam "In-Game" status behind once syncing stops (complete, failed, or cancelled).
            try { await _steam.ClearGamesPlayedAsync(CancellationToken.None); } catch { }
        }
    }

    /// <summary>Requests cancellation of the active sync; kept for existing callers. Does not block.</summary>
    public void Cancel()
    {
        CancellationTokenSource? cts;
        lock (_gate) cts = _cts;
        try { cts?.Cancel(); } catch { }
    }

    /// <summary>
    /// Cancels the active sync (if any) and asynchronously joins its worker, so callers can await
    /// quiescence without blocking a UI thread. Safe to call when idle or repeatedly.
    /// </summary>
    public async Task CancelAsync()
    {
        Task? worker;
        CancellationTokenSource? cts;
        lock (_gate)
        {
            cts = _cts;
            worker = _worker;
        }
        try { cts?.Cancel(); } catch { }
        if (worker == null)
            return;
        try
        {
            await worker;
        }
        catch
        {
            // The worker reports failures through CurrentStatus; never throw here.
        }
    }

    /// <summary>The currently running sync worker, if any; allows external join/await.</summary>
    public Task? ActiveSync
    {
        get { lock (_gate) return _worker; }
    }

    private void RetireWorker(Task worker)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_worker, worker))
                return;
            _worker = null;
            _cts?.Dispose();
            _cts = null;
        }
    }

    internal static bool IsCrawlComplete([System.Diagnostics.CodeAnalysis.NotNullWhen(false)] string? nextCode, string currentCode) =>
        string.IsNullOrWhiteSpace(nextCode) ||
        nextCode.Equals("n/a", StringComparison.OrdinalIgnoreCase) ||
        nextCode.Equals(currentCode, StringComparison.OrdinalIgnoreCase);

    internal static void ValidateSeedShareCode(string? shareCode)
    {
        if (string.IsNullOrWhiteSpace(shareCode))
            throw new InvalidOperationException("Provide one starting share code (CSGO-...) once so sync can crawl forward.");
        try
        {
            ShareCodeCodec.Decode(shareCode!.Trim());
        }
        catch (FormatException ex)
        {
            throw new InvalidOperationException(
                "The starting share code is invalid. Enter a complete CSGO-xxxxx-xxxxx-xxxxx-xxxxx-xxxxx code from this Steam account; the saved position was not advanced.",
                ex);
        }
    }

    internal static string? ParseNextShareCodeResponse(System.Net.HttpStatusCode statusCode, string content)
    {
        if (statusCode == System.Net.HttpStatusCode.PreconditionFailed)
            throw new InvalidOperationException(
                "Steam rejected the share code (HTTP 412): it is invalid or belongs to a different Steam account. " +
                "Use a valid code from this account's match history; a local demo filename cannot reconstruct the full outcome id. The saved position was not advanced.");
        if ((int)statusCode < 200 || (int)statusCode >= 300)
            throw new InvalidOperationException(
                $"Steam share-code request failed with HTTP {(int)statusCode} ({statusCode}). The saved position was not advanced.");

        try
        {
            using var doc = JsonDocument.Parse(content);
            if (doc.RootElement.TryGetProperty("nextcode", out var nc))
                return ReadNextCode(nc);
            if (doc.RootElement.TryGetProperty("result", out var res) && res.TryGetProperty("nextcode", out var rnc))
                return ReadNextCode(rnc);
            if (statusCode == System.Net.HttpStatusCode.Accepted)
                throw PendingShareCodeResponse();
            return null;
        }
        catch (JsonException ex)
        {
            if (statusCode == System.Net.HttpStatusCode.Accepted)
                throw PendingShareCodeResponse();
            throw new InvalidOperationException(
                "Steam returned an unreadable share-code response. The saved position was not advanced.", ex);
        }
    }

    private static InvalidOperationException PendingShareCodeResponse() => new(
        "Steam accepted the share-code request but returned no readable next-code result (HTTP 202). Retry sync later; the saved position was not advanced.");

    private static string? ReadNextCode(JsonElement code)
    {
        if (code.ValueKind == JsonValueKind.Null)
            return null;
        if (code.ValueKind == JsonValueKind.String)
            return code.GetString();
        throw new InvalidOperationException("Steam returned a malformed next share code. The saved position was not advanced.");
    }

    private static async Task<string?> GetNextShareCodeAsync(
        ulong steamId64,
        string matchAuthCode,
        string knownCode,
        string proxyUrl,
        string? directApiKey,
        CancellationToken ct)
    {
        string url;
        if (!string.IsNullOrWhiteSpace(proxyUrl))
        {
            var baseUrl = proxyUrl.TrimEnd('/');
            url = string.Create(CultureInfo.InvariantCulture, $"{baseUrl}/v1/next-share-code?steamid={steamId64}&steamidkey={Uri.EscapeDataString(matchAuthCode)}&knowncode={Uri.EscapeDataString(knownCode)}");
        }
        else if (!string.IsNullOrWhiteSpace(directApiKey))
        {
            url = string.Create(CultureInfo.InvariantCulture, $"https://api.steampowered.com/ICSGOPlayers_730/GetNextMatchSharingCode/v1?key={Uri.EscapeDataString(directApiKey)}&steamid={steamId64}&steamidkey={Uri.EscapeDataString(matchAuthCode)}&knowncode={Uri.EscapeDataString(knownCode)}");
        }
        else
        {
            throw new InvalidOperationException("Configure either the Cloudflare Worker Proxy URL or a personal Steam Web API Key in Settings.");
        }

        using var resp = await Http.GetAsync(url, ct);
        var content = await resp.Content.ReadAsStringAsync(ct);
        return ParseNextShareCodeResponse(resp.StatusCode, content);
    }

    private void SetStatus(bool running, int ch, int kept, int disc, int exp, string msg, string? err = null)
    {
        lock (_gate) _status = new SyncStatus(running, ch, kept, disc, exp, msg, err);
    }
}
