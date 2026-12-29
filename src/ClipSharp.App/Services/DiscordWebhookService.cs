using System.Text.Json;
using System.Text.Json.Nodes;
using ClipSharp.Core.Diagnostics;
using ClipSharp.Core.Recording;

namespace ClipSharp.App;

/// <summary>Owns encrypted Discord webhook settings, manual clip uploads, and auto-post after renders.</summary>
internal sealed class DiscordWebhookService : IDisposable
{
    private readonly AppServiceRegistry _registry;
    private readonly SettingsService _settings;
    private readonly Action<string, string> _notify;
    private readonly CancellationTokenSource _shutdownCts = new();

    internal DiscordWebhookService(AppServiceRegistry registry, SettingsService settings, Action<string, string> notify)
    {
        _registry = registry;
        _settings = settings;
        _notify = notify;
        _registry.RenderBatchFinished += OnRenderBatchFinished;
    }

    internal JsonObject SaveWebhook(JsonElement args)
    {
        lock (_registry.SettingsGate)
        {
            bool clear = args.TryGetProperty("clear", out var clEl) && clEl.ValueKind == JsonValueKind.True;
            string? rawUrl = args.TryGetProperty("url", out var uEl) ? uEl.GetString() : null;

            string? validated = null;
            if (!clear && !string.IsNullOrWhiteSpace(rawUrl))
                validated = DiscordWebhookClient.ValidateWebhookUrl(rawUrl);

            var sec = _registry.Secrets.Load();
            if (clear)
                sec.DiscordWebhookUrl = null;
            else if (validated != null)
                sec.DiscordWebhookUrl = validated;
            _registry.Secrets.Save(sec);

            bool hasMaxMb = args.TryGetProperty("max_mb", out var mbEl) && mbEl.ValueKind == JsonValueKind.Number;
            bool hasAutoPost = args.TryGetProperty("auto_post", out var apEl) && apEl.ValueKind is JsonValueKind.True or JsonValueKind.False;
            if (hasMaxMb || hasAutoPost)
            {
                var next = _registry.Settings.Current.Clone();
                if (hasMaxMb) next.DiscordWebhookMaxMb = mbEl.GetInt32();
                if (hasAutoPost) next.DiscordWebhookAutoPost = apEl.GetBoolean();
                _settings.SaveSettingsLocked(next);
            }

            return new JsonObject
            {
                ["has_discord_webhook"] = !string.IsNullOrEmpty(sec.DiscordWebhookUrl),
                ["discord_webhook_max_mb"] = _registry.CurrentSettings.DiscordWebhookMaxMb,
                ["discord_webhook_auto_post"] = _registry.CurrentSettings.DiscordWebhookAutoPost,
            };
        }
    }

    internal async Task<JsonObject> TestAsync()
    {
        var url = _registry.Secrets.Load().DiscordWebhookUrl;
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("Save a Discord webhook URL in Settings first.");
        await DiscordWebhookClient.SendTestAsync(url, _shutdownCts.Token).ConfigureAwait(false);
        return new JsonObject { ["ok"] = true };
    }

    internal async Task<JsonObject> SendClipAsync(JsonElement args)
    {
        var name = Path.GetFileName(args.GetProperty("name").GetString() ?? "");
        if (string.IsNullOrEmpty(name))
            throw new ArgumentException("Missing clip name.");
        var url = _registry.Secrets.Load().DiscordWebhookUrl;
        if (string.IsNullOrWhiteSpace(url))
            throw new InvalidOperationException("Save a Discord webhook URL in Settings first.");

        var fullPath = Path.Combine(_registry.CurrentSettings.OutputDir, name);
        var maxMb = Math.Clamp(_registry.CurrentSettings.DiscordWebhookMaxMb, 1, 100);
        var ff = _registry.Dependencies.FindFfmpeg();
        fullPath = await InputOverlayShare.SourceAsync(ff, fullPath, _registry.CurrentSettings.ShowKeys, _shutdownCts.Token).ConfigureAwait(false);
        var result = await DiscordWebhookClient.SendClipAsync(url, fullPath, maxMb, ff, _shutdownCts.Token).ConfigureAwait(false);
        return new JsonObject
        {
            ["ok"] = true,
            ["name"] = name,
            ["compressed"] = result.Compressed,
            ["size_mb"] = result.SizeMb,
        };
    }

    private void OnRenderBatchFinished(RenderQueueSnapshot snap)
    {
        var settings = _registry.CurrentSettings;
        if (!settings.DiscordWebhookAutoPost) return;

        string? url;
        try { url = _registry.Secrets.Load().DiscordWebhookUrl; }
        catch (Exception ex)
        {
            AppLog.Warn($"Discord auto-post skipped: {ex.Message}");
            return;
        }
        if (string.IsNullOrWhiteSpace(url)) return;

        var files = snap.Jobs
            .Where(j => j.Status == "done" && !string.IsNullOrWhiteSpace(j.Filename))
            .Select(j => Path.Combine(settings.OutputDir, Path.GetFileName(j.Filename!)))
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (files.Count == 0) return;

        int maxMb = Math.Clamp(settings.DiscordWebhookMaxMb, 1, 100);
        var ff = _registry.Dependencies.FindFfmpeg();
        var ct = _shutdownCts.Token;
        _ = Task.Run(async () =>
        {
            int sent = 0, failed = 0;
            foreach (var file in files)
            {
                if (ct.IsCancellationRequested) break;
                try
                {
                    var shared = await InputOverlayShare.SourceAsync(ff, file, settings.ShowKeys, ct).ConfigureAwait(false);
                    await DiscordWebhookClient.SendClipAsync(url, shared, maxMb, ff, ct).ConfigureAwait(false);
                    sent++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { break; }
                catch (Exception ex)
                {
                    failed++;
                    AppLog.Warn($"Discord auto-post failed for {Path.GetFileName(file)}: {ex.Message}");
                }
            }
            if (sent > 0 || failed > 0)
                _notify("ClipSharp: Discord", failed > 0 ? $"Posted {sent}, failed {failed}." : $"Posted {sent} clip(s) to Discord.");
        }, ct);
    }

    public void Dispose()
    {
        _registry.RenderBatchFinished -= OnRenderBatchFinished;
        try { _shutdownCts.Cancel(); } catch { }
        _shutdownCts.Dispose();
    }
}
