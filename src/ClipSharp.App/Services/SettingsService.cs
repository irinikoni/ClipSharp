using System.Text.Json;
using System.Text.Json.Nodes;
using ClipSharp.Core.Config;

namespace ClipSharp.App;

/// <summary>Owns IPC settings validation and persistence adapters.</summary>
internal sealed class SettingsService
{
    private readonly AppServiceRegistry _registry;

    internal SettingsService(AppServiceRegistry registry) => _registry = registry;

    /// <summary>
    /// Empty disables the proxy. Any nonempty value must be an absolute https:// URI with a
    /// host. Failures flow through the normal IPC { ok = false, error } response convention.
    /// </summary>
    internal static string ValidateProxyUrl(string? raw)
    {
        var value = raw?.Trim() ?? "";
        if (value.Length == 0) return "";
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            string.IsNullOrEmpty(uri.Host))
            throw new InvalidOperationException(
                $"Proxy URL must be an absolute https:// URI (for example https://proxy.example.com:8080), or empty to disable the proxy. Got: '{value}'");
        return value;
    }

    /// <summary>
    /// Validates and persists while the caller holds AppServiceRegistry.SettingsGate. Used by
    /// atomic multi-store transactions such as Steam auth + proxy and archived-build edits.
    /// </summary>
    private static void ClampSettings(AppSettings s)
    {
        s.AutoSyncIntervalMinutes = Math.Clamp(s.AutoSyncIntervalMinutes, 5, 240);
        s.SessionIdleMinutes = Math.Clamp(s.SessionIdleMinutes, 1, 240);
        s.Quality = Math.Clamp(s.Quality, 12, 28);
        s.LeadSec = double.IsFinite(s.LeadSec) ? Math.Clamp(s.LeadSec, 0.5, 30.0) : 6.5;
        s.TailSec = double.IsFinite(s.TailSec) ? Math.Clamp(s.TailSec, 0.5, 30.0) : 5.0;
        s.KeepMinKills = Math.Clamp(s.KeepMinKills, 1, 5);
        s.KeepClutch1vX = Math.Clamp(s.KeepClutch1vX, 1, 5);
        s.KeepMinScore = Math.Clamp(s.KeepMinScore, 1, 200);
        s.ScanLimit = Math.Clamp(s.ScanLimit, 1, 200);
        s.MinKills = Math.Clamp(s.MinKills, 1, 5);
        s.GsiPort = Math.Clamp(s.GsiPort, 1024, 65535);
        s.DiscordWebhookMaxMb = s.DiscordWebhookMaxMb switch
        {
            <= 20 => 20,
            <= 50 => 50,
            _ => 100,
        };
        var normalizedNudges = new Dictionary<string, HighlightNudge>(StringComparer.OrdinalIgnoreCase);
        if (s.HighlightNudges != null)
        {
            foreach (var (rawKey, rawVal) in s.HighlightNudges)
            {
                if (string.IsNullOrWhiteSpace(rawKey) || rawVal == null) continue;
                var key = rawKey.Trim();
                if (key.Length > 300 || key.Any(char.IsControl)) continue;
                var clamped = rawVal.Clamped();
                if (clamped.PreDeltaS == 0.0 && clamped.PostDeltaS == 0.0) continue;
                normalizedNudges[key] = clamped;
            }
        }
        s.HighlightNudges = normalizedNudges;
    }

    internal static HighlightNudge ClampNudge(double preDeltaS, double postDeltaS) =>
        new HighlightNudge(preDeltaS, postDeltaS).Clamped();

    internal JsonObject SetHighlightNudge(JsonElement args)
    {
        if (args.ValueKind != JsonValueKind.Object)
            throw new ArgumentException("Nudge parameters are required.");

        var rawId = args.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
            ? idEl.GetString()
            : null;
        var id = rawId?.Trim() ?? "";
        if (id.Length == 0 || id.Length > 300 || id.Any(char.IsControl))
            throw new ArgumentException("Invalid highlight ID.");

        double pre = args.TryGetProperty("pre_delta_s", out var preEl) && preEl.ValueKind == JsonValueKind.Number
            ? preEl.GetDouble()
            : 0.0;
        double post = args.TryGetProperty("post_delta_s", out var postEl) && postEl.ValueKind == JsonValueKind.Number
            ? postEl.GetDouble()
            : 0.0;
        var clamped = ClampNudge(pre, post);

        var saved = _registry.SaveSettings(
            current =>
            {
                var next = current.Clone();
                var map = new Dictionary<string, HighlightNudge>(StringComparer.OrdinalIgnoreCase);
                if (next.HighlightNudges != null)
                {
                    foreach (var kv in next.HighlightNudges)
                        map[kv.Key] = kv.Value;
                }
                if (clamped.PreDeltaS == 0.0 && clamped.PostDeltaS == 0.0)
                    map.Remove(id);
                else
                    map[id] = clamped;
                next.HighlightNudges = map;
                return next;
            },
            validate: ClampSettings);

        return new JsonObject
        {
            ["ok"] = true,
            ["id"] = id,
            ["pre_delta_s"] = clamped.PreDeltaS,
            ["post_delta_s"] = clamped.PostDeltaS,
            ["nudges"] = JsonSerializer.SerializeToNode(saved.HighlightNudges, CoreJsonContext.Default.DictionaryStringHighlightNudge),
        };
    }

    internal AppSettings SaveSettingsLocked(AppSettings next)
    {
        next.ProxyUrl = ValidateProxyUrl(next.ProxyUrl);
        ClampSettings(next);
        var saved = _registry.SaveSettingsLocked(next);
        StartupRegistration.Apply(saved.LaunchOnBoot);
        return saved;
    }

    internal JsonObject Save(JsonElement args)
    {
        var saved = _registry.SaveSettings(
            current => SettingsStore.MergeJson(current, args),
            validate: next =>
            {
                next.ProxyUrl = ValidateProxyUrl(next.ProxyUrl);
                ClampSettings(next);
            });
        StartupRegistration.Apply(saved.LaunchOnBoot);
        return new JsonObject { ["settings"] = JsonSerializer.SerializeToNode(saved, CoreJsonContext.Default.AppSettings) };
    }

    internal JsonObject Reset()
    {
        var reset = _registry.ResetSettings(ValidateProxyUrl);
        StartupRegistration.Apply(reset.LaunchOnBoot);
        return new JsonObject { ["settings"] = JsonSerializer.SerializeToNode(reset, CoreJsonContext.Default.AppSettings) };
    }
}
