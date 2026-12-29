using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using ClipSharp.Core.Config;
using ClipSharp.Core.Diagnostics;
using ClipSharp.Core.Recording;
using ClipSharp.Core.Suite;
using ClipSharp.Core.Win32;

namespace ClipSharp.App;

/// <summary>
/// Public window-facing adapter and thin IPC router. Feature state and behavior live in the
/// AppServiceRegistry and feature services; this type only constructs them, dispatches JSON
/// requests, and preserves the window/disposal surface used by MainWindow.
/// </summary>
public sealed class IpcBridge : IDisposable
{
    private readonly AppServiceRegistry _registry;
    private readonly SettingsService _settings;
    private readonly ScanService _scan;
    private readonly ReplayImportService _replayImport;
    private readonly RenderService _render;
    private readonly ArchiveService _archive;
    private readonly StatusService _status;
    private readonly DependencyIpcService _dependencies;
    private readonly ClipService _clips;
    private readonly SteamService _steam;
    private readonly DialogService _dialogs;
    private readonly AutoSyncService _autoSync;
    private readonly GsiService _gsi;
    private readonly DiscordWebhookService _webhook;
    private readonly Action _closeWindow;
    private readonly Action? _dragWindow;
    private readonly Action? _dragTopEdge;
    private readonly Action? _dragTopLeft;
    private readonly Action? _dragTopRight;
    private readonly Action? _minimizeToTray;
    private readonly Action? _minimizeWindow;
    private readonly Action? _toggleMaximizeWindow;
    private const string CoachGitHubUrl = "https://github.com/irinikoni/CoachSharp";

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern IntPtr FindWindowW(string? cls, string? title);
    [DllImport("user32.dll")] private static extern bool ShowWindow(IntPtr hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr hwnd);

    private readonly Action? _onSuiteReady;
    private readonly Func<bool>? _isMaximized;

    public string OutputDir => _registry.OutputDir;
    public AppSettings CurrentSettings => _registry.CurrentSettings;
    public string ThumbsDir => _registry.ThumbsDir;
    public bool HasOpenRenderSession => _registry.RenderSessions.HasActiveSession;

    public Task CloseRenderSessionAsync() =>
        _registry.RenderSessions.CloseAsync("tray menu", msg => AppLog.Warn(msg));

    public IpcBridge(
        Func<IntPtr> getHwnd,
        Func<Func<string?>, string?> invokeUiString,
        Action closeWindow,
        Action<string> onOutputDirChanged,
        Action<string, string> notify,
        bool recoveredConfigWarning,
        Action? dragWindow = null,
        Action? dragTopEdge = null,
        Action? dragTopLeft = null,
        Action? dragTopRight = null,
        Action? minimizeWindow = null,
        Action? minimizeToTray = null,
        Action? toggleMaximizeWindow = null,
        Func<bool>? isMaximized = null,
        Action? onSuiteReady = null)
    {
        _closeWindow = closeWindow;
        _dragWindow = dragWindow;
        _dragTopEdge = dragTopEdge;
        _dragTopLeft = dragTopLeft;
        _dragTopRight = dragTopRight;
        _minimizeWindow = minimizeWindow;
        _minimizeToTray = minimizeToTray;
        _toggleMaximizeWindow = toggleMaximizeWindow;
        _isMaximized = isMaximized;
        _onSuiteReady = onSuiteReady;
        _registry = new AppServiceRegistry(notify, onOutputDirChanged, recoveredConfigWarning);
        _settings = new SettingsService(_registry);
        _scan = new ScanService(_registry);
        _replayImport = new ReplayImportService(_registry, _scan);
        var encoders = new EncoderProvider();
        _render = new RenderService(_registry, _scan, encoders);
        _archive = new ArchiveService(_registry, _settings, _scan, getHwnd, invokeUiString);
        _autoSync = new AutoSyncService(_registry);
        _gsi = new GsiService(_registry, _autoSync, notify);
        _webhook = new DiscordWebhookService(_registry, _settings, notify);
        _status = new StatusService(_registry, encoders, _gsi);
        _dependencies = new DependencyIpcService(_registry);
        _clips = new ClipService(_registry, getHwnd, invokeUiString);
        _steam = new SteamService(_registry, _settings, invokeUiString);
        _dialogs = new DialogService(_scan, getHwnd, invokeUiString);
        if (_registry.CurrentSettings.LaunchOnBoot)
            StartupRegistration.Apply(true);
        _registry.StartStartup();
        _replayImport.Start();
        _autoSync.Start();
        _gsi.Start();
    }

    public void TriggerBackgroundSync() => _autoSync.TriggerNow();

    public RenderQueueSnapshot GetRenderSnapshot() => _render.GetSnapshotExclusive();

    public void SaveWindowBounds(int left, int top, int width, int height)
        => _registry.SaveWindowBounds(left, top, width, height);

    public Task<string> HandleDroppedFilesAsync(string[] paths)
        => _dialogs.HandleDroppedFilesAsync(paths);

    public async Task<string> HandleMessageAsync(string rawJson)
    {
        string reqId = "";
        try
        {
            _registry.ThrowIfDisposed();
            var request = IpcProtocol.Parse(rawJson, id => reqId = id);
            JsonNode? result = await DispatchAsync(request.Method, request.Params);
            return IpcProtocol.Success(reqId, result);
        }
        catch (Exception ex)
        {
            if (ex.Message != "CS2_RUNNING")
                AppLog.Error($"IPC error ({reqId})", ex);
            return IpcProtocol.Error(reqId, ex);
        }
    }

    private async Task<JsonNode?> DispatchAsync(string method, JsonElement args)
    {
        JsonNode? result = method switch
        {
            "status.get" => _status.Build(),
            "deps.plan" => await _dependencies.GetPlanAsync(),
            "deps.install" => _dependencies.StartInstall(args),
            "deps.progress" => _dependencies.GetProgress(),
            "settings.save" => _settings.Save(args),
            "settings.reset" => _settings.Reset(),
            "highlight.set_nudge" => _settings.SetHighlightNudge(args),
            "dialog.browse" => await _dialogs.BrowseAsync(args),
            "scan.start" => _scan.StartScan(args),
            "scan.status" => _scan.GetStatus(args),
            "render.start" => await _render.StartAsync(args),
            "render.retryFailed" => await _render.RetryFailedAsync(args),
            "render.status" => JsonSerializer.SerializeToNode(_render.GetSnapshot(), CoreJsonContext.Default.RenderQueueSnapshot),
            "render.cancel" => await _render.CancelAsync(),
            "clips.list" => await _clips.ListAsync(),
            "clips.discord" => await _clips.CreateDiscordCopyAsync(args),
            "clips.trim" => await _clips.TrimAsync(args),
            "clips.delete" => _clips.Delete(args),
            "clips.openFolder" => _clips.OpenFolder(args),
            "clips.copy" => await _clips.CopyToClipboardAsync(args),
            "clips.showKeys" => _clips.SetShowKeys(args),
            "clips.discordSend" => await _webhook.SendClipAsync(args),
            "integrations.webhook.save" => _webhook.SaveWebhook(args),
            "integrations.webhook.test" => await _webhook.TestAsync(),
            "gsi.status" => StatusService.BuildGsiNode(_gsi.GetStatus()),
            "shell.openUrl" => OpenExternalUrl(args),
            "steam.qr.start" => _steam.StartQrLogin(),
            "steam.qr.status" => IpcJson.ToNode(_steam.QrState),
            "steam.logout" => _steam.Logout(),
            "steam.auth.save" => _steam.SaveAuthSecrets(args),
            "steam.openCs2" => _steam.OpenCs2InSteam(),
            "sync.start" => _steam.StartSync(args),
            "sync.status" => IpcJson.ToNode(_steam.GetSyncStatus()),
            "sync.cancel" => _steam.CancelSync(),
            "ledger.list" => _steam.ListLedger(),
            "archive.packs.list" => _archive.ListPacks(),
            "archive.branches.list" => _archive.ListBranches(),
            "archive.guided.start" => _archive.StartGuidedSnapshot(args),
            "archive.automatic.start" => _archive.StartAutomaticSnapshot(args),
            "archive.automatic.confirm" => _archive.ConfirmAutomaticSnapshot(),
            "archive.guided.status" => IpcJson.ToNode(_archive.GuidedStatus),
            "archive.guided.skip" => _archive.SkipGuidedSnapshot(),
            "archive.guided.cancel" => _archive.CancelGuidedSnapshot(),
            "archive.snapshot.live" => _archive.SnapshotLiveCs2Now(),
            "archive.extra.add" => _archive.AddExtraArchivedBuild(),
            "archive.extra.remove" => _archive.RemoveExtraArchivedBuild(args),
            "archive.build.delete" => _archive.DeleteArchivedBuild(args),
            "archive.usage" => _archive.GetUsage(),
            "archive.gc" => _archive.RunPoolGc(),
            "archive.health.scan" => await _archive.ScanHealthAsync(),
            "archive.health.repair" => await _archive.RepairHealthAsync(),
            "archive.move_same_volume" => _archive.MoveArchiveSameVolume(args),
            "vault.list" => _archive.ListVault(),
            "vault.compress" => await _archive.VaultDemoAsync(args),
            "vault.compress_bulk" => await _archive.VaultNonHighlightsAsync(),
            "vault.restore" => await _archive.RestoreVaultedDemoAsync(args),
            "window.drag" => RunWindowAction(_dragWindow),
            "window.dragTop" => RunWindowAction(_dragTopEdge),
            "window.dragTopLeft" => RunWindowAction(_dragTopLeft),
            "window.dragTopRight" => RunWindowAction(_dragTopRight),
            "window.minimize" => RunWindowAction(_minimizeWindow),
            "window.minimizeToTray" => RunWindowAction(_minimizeToTray),
            "window.toggleMaximize" => RunWindowAction(_toggleMaximizeWindow),
            "window.getState" => new JsonObject { ["maximized"] = _isMaximized?.Invoke() ?? false },
            "suite.ready" => RunWindowAction(_onSuiteReady),
            "suite.coach_status" => BuildCoachStatus(),
            "suite.open_coach" => OpenCoachOrGitHub(args),
            "window.close" => Shutdown(),
            _ => throw new InvalidOperationException($"Unknown IPC method: {method}"),
        };
        return result;
    }

    private static JsonObject RunWindowAction(Action? action)
    {
        action?.Invoke();
        return new JsonObject { ["ok"] = true };
    }

    private static JsonObject OpenExternalUrl(JsonElement args)
    {
        var raw = args.TryGetProperty("url", out var u) ? u.GetString()?.Trim() : null;
        if (string.IsNullOrEmpty(raw) || !Uri.TryCreate(raw, UriKind.Absolute, out var uri))
            throw new ArgumentException("Invalid URL.");
        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(uri.Scheme, "steam", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Only https:// and steam:// links are allowed.");
        System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(uri.AbsoluteUri) { UseShellExecute = true });
        return new JsonObject { ["ok"] = true };
    }

    private JsonObject Shutdown()
    {
        _closeWindow();
        return new JsonObject { ["ok"] = true };
    }

    internal bool IsAllowedDemoPath(string? demoPath)
    {
        if (!SuiteActionValidator.IsSafeDemoPath(demoPath))
            return false;

        string full;
        try { full = Path.GetFullPath(demoPath!); }
        catch { return false; }

        foreach (var match in _scan.GetParsedMatches())
        {
            if (string.IsNullOrWhiteSpace(match.DemoPath)) continue;
            try
            {
                if (string.Equals(Path.GetFullPath(match.DemoPath), full, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            catch { }
        }

        var bundle = _registry.CurrentBundle;
        var roots = new List<string> { bundle.Pool.DemosDir, bundle.Pool.ArchiveRoot };
        try
        {
            var csgoDir = SteamEnvironment.FindCsgoDir(SteamEnvironment.FindSteamPath(), _registry.CurrentSettings.CsgoDirOverride);
            if (!string.IsNullOrWhiteSpace(csgoDir))
                roots.Add(Path.Combine(csgoDir, "replays"));
        }
        catch { }

        foreach (var root in roots)
        {
            if (!string.IsNullOrWhiteSpace(root) && SuiteActionValidator.IsSafeDemoPath(demoPath, root))
                return true;
        }
        return false;
    }

    internal JsonObject? HandleSuiteAction(SuiteActionDto? action) =>
        HandleSuiteActionAsync(action).GetAwaiter().GetResult();

    internal async Task<JsonObject?> HandleSuiteActionAsync(
        SuiteActionDto? action,
        Action<JsonObject>? onProgress = null,
        CancellationToken ct = default)
    {
        if (action == null || !SuiteActionValidator.IsValidAction(action.Action))
            return null;
        if (action.Round is < 0 || action.Tick is < 0)
            return null;
        if (action.MatchId is not null && !SuiteActionValidator.IsSafeMatchId(action.MatchId))
            return null;
        if (action.SteamId64 is not null && !SuiteActionValidator.IsValidSteamId64(action.SteamId64))
            return null;

        string? safeDemoPath = null;
        if (action.DemoPath is not null)
        {
            if (!IsAllowedDemoPath(action.DemoPath))
            {
                AppLog.Warn($"Rejected suite action demo_path outside configured roots: {action.DemoPath}");
                return new JsonObject
                {
                    ["event_type"] = "suite:action_rejected",
                    ["message"] = "That demo isn't in one of your archive folders.",
                };
            }
            safeDemoPath = action.DemoPath;
        }

        if (action.Action == SuiteProtocol.OpenMatchAction)
        {
            var matchId = SuiteActionValidator.IsSafeMatchId(action.MatchId) ? action.MatchId : null;
            if (matchId == null && safeDemoPath != null)
            {
                var full = Path.GetFullPath(safeDemoPath);
                matchId = _scan.GetParsedMatches()
                    .FirstOrDefault(m => !string.IsNullOrWhiteSpace(m.DemoPath) &&
                                         string.Equals(Path.GetFullPath(m.DemoPath), full, StringComparison.OrdinalIgnoreCase))
                    ?.MatchId ?? Path.GetFileNameWithoutExtension(safeDemoPath);
            }
            if (string.IsNullOrWhiteSpace(matchId) && safeDemoPath == null)
                return null;

            return new JsonObject
            {
                ["event_type"] = "suite:open_match",
                ["match_id"] = matchId,
                ["demo_path"] = safeDemoPath,
            };
        }

        if (action.Action == SuiteProtocol.RenderDeathClipAction)
        {
            if (action.MatchId is null || action.SteamId64 is null ||
                action.Round is not >= 0 || action.Tick is not >= 0)
                return null;

            return await _render.StartDeathClipAsync(
                action,
                notice => onProgress?.Invoke(RenderService.BuildDeathClipEvent(
                    action.MatchId,
                    action.SteamId64,
                    action.Round.Value,
                    action.Tick.Value,
                    "restoring",
                    notice)),
                ct).ConfigureAwait(false);
        }

        return null;
    }

    private static JsonObject BuildCoachStatus()
    {
        var presence = CoachPresenceDetector.Detect();
        bool exeFound = CoachPresenceDetector.FindExecutablePath() != null;
        return new JsonObject
        {
            ["detected"] = presence.Detected,
            ["reason"] = presence.Reason,
            ["exe_found"] = exeFound,
            ["github_url"] = CoachGitHubUrl,
        };
    }

    private static JsonObject OpenCoachOrGitHub(JsonElement args)
    {
        var rawMatchId = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("match_id", out var mEl)
            ? mEl.GetString()
            : null;
        var matchId = string.IsNullOrWhiteSpace(rawMatchId) ? null : rawMatchId.Trim();
        if (matchId != null && !SuiteActionValidator.IsSafeMatchId(matchId))
            throw new ArgumentException("That match ID isn't valid.");

        var exe = CoachPresenceDetector.FindExecutablePath();
        if (string.IsNullOrEmpty(exe))
        {
            Process.Start(new ProcessStartInfo(CoachGitHubUrl) { UseShellExecute = true });
            return new JsonObject { ["ok"] = true, ["action"] = "github", ["url"] = CoachGitHubUrl };
        }

        if (SuiteBridge.IsPeerRunning())
        {
            if (matchId == null)
            {
                FocusWindowByClass("CoachSharpMainWindow");
                return new JsonObject { ["ok"] = true, ["action"] = "focused" };
            }

            var dto = new SuiteActionDto(
                Action: SuiteProtocol.OpenMatchAction,
                MatchId: matchId,
                CreatedAtUtc: DateTimeOffset.UtcNow.ToUnixTimeSeconds());
            if (SuiteBridge.WritePendingAction(dto))
            {
                SuiteBridge.SignalActionReady(SuiteProtocol.CoachActionReadyEventName);
                FocusWindowByClass("CoachSharpMainWindow");
                return new JsonObject { ["ok"] = true, ["action"] = "focused" };
            }
        }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = Path.GetDirectoryName(exe) ?? "",
            UseShellExecute = true,
        };
        if (matchId != null)
            psi.Arguments = $"--open-match \"{matchId}\"";
        Process.Start(psi);
        return new JsonObject { ["ok"] = true, ["action"] = "launched" };
    }

    private static void FocusWindowByClass(string className)
    {
        try
        {
            var hwnd = FindWindowW(className, null);
            if (hwnd != IntPtr.Zero)
            {
                ShowWindow(hwnd, 9); // SW_RESTORE
                SetForegroundWindow(hwnd);
            }
        }
        catch { }
    }

    public Task DisposeAsync()
    {
        _webhook.Dispose();
        return _registry.DisposeAsync();
    }

    public void Dispose()
    {
        _webhook.Dispose();
        _registry.Dispose();
    }
}
