using ClipSharp.Core.Diagnostics;
using ClipSharp.Core.Steam;
using ClipSharp.Core.Win32;

namespace ClipSharp.App;

/// <summary>
/// Manages the CS2 Game State Integration (GSI) loopback listener and config file lifecycle.
/// Syncs automatically with settings saves and notifies <see cref="AutoSyncService"/> on match end.
/// </summary>
internal sealed class GsiService : IAppWorker
{
    private readonly AppServiceRegistry _registry;
    private readonly AutoSyncService _autoSync;
    private readonly Action<string, string> _notify;
    private readonly Cs2GsiListener _listener = new();
    private readonly object _gate = new();
    private int? _activePort;
    private string? _activeToken;
    private bool _activeEnabled;

    public bool IsActive => false; // Loopback socket must never block archive-root swaps.

    internal GsiService(AppServiceRegistry registry, AutoSyncService autoSync, Action<string, string> notify)
    {
        _registry = registry;
        _autoSync = autoSync;
        _notify = notify;
        _listener.MatchEnded += OnMatchEnded;
        _registry.SettingsSaved += ApplySettings;
        _registry.RegisterWorker(this);
    }

    internal void Start() => ApplySettings();

    internal GsiStatusSnapshot GetStatus()
    {
        var csgoDir = FindLiveCsgoDir();
        bool cfgInstalled = !string.IsNullOrEmpty(csgoDir) && File.Exists(Cs2GsiListener.GetConfigPath(csgoDir));
        return _listener.GetStatus(cfgInstalled);
    }

    private void ApplySettings()
    {
        var settings = _registry.CurrentSettings;
        bool enable = settings.GsiEnabled;
        int port = Math.Clamp(settings.GsiPort, 1024, 65535);
        var csgoDir = FindLiveCsgoDir();

        string? tokenToUse = null;
        string? tokenErr = null;
        if (enable)
        {
            try { tokenToUse = EnsureAuthToken(); }
            catch (Exception ex) { tokenErr = ex.Message; }
        }

        lock (_gate)
        {
            if (!enable)
            {
                _listener.Stop();
                _listener.SetError(null);
                _activeEnabled = false;
                _activePort = null;
                _activeToken = null;
                TryRemoveConfig(csgoDir);
                return;
            }

            if (tokenErr != null || string.IsNullOrEmpty(tokenToUse))
            {
                _activeEnabled = false;
                _activePort = null;
                _listener.SetError(tokenErr ?? "Could not initialize GSI auth token.");
                return;
            }

            try
            {
                bool needRestart = !_activeEnabled || _activePort != port || !string.Equals(_activeToken, tokenToUse, StringComparison.Ordinal);
                if (needRestart)
                {
                    _listener.Start(port, tokenToUse);
                    _activeEnabled = true;
                    _activePort = port;
                    _activeToken = tokenToUse;
                    AppLog.Info($"CS2 GSI listener active on 127.0.0.1:{port}.");
                }

                if (!string.IsNullOrEmpty(csgoDir))
                {
                    if (!Cs2GsiListener.InstallConfig(csgoDir, port, tokenToUse))
                        _listener.SetError("CS2 cfg folder not found; listener is running without auto-config.");
                    else
                        _listener.SetError(null);
                }
                else
                {
                    _listener.SetError("Live CS2 folder not found; config file not written yet.");
                }
            }
            catch (Exception ex)
            {
                _activeEnabled = false;
                _activePort = null;
                _listener.SetError(ex.Message);
                AppLog.Warn($"CS2 GSI failed to start on port {port}: {ex.Message}");
            }
        }
    }

    private string EnsureAuthToken()
    {
        lock (_registry.SettingsGate)
        {
            var sec = _registry.Secrets.Load();
            if (!string.IsNullOrWhiteSpace(sec.GsiAuthToken))
                return sec.GsiAuthToken;
            var token = Cs2GsiListener.GenerateAuthToken();
            sec.GsiAuthToken = token;
            _registry.Secrets.Save(sec);
            return token;
        }
    }

    private void OnMatchEnded(string mapName)
    {
        _autoSync.NotifyGsiMatchEnded(mapName);
        _notify("ClipSharp: match ended", $"Your {mapName} match ended. ClipSharp gets it when CS2 closes.");
    }

    private string? FindLiveCsgoDir()
    {
        try
        {
            var steamPath = SteamEnvironment.FindSteamPath();
            return SteamEnvironment.FindCsgoDir(steamPath, _registry.CurrentSettings.CsgoDirOverride);
        }
        catch { return null; }
    }

    private static void TryRemoveConfig(string? csgoDir)
    {
        if (string.IsNullOrEmpty(csgoDir)) return;
        try { Cs2GsiListener.RemoveConfig(csgoDir); }
        catch (Exception ex) { AppLog.Warn($"Could not remove GSI config: {ex.Message}"); }
    }

    public Task ShutdownAsync()
    {
        _registry.SettingsSaved -= ApplySettings;
        _listener.MatchEnded -= OnMatchEnded;
        _listener.Dispose();
        return Task.CompletedTask;
    }
}
