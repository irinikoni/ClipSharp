using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClipSharp.Core.Archive;
using ClipSharp.Core.Config;
using ClipSharp.Core.Data;
using ClipSharp.Core.Demos;
using ClipSharp.Core.Recording;
using ClipSharp.Core.Suite;
using ClipSharp.Core.Win32;

namespace ClipSharp.App;

/// <summary>
/// Resolves render requests against server-side parsed demo state and coordinates render
/// start/retry/cancel with archive-root bundle lifetime. Client-echoed highlight fields are
/// never trusted for paths, ticks, or player identity.
/// </summary>
internal sealed class RenderService
{
    private readonly AppServiceRegistry _registry;
    private readonly ScanService _scan;
    private readonly EncoderProvider _encoders;

    private sealed record RenderResolution(List<RenderRequestItem> Items, Cs2BetaBranch? Acquisition);

    internal RenderService(AppServiceRegistry registry, ScanService scan, EncoderProvider encoders)
    {
        _registry = registry;
        _scan = scan;
        _encoders = encoders;
    }

    internal RenderQueueSnapshot GetSnapshot() => _registry.CurrentBundle.Queue.GetSnapshot();

    internal RenderQueueSnapshot GetSnapshotExclusive() => _registry.GetRenderSnapshot();

    private RenderResolution ResolveRenderItems(JsonElement args, ServicesBundle svc, AppSettings settings)
    {
        var requested = JsonSerializer.Deserialize(args.GetProperty("items").GetRawText(), CoreJsonContext.Default.ListRenderRequestItem) ?? [];
        if (requested.Count == 0)
            throw new InvalidOperationException("No highlights selected.");

        List<ParsedMatch> matches = _scan.GetParsedMatches();

        // Recreate highlights from parsed server state rather than trusting mutable DTO fields
        // echoed by JavaScript. IDs are stable (match/round/player), while paths, ticks, and
        // player identity always come from the parsed demo.
        var serverHighlights = new Dictionary<string, HighlightItem>(StringComparer.OrdinalIgnoreCase);
        var steamPath = SteamEnvironment.FindSteamPath();
        var liveCsgo = SteamEnvironment.FindCsgoDir(steamPath, settings.CsgoDirOverride);
        var branches = SteamEnvironment.DetectCs2BetaBranches(steamPath);
        foreach (var match in matches)
        {
            if (!File.Exists(match.DemoPath)) continue;
            var status = svc.Router.ClassifyStatus(match.NetworkProtocol, liveCsgo, branches, settings.ExtraArchivedBuilds);
            var maxTick = match.PlaybackTicks > 0 ? match.PlaybackTicks : 0;
            foreach (var highlight in DemoAnalyzer.ExtractHighlights(
                match, null, minKills: 1, settings.LeadSec, settings.TailSec, status,
                settings.SmartTrim, settings.AutoCutDeadTime))
            {
                var nudge = settings.GetHighlightNudge(highlight.Id);
                var effective = nudge != null && (nudge.PreDeltaS != 0.0 || nudge.PostDeltaS != 0.0)
                    ? DemoAnalyzer.ApplyHighlightNudge(
                        highlight,
                        nudge.PreDeltaS,
                        nudge.PostDeltaS,
                        maxTick > 0 ? maxTick : Math.Max(highlight.EndTick, highlight.StartTick + 1))
                    : highlight;
                serverHighlights[effective.Id] = effective;
            }
        }

        var resolved = new List<RenderRequestItem>();
        foreach (var item in requested)
        {
            if (item.Highlight == null || string.IsNullOrWhiteSpace(item.Highlight.Id))
                throw new InvalidOperationException("Every render item must identify a scanned highlight.");
            if (!serverHighlights.TryGetValue(item.Highlight.Id.Trim(), out var highlight))
                throw new InvalidOperationException($"Highlight '{item.Highlight.Id}' is no longer available. Rescan the demo and try again.");
            if (item.Variants == null || item.Variants.Count == 0)
                throw new InvalidOperationException("Select at least one render variant.");
            var variants = item.Variants
                .Select(v => v?.Trim() ?? "")
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (variants.Any(v => !VariantDefinitions.All.Any(d => d.Id.Equals(v, StringComparison.OrdinalIgnoreCase))))
                throw new InvalidOperationException("The render request contains an unknown variant.");
            resolved.Add(new RenderRequestItem { Highlight = highlight, Variants = variants });
        }

        return new RenderResolution(resolved, FindAcquisitionTarget(resolved, branches));
    }

    internal static Cs2BetaBranch? FindAcquisitionTarget(
        IEnumerable<RenderRequestItem> items,
        IReadOnlyList<Cs2BetaBranch>? branches)
    {
        foreach (var item in items)
        {
            var highlight = item.Highlight;
            if (highlight?.NetworkProtocol is not { } protocol || IsBuildReady(highlight.ProtocolStatus))
                continue;
            var target = GuidedAcquisitionPlanner.FindClosestCompatibleBranch(protocol, branches);
            if (target != null)
                return target;
        }
        return null;
    }

    private static bool IsBuildReady(string? status) =>
        status is "live_ready" or "anchor_ready" or "overlay_ready";

    internal static AppSettings ApplyRequestOverrides(AppSettings current, JsonElement args)
    {
        if (args.ValueKind == JsonValueKind.Object &&
            args.TryGetProperty("disable_auto_cut", out var disable) &&
            disable.ValueKind == JsonValueKind.True)
        {
            var next = current.Clone();
            next.AutoCutDeadTime = false;
            return next;
        }
        return current;
    }

    internal static string AcquisitionKey(Cs2BetaBranch target) =>
        string.Create(CultureInfo.InvariantCulture, $"{target.Protocol}:{target.Name}");

    internal static bool WasAcquisitionAttempted(JsonElement args, Cs2BetaBranch target)
    {
        if (!args.TryGetProperty("acquisition_attempts", out var attempts) || attempts.ValueKind != JsonValueKind.Array)
            return false;
        var key = AcquisitionKey(target);
        foreach (var attempt in attempts.EnumerateArray())
            if (attempt.ValueKind == JsonValueKind.String &&
                string.Equals(attempt.GetString(), key, StringComparison.OrdinalIgnoreCase))
                return true;
        return false;
    }

    private static JsonObject AcquisitionRequired(Cs2BetaBranch target, bool alreadyAttempted = false) => new()
    {
        ["started"] = false,
        ["acquisition_required"] = true,
        ["already_attempted"] = alreadyAttempted,
        ["branch_name"] = target.Name,
        ["protocol"] = target.Protocol,
        ["mode"] = "automatic",
        ["message"] = alreadyAttempted
            ? $"The snapshot for CS2 {target.Name} finished but is not routable. Rescan the demo and check the archived build before retrying."
            : $"CS2 {target.Name} (protocol {target.Protocol}) is required. Preparing an automatic nearest-pack delta; rendering will resume after verification.",
    };

    /// <summary>
    /// Shared guard for every user-started render: a CS2 the user is playing is never touched
    /// unless they confirmed closing it (<c>allow_close_cs2</c>); otherwise throws CS2_RUNNING.
    /// </summary>
    private async Task EnsureCs2AvailableAsync(JsonElement args)
    {
        bool allowClose = AllowsClosingCs2(args);
        // Our own persistent render session (kept open for fast re-takes) must not trigger
        // the close-and-reopen modal; only a foreign CS2 process does.
        var bundle = _registry.CurrentBundle;
        bool ownSessionOpen = bundle.Queue.HasOpenSession && !bundle.Queue.IsForeignCs2Running();
        if (SteamEnvironment.IsCs2Running() && (!ownSessionOpen || allowClose))
        {
            if (!allowClose)
                throw new InvalidOperationException("CS2_RUNNING");
            if (bundle.Queue.HasOpenSession)
                await bundle.Queue.CloseOpenSessionAsync("render requested with allow_close_cs2", null);
            await SteamEnvironment.CloseCs2Async();
            if (SteamEnvironment.IsCs2Running())
                throw new InvalidOperationException("CS2 could not be closed safely; no render was started.");
        }
    }

    internal static bool AllowsClosingCs2(JsonElement args) =>
        args.ValueKind == JsonValueKind.Object &&
        args.TryGetProperty("allow_close_cs2", out var allow) &&
        allow.ValueKind == JsonValueKind.True;

    internal async Task<JsonObject> StartAsync(JsonElement args)
    {
        await EnsureCs2AvailableAsync(args);

        while (true)
        {
            var svc = _registry.CurrentBundle;
            var settings = ApplyRequestOverrides(_registry.Settings.Current, args);
            var resolution = ResolveRenderItems(args, svc, settings);
            var disableAutoCut = args.ValueKind == JsonValueKind.Object &&
                                 args.TryGetProperty("disable_auto_cut", out var disable) &&
                                 disable.ValueKind == JsonValueKind.True;
            foreach (var item in resolution.Items)
                item.DisableAutoCut = disableAutoCut;
            // Fail before acquiring a large checkpoint if the render dependencies are unusable.
            var ff = _registry.Dependencies.FindFfmpeg();
            var enc = _encoders.Get(ff, _registry.Settings.Current.GpuEncode);
            if (resolution.Acquisition is { } target)
            {
                // The client sends keys already attempted by this render batch. Reject a repeat
                // before reserving/starting another worker that the UI would not track.
                if (WasAcquisitionAttempted(args, target))
                    return AcquisitionRequired(target, alreadyAttempted: true);

                var running = svc.Guided.CurrentStatus;
                if (running.Running && running.TargetProtocol == target.Protocol &&
                    string.Equals(running.BranchName, target.Name, StringComparison.OrdinalIgnoreCase))
                    return AcquisitionRequired(target);

                // Resolution does file I/O outside the gate. If settings swapped the bundle
                // meanwhile, the reservation helper returns false and we resolve against the new one.
                if (!_registry.StartReservedOperation(svc,
                    () => svc.Guided.StartAutomatic(target.Name, target.Protocol, _registry.Settings.Current.CsgoDirOverride),
                    () => svc.Guided.Completion))
                    continue;
                return AcquisitionRequired(target);
            }

            var items = resolution.Items;
            if (!_registry.StartReservedOperation(svc, () => svc.Queue.StartBatch(items, settings, enc), () => svc.Queue.Completion))
                continue;
            return new JsonObject { ["started"] = true };
        }
    }

    internal static HighlightItem BuildDeathClipHighlight(
        ParsedMatch parsed,
        ulong steamId64,
        int round,
        int tick,
        string protocolStatus)
    {
        double tickrate = double.IsFinite(parsed.TickRate) && parsed.TickRate > 0 ? parsed.TickRate : 64.0;
        int maxTick = parsed.PlaybackTicks > 0 ? parsed.PlaybackTicks : Math.Max(tick + (int)Math.Round(tickrate), 1);
        int startTick = Math.Max(0, tick - (int)Math.Round(4.0 * tickrate));
        int endTick = Math.Min(maxTick, tick + (int)Math.Round(1.0 * tickrate));
        if (endTick <= startTick)
        {
            endTick = Math.Min(maxTick, Math.Max(startTick + 1, tick + 1));
            if (endTick <= startTick)
                startTick = Math.Max(0, endTick - 1);
        }

        var player = parsed.Players.FirstOrDefault(p => p.SteamId64 == steamId64);
        double dur = Math.Round((endTick - startTick) / tickrate, 1);
        return new HighlightItem
        {
            Id = string.Create(CultureInfo.InvariantCulture, $"{parsed.MatchId}_death_r{round}_{steamId64}_{tick}"),
            MatchId = parsed.MatchId,
            DemoPath = parsed.DemoPath,
            Map = parsed.MapName,
            MapDisplay = parsed.MapDisplay,
            NetworkProtocol = parsed.NetworkProtocol,
            ProtocolStatus = protocolStatus,
            Mtime = parsed.MtimeUnix,
            MtimeStr = parsed.MtimeStr,
            Round = round,
            Label = string.Create(CultureInfo.InvariantCulture, $"Death R{round}"),
            PlayerName = player?.Name ?? steamId64.ToString(CultureInfo.InvariantCulture),
            PlayerSteamId64 = steamId64,
            PlayerAccountId = player?.AccountId ?? 0,
            PlayerSpecSlot = player?.SpecSlot ?? 1,
            KillsCount = 0,
            HsCount = 0,
            Weapons = [],
            Tags = ["REVIEW"],
            SuggestedVariants = ["review"],
            FirstKillTick = tick,
            LastKillTick = tick,
            StartTick = startTick,
            EndTick = endTick,
            SpanS = dur,
            EstDurationS = dur,
            TickRate = tickrate,
            Score = 0,
            Kills = [],
            Segments = [new ClipSegment(startTick, endTick)],
            HasDeadTimeCut = false,
        };
    }

    internal static JsonObject BuildDeathClipEvent(
        string? matchId,
        string? steamId64,
        int round,
        int tick,
        string status,
        string message,
        string? switchTab = null,
        string? variant = null)
    {
        var obj = new JsonObject
        {
            ["event_type"] = "suite:render_death_clip",
            ["match_id"] = matchId,
            ["steamid64"] = steamId64,
            ["round"] = round,
            ["tick"] = tick,
            ["status"] = status,
            ["message"] = message,
        };
        if (switchTab != null) obj["switch_tab"] = switchTab;
        if (variant != null) obj["variant"] = variant;
        return obj;
    }

    internal async Task<JsonObject> StartDeathClipAsync(
        SuiteActionDto? action,
        Action<string>? statusNotice = null,
        CancellationToken ct = default)
    {
        if (action == null ||
            action.Action != SuiteProtocol.RenderDeathClipAction ||
            !SuiteActionValidator.IsSafeMatchId(action.MatchId) ||
            !SuiteActionValidator.IsValidSteamId64(action.SteamId64) ||
            action.Round is not >= 0 ||
            action.Tick is not >= 0 ||
            !ulong.TryParse(action.SteamId64, NumberStyles.None, CultureInfo.InvariantCulture, out var steamId64) ||
            steamId64 == 0)
        {
            return BuildDeathClipEvent(
                action?.MatchId,
                action?.SteamId64,
                action?.Round ?? 0,
                action?.Tick ?? 0,
                "error",
                "Invalid death clip request parameters.");
        }

        var matchId = action.MatchId!;
        var round = action.Round!.Value;
        var tick = action.Tick!.Value;

        JsonObject Fail(string msg) =>
            BuildDeathClipEvent(matchId, action.SteamId64, round, tick, "error", msg);

        var svc = _registry.CurrentBundle;
        if (svc.Queue.IsRunning)
            return Fail("A render batch is already running. Wait for it to finish before rendering a death clip.");

        bool ownSessionOpen = svc.Queue.HasOpenSession && !svc.Queue.IsForeignCs2Running();
        if (SteamEnvironment.IsCs2Running() && !ownSessionOpen)
            return Fail("CS2 is already running. Close CS2 before rendering a death clip (ClipSharp will not kill a running game).");

        var ff = _registry.Dependencies.FindFfmpeg();
        if (string.IsNullOrWhiteSpace(ff))
            return Fail("FFmpeg is not installed. Run Setup before rendering a death clip.");

        var parsed = _scan.GetParsedMatches()
            .FirstOrDefault(m => string.Equals(m.MatchId, matchId, StringComparison.OrdinalIgnoreCase));
        var ledgerMatch = _registry.Ledger.GetMatch(matchId);

        string? demoPath = null;
        if (parsed != null && !string.IsNullOrWhiteSpace(parsed.DemoPath) && File.Exists(parsed.DemoPath))
            demoPath = parsed.DemoPath;
        else if (ledgerMatch != null && !string.IsNullOrWhiteSpace(ledgerMatch.DemPath) && File.Exists(ledgerMatch.DemPath))
            demoPath = ledgerMatch.DemPath;

        // Task 9 note: FinalizeMatchRenderCore clears matches.dem_path to NULL after vaulting,
        // so always check ledgerMatch.VaultPath whenever the raw .dem is missing on disk.
        if (demoPath == null && ledgerMatch != null && !string.IsNullOrWhiteSpace(ledgerMatch.VaultPath))
        {
            var protoDir = ledgerMatch.NetworkProtocol is > 0
                ? ledgerMatch.NetworkProtocol.Value.ToString(CultureInfo.InvariantCulture)
                : "unknown";
            try
            {
                demoPath = await _registry.WithReservedOperationAsync(s =>
                {
                    var targetDir = Path.Combine(s.Pool.DemosDir, protoDir);
                    var existingRestored = !string.IsNullOrWhiteSpace(ledgerMatch.VaultOrigName) &&
                                           MatchLedgerStore.IsSafeVaultOrigName(ledgerMatch.VaultOrigName)
                        ? Path.Combine(targetDir, ledgerMatch.VaultOrigName)
                        : null;
                    if (existingRestored != null && File.Exists(existingRestored))
                        return Task.FromResult(existingRestored);
                    statusNotice?.Invoke($"Restoring {matchId} from vault for review clip...");
                    return s.Vault.RestoreAsync(matchId, targetDir, ct);
                }).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return Fail($"Could not restore demo from vault: {ex.Message}");
            }
        }

        if (demoPath == null || !File.Exists(demoPath))
            return Fail($"Demo for match '{matchId}' is not available on disk or in the vault.");

        if (parsed == null || !string.Equals(parsed.DemoPath, demoPath, StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                statusNotice?.Invoke($"Parsing demo for Death R{round}...");
                parsed = await _registry.Analyzer.ParseAsync(demoPath, _registry.Settings.Current.IncludeWarmup, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return Fail($"Could not parse demo '{Path.GetFileName(demoPath)}': {ex.Message}");
            }
        }

        if (!parsed.Players.Any(p => p.SteamId64 == steamId64))
            return Fail("Selected player was not found in this demo.");

        if (parsed.Rounds.Count > 0 && !parsed.Rounds.Any(r => r.Round == round))
            return Fail($"Round R{round} was not found in this demo.");

        int maxTick = parsed.PlaybackTicks > 0 ? parsed.PlaybackTicks : 0;
        if (maxTick > 0 && tick > maxTick)
            return Fail($"Death tick {tick} is past the end of this demo ({maxTick}).");

        svc = _registry.CurrentBundle;

        var settings = _registry.Settings.Current;
        var steamPath = SteamEnvironment.FindSteamPath();
        var liveCsgo = SteamEnvironment.FindCsgoDir(steamPath, settings.CsgoDirOverride);
        var branches = SteamEnvironment.DetectCs2BetaBranches(steamPath);
        var status = svc.Router.ClassifyStatus(parsed.NetworkProtocol, liveCsgo, branches, settings.ExtraArchivedBuilds);
        if (!IsBuildReady(status))
            return Fail($"CS2 build for protocol {parsed.NetworkProtocol?.ToString(CultureInfo.InvariantCulture) ?? "?"} is not ready ({status}). Prepare it in Archive first.");

        var reviewHighlight = BuildDeathClipHighlight(parsed, steamId64, round, tick, status);
        var requestItem = new RenderRequestItem
        {
            Highlight = reviewHighlight,
            Variants = ["review"],
            DisableAutoCut = true,
            SkipMatchFinalization = true,
        };
        var reviewSettings = settings.Clone();
        reviewSettings.DeleteDemoAfterRender = false;
        var enc = _encoders.Get(ff, reviewSettings.GpuEncode);

        try
        {
            if (!_registry.StartReservedOperation(
                svc,
                () =>
                {
                    if (svc.Queue.IsRunning)
                        throw new InvalidOperationException("A render batch is already running. Wait for it to finish before rendering a death clip.");
                    bool sessionOpen = svc.Queue.HasOpenSession && !svc.Queue.IsForeignCs2Running();
                    if (SteamEnvironment.IsCs2Running() && !sessionOpen)
                        throw new InvalidOperationException("CS2 is already running. Close CS2 before rendering a death clip (ClipSharp will not kill a running game).");
                    svc.Queue.StartBatch([requestItem], reviewSettings, enc);
                },
                () => svc.Queue.Completion))
            {
                return Fail("Archive root changed while preparing the death clip. Try again.");
            }
        }
        catch (InvalidOperationException ex)
        {
            return Fail(ex.Message);
        }

        return BuildDeathClipEvent(
            matchId,
            action.SteamId64,
            round,
            tick,
            "started",
            $"Rendering Death R{round} (review, no blur, ~25s cold · ~10s warm).",
            switchTab: "clips",
            variant: "review");
    }

    internal async Task<JsonObject> RetryFailedAsync(JsonElement args)
    {
        if (_registry.CurrentBundle.Queue.GetLastFailedItems().Count == 0)
            throw new InvalidOperationException("No failed jobs to retry.");
        await EnsureCs2AvailableAsync(args);

        while (true)
        {
            var svc = _registry.CurrentBundle;
            var failed = svc.Queue.GetLastFailedItems();
            if (failed.Count == 0)
                throw new InvalidOperationException("No failed jobs to retry.");
            var ff = _registry.Dependencies.FindFfmpeg();
            var enc = _encoders.Get(ff, _registry.Settings.Current.GpuEncode);
            if (!_registry.StartReservedOperation(svc, () => svc.Queue.StartBatch(failed, _registry.Settings.Current, enc), () => svc.Queue.Completion))
                continue;
            return new JsonObject { ["started"] = true, ["count"] = failed.Count };
        }
    }

    internal async Task<JsonObject> CancelAsync()
    {
        var svc = _registry.CurrentBundle;
        svc.Queue.Cancel();
        // When no batch is running, Cancel also closes an idle persistent session
        // (the render panel's Close button doubles as "close the kept-open CS2").
        bool closedSession = false;
        if (!svc.Queue.IsRunning && svc.Queue.HasOpenSession)
        {
            await svc.Queue.CloseOpenSessionAsync("cancelled from render panel", null);
            closedSession = true;
        }
        return new JsonObject { ["cancelled"] = true, ["session_closed"] = closedSession };
    }
}
