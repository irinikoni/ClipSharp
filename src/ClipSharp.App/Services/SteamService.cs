using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClipSharp.Core.Config;
using ClipSharp.Core.Steam;
using ClipSharp.Core.Win32;

namespace ClipSharp.App;

/// <summary>Owns Steam QR/auth, match sync, ledger projection, and Steam shell integration.</summary>
internal sealed partial class SteamService
{
    private readonly AppServiceRegistry _registry;
    private readonly SettingsService _settings;
    private readonly Func<Func<string?>, string?> _invokeUiString;

    internal SteamService(
        AppServiceRegistry registry,
        SettingsService settings,
        Func<Func<string?>, string?> invokeUiString)
    {
        _registry = registry;
        _settings = settings;
        _invokeUiString = invokeUiString;
    }

    internal QrLoginState QrState => _registry.Steam.QrState;

    internal SyncStatus GetSyncStatus() => _registry.CurrentBundle.Fetcher.CurrentStatus;

    internal JsonObject StartQrLogin()
    {
        _ = _registry.Steam.StartQrLoginAsync();
        return new JsonObject { ["started"] = true };
    }

    internal JsonObject Logout()
    {
        _registry.Steam.Logout();
        return new JsonObject { ["ok"] = true };
    }

    internal JsonObject GetAuthStatus()
    {
        var sec = _registry.Secrets.Load();
        var steamPath = SteamEnvironment.FindSteamPath();
        ulong activeSid = _registry.Steam.SteamId64 is > 0
            ? _registry.Steam.SteamId64.Value
            : SteamEnvironment.DetectSteamAccounts(steamPath).FirstOrDefault()?.SteamId64 ?? 0;
        return new JsonObject
        {
            ["logged_in"] = _registry.Steam.IsLoggedOn || !string.IsNullOrEmpty(sec.SteamRefreshToken),
            ["username"] = sec.SteamUsername,
            ["has_match_auth_code"] = !string.IsNullOrEmpty(sec.MatchAuthCode),
            ["has_web_api_key"] = !string.IsNullOrEmpty(sec.SteamWebApiKey),
            ["last_share_code"] = activeSid > 0 ? _registry.Ledger.GetLastShareCode(activeSid) : null,
            ["proxy_url"] = _registry.Settings.Current.ProxyUrl,
        };
    }

    internal JsonObject SaveAuthSecrets(JsonElement args)
    {
        lock (_registry.SettingsGate)
        {
            // Validate the proxy BEFORE persisting anything, so a bad URL rejects the whole
            // request atomically through the normal IPC error convention.
            string? proxyUrl = null;
            bool hasProxy = args.TryGetProperty("proxy_url", out var pu);
            if (hasProxy)
                proxyUrl = SettingsService.ValidateProxyUrl(pu.GetString());

            var sec = _registry.Secrets.Load();
            if (args.TryGetProperty("match_auth_code", out var mac) && !string.IsNullOrWhiteSpace(mac.GetString()))
                sec.MatchAuthCode = mac.GetString()!.Trim();
            if (args.TryGetProperty("steam_web_api_key", out var wak) && !string.IsNullOrWhiteSpace(wak.GetString()))
                sec.SteamWebApiKey = wak.GetString()!.Trim();
            _registry.Secrets.Save(sec);

            if (hasProxy)
            {
                var next = _registry.Settings.Current.Clone();
                next.ProxyUrl = proxyUrl!;
                _settings.SaveSettingsLocked(next);
            }
            return GetAuthStatus();
        }
    }

    internal JsonObject StartSync(JsonElement args)
    {
        var steamPath = SteamEnvironment.FindSteamPath();
        var activeSid = _registry.Steam.SteamId64 is > 0
            ? _registry.Steam.SteamId64.Value
            : SteamEnvironment.DetectSteamAccounts(steamPath).FirstOrDefault()?.SteamId64
              ?? throw new InvalidOperationException("No Steam account found. Sign in to Steam first.");

        var seed = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("seed_share_code", out var sc) ? sc.GetString() : null;
        if (string.IsNullOrWhiteSpace(seed) && string.IsNullOrWhiteSpace(_registry.Ledger.GetLastShareCode(activeSid)))
        {
            try
            {
                var clipText = _invokeUiString(NativeDialogs.GetClipboardText);
                if (!string.IsNullOrWhiteSpace(clipText))
                {
                    var m = ShareCodeRegex().Match(clipText);
                    if (m.Success) seed = m.Value;
                }
            }
            catch { }
        }

        while (true)
        {
            var svc = _registry.CurrentBundle;
            var started = _registry.StartReservedOperation(svc, () =>
            {
                if (svc.Fetcher.CurrentStatus.Running || svc.Fetcher.ActiveSync is { IsCompleted: false })
                    throw new InvalidOperationException("A match sync is already running.");
                svc.Fetcher.StartSync(activeSid, seed, _registry.Settings.Current, svc.Pool.StagingDir);
            }, () => svc.Fetcher.ActiveSync ?? Task.CompletedTask);
            if (!started) continue;
            return new JsonObject { ["started"] = true, ["auto_seeded"] = !string.IsNullOrWhiteSpace(seed) };
        }
    }

    internal JsonObject CancelSync()
    {
        var svc = _registry.CurrentBundle;
        svc.Fetcher.Cancel();
        return new JsonObject { ["ok"] = true };
    }

    internal JsonArray ListLedger()
    {
        var arr = new JsonArray();
        foreach (var m in _registry.Ledger.ListMatches(150))
        {
            List<string> tags;
            try { tags = JsonSerializer.Deserialize(m.BestTagsJson, CoreJsonContext.Default.ListString) ?? []; }
            catch { tags = []; }
            var tArr = new JsonArray();
            foreach (var t in tags) IpcJson.AddStr(tArr, t);
            IpcJson.AddObj(arr, new JsonObject
            {
                ["match_id"] = m.MatchId,
                ["map"] = m.MapName,
                ["network_protocol"] = m.NetworkProtocol,
                ["status"] = m.Status,
                ["best_score"] = m.BestScore,
                ["best_kills"] = m.BestKills,
                ["best_tags"] = tArr,
                ["dem_path"] = m.DemPath,
                ["vault_path"] = m.VaultPath,
                ["vault_orig_name"] = m.VaultOrigName,
            });
        }
        return arr;
    }

    internal JsonObject OpenCs2InSteam()
    {
        Process.Start(new ProcessStartInfo("steam://gameproperties/730") { UseShellExecute = true });
        return new JsonObject { ["ok"] = true };
    }

    [GeneratedRegex(@"CSGO(-[A-Za-z0-9]{5}){5}", RegexOptions.IgnoreCase)]
    private static partial Regex ShareCodeRegex();
}
