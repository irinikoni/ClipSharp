using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;

namespace CS2Clipper.Core.Recording;

public sealed record DiscordUploadResult(bool Compressed, double SizeMb);

/// <summary>
/// Uploads clips and test notifications to a user-configured Discord webhook.
/// Strictly restricts destination URLs to HTTPS Discord webhook endpoints and never logs
/// or echoes the raw webhook secret token in errors.
/// </summary>
public static class DiscordWebhookClient
{
    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "discord.com",
        "discordapp.com",
        "ptb.discord.com",
        "canary.discord.com",
    };

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromMinutes(3) };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CS2Clipper/2.1");
        return client;
    }

    public static string ValidateWebhookUrl(string? raw)
    {
        var value = raw?.Trim() ?? "";
        if (value.Length == 0) return "";
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
            !AllowedHosts.Contains(uri.Host) ||
            !uri.AbsolutePath.StartsWith("/api/webhooks/", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                "Discord webhook URL must be an https://discord.com/api/webhooks/... URL (or empty to disable).");
        }
        var segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (segments.Length < 4)
            throw new InvalidOperationException("Discord webhook URL is missing its webhook ID or token.");
        return value;
    }

    public static async Task SendTestAsync(string webhookUrl, CancellationToken ct = default)
    {
        var url = ValidateWebhookUrl(webhookUrl);
        if (url.Length == 0)
            throw new InvalidOperationException("No Discord webhook URL configured.");

        var payload = new JsonObject { ["content"] = "CS2 Clipper webhook connected." }.ToJsonString();
        using var content = new StringContent(payload, Encoding.UTF8, "application/json");
        using var resp = await SharedHttp.PostAsync(url, content, ct).ConfigureAwait(false);
        EnsureSuccessSafe(resp, "Discord test message failed");
    }

    public static async Task<DiscordUploadResult> SendClipAsync(
        string webhookUrl,
        string mp4Path,
        int maxMb,
        string? ffmpegPath,
        CancellationToken ct = default)
    {
        var url = ValidateWebhookUrl(webhookUrl);
        if (url.Length == 0)
            throw new InvalidOperationException("No Discord webhook URL configured.");
        if (!File.Exists(mp4Path))
            throw new FileNotFoundException("Clip file not found.", mp4Path);

        int clampedMaxMb = Math.Clamp(maxMb, 1, 100);
        long limitBytes = (long)(clampedMaxMb * 995_000.0);
        var originalInfo = new FileInfo(mp4Path);
        string uploadPath = mp4Path;
        string? tempCompressedPath = null;
        bool compressed = false;

        try
        {
            if (originalInfo.Length > limitBytes)
            {
                if (string.IsNullOrWhiteSpace(ffmpegPath) || !File.Exists(ffmpegPath))
                {
                    var curMb = originalInfo.Length / (1024.0 * 1024.0);
                    throw new InvalidOperationException(
                        string.Create(CultureInfo.InvariantCulture,
                            $"Clip is {curMb:0.1} MB (limit {clampedMaxMb} MB) and FFmpeg is not installed to compress it."));
                }

                var tempDir = Path.Combine(Path.GetTempPath(), $"cs2clipper_wh_{Guid.NewGuid():N}");
                Directory.CreateDirectory(tempDir);
                tempCompressedPath = Path.Combine(tempDir, Path.GetFileNameWithoutExtension(mp4Path) + $"_discord{clampedMaxMb}mb.mp4");
                uploadPath = await DiscordCompressor.CreateDiscordCopyAsync(
                    ffmpegPath, "libx264", mp4Path, clampedMaxMb, ct, tempCompressedPath).ConfigureAwait(false);
                compressed = true;
            }

            var uploadInfo = new FileInfo(uploadPath);
            double sizeMb = Math.Round(uploadInfo.Length / (1024.0 * 1024.0), 1);
            var displayName = Path.GetFileName(mp4Path);

            using var form = new MultipartFormDataContent();
            var payload = new JsonObject
            {
                ["content"] = string.Create(CultureInfo.InvariantCulture, $"`{displayName}` ({sizeMb:0.1} MB{(compressed ? ", auto-compressed" : "")})"),
            }.ToJsonString();
            form.Add(new StringContent(payload, Encoding.UTF8, "application/json"), "payload_json");

            await using var fs = new FileStream(uploadPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var fileContent = new StreamContent(fs);
            fileContent.Headers.ContentType = new MediaTypeHeaderValue("video/mp4");
            form.Add(fileContent, "files[0]", Path.GetFileName(uploadPath));

            using var resp = await SharedHttp.PostAsync(url, form, ct).ConfigureAwait(false);
            EnsureSuccessSafe(resp, "Discord upload failed");
            return new DiscordUploadResult(compressed, sizeMb);
        }
        finally
        {
            if (tempCompressedPath != null)
            {
                try
                {
                    var dir = Path.GetDirectoryName(tempCompressedPath);
                    if (!string.IsNullOrEmpty(dir) && Directory.Exists(dir))
                        Directory.Delete(dir, true);
                }
                catch { }
            }
        }
    }

    private static void EnsureSuccessSafe(HttpResponseMessage resp, string prefix)
    {
        if (resp.IsSuccessStatusCode) return;
        var code = (int)resp.StatusCode;
        var detail = resp.StatusCode switch
        {
            HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden => "webhook token rejected (check URL)",
            HttpStatusCode.NotFound => "webhook not found (deleted or invalid URL)",
            HttpStatusCode.RequestEntityTooLarge => "file exceeds server webhook upload limit",
            HttpStatusCode.TooManyRequests => "rate limited by Discord — try again shortly",
            _ => $"HTTP {code}",
        };
        throw new InvalidOperationException($"{prefix}: {detail}.");
    }
}
