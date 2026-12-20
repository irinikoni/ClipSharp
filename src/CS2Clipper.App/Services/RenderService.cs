using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CS2Clipper.Core.Archive;
using CS2Clipper.Core.Config;
using CS2Clipper.Core.Demos;
using CS2Clipper.Core.Recording;
using CS2Clipper.Core.Win32;

namespace CS2Clipper.App;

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
            foreach (var highlight in DemoAnalyzer.ExtractHighlights(
                match, null, minKills: 1, settings.LeadSec, settings.TailSec, status,
                settings.SmartTrim, settings.AutoCutDeadTime))
                serverHighlights[highlight.Id] = highlight;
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

    internal async Task<JsonObject> StartAsync(JsonElement args)
    {
        bool allowClose = args.TryGetProperty("allow_close_cs2", out var ac) && ac.GetBoolean();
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

    internal JsonObject RetryFailed()
    {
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
