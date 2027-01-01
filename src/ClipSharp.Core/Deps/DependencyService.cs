using System.Diagnostics;
using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text.Json;
using ClipSharp.Core.Win32;

namespace ClipSharp.Core.Deps;

public sealed partial class DependencyService
{
    private const string BlurApiUrl = "https://api.github.com/repos/f0e/blur/releases/latest";
    private const string FfmpegApiUrl = "https://api.github.com/repos/BtbN/FFmpeg-Builds/releases/latest";
    private const string HlaeApiUrl = "https://api.github.com/repos/advancedfx/advancedfx/releases/latest";
    private const string GyanFfmpegZip = "https://www.gyan.dev/ffmpeg/builds/ffmpeg-release-essentials.zip";

    private static readonly HttpClient Http = CreateHttpClient();
    private readonly object _gate = new();
    private InstallProgress _progress = new(false, false, 0, "Idle", null);

    private readonly string? _depsRootOverride;

    public DependencyService(string? depsRoot = null) => _depsRootOverride = depsRoot;

    public string DepsRoot => _depsRootOverride ?? Path.Combine(SteamEnvironment.GetAppDataDir(), "deps");
    public string BlurInstallDir => Path.Combine(DepsRoot, "blur");
    public string FfmpegInstallDir => Path.Combine(DepsRoot, "ffmpeg");
    public string HlaeInstallDir => Path.Combine(DepsRoot, "hlae");
    public string ReShadeInstallDir => Path.Combine(DepsRoot, "reshade");

    /// <summary>The folder ReShade runs from, or null when it isn't installed.</summary>
    public string? FindReShade() => ReShade.IsUsable(ReShadeInstallDir) ? ReShadeInstallDir : null;

    public InstallProgress CurrentProgress
    {
        get { lock (_gate) return _progress; }
    }

    private void SetProgress(bool running, bool done, int pct, string message, string? error = null)
    {
        lock (_gate) _progress = new InstallProgress(running, done, pct, message, error);
    }

    private void MarkNotRunning()
    {
        lock (_gate) _progress = _progress with { Running = false };
    }

    public string? FindBlurCli()
    {
        string[] candidates =
        [
            Environment.GetEnvironmentVariable("BLUR_CLI_PATH") ?? "",
            FindOnPath("blur-cli.exe") ?? "",
            Path.Combine(BlurInstallDir, "blur-cli.exe"),
            @"C:\Program Files (x86)\blur\blur-cli.exe",
            @"C:\Program Files\blur\blur-cli.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "blur", "blur-cli.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "blur", "blur-cli.exe"),
        ];
        return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(c));
    }

    public string? FindFfmpeg()
    {
        if (!OperatingSystem.IsWindows())
        {
            string[] unixCandidates =
            [
                Environment.GetEnvironmentVariable("FFMPEG_PATH") ?? "",
                FindOnPath("ffmpeg") ?? "",
                Path.Combine(FfmpegInstallDir, "ffmpeg"),
                "/usr/bin/ffmpeg",
                "/usr/local/bin/ffmpeg",
                "/snap/bin/ffmpeg",
            ];
            return unixCandidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(c));
        }

        string[] candidates =
        [
            Environment.GetEnvironmentVariable("FFMPEG_PATH") ?? "",
            FindOnPath("ffmpeg.exe") ?? "",
            Path.Combine(BlurInstallDir, "lib", "ffmpeg", "ffmpeg.exe"),
            Path.Combine(FfmpegInstallDir, "ffmpeg.exe"),
            @"C:\Program Files (x86)\blur\lib\ffmpeg\ffmpeg.exe",
            @"C:\Program Files\blur\lib\ffmpeg\ffmpeg.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "blur", "lib", "ffmpeg", "ffmpeg.exe"),
            @"C:\ffmpeg\bin\ffmpeg.exe",
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WinGet", "Links", "ffmpeg.exe"),
        ];
        return candidates.FirstOrDefault(c => !string.IsNullOrEmpty(c) && File.Exists(c));
    }

    public string? FindFfprobe()
    {
        var probeName = OperatingSystem.IsWindows() ? "ffprobe.exe" : "ffprobe";
        var ff = FindFfmpeg();
        if (!string.IsNullOrEmpty(ff))
        {
            var sib = Path.Combine(Path.GetDirectoryName(ff)!, probeName);
            if (File.Exists(sib)) return sib;
        }
        return FindOnPath(probeName);
    }

    /// <summary>HLAE.exe with its CS2 hook next to it. ClipSharp's own copy wins because Setup keeps it current.</summary>
    public string? FindHlae()
    {
        string[] candidates =
        [
            Path.Combine(HlaeInstallDir, "HLAE.exe"),
            @"C:\Program Files (x86)\HLAE\HLAE.exe",
        ];
        return candidates.FirstOrDefault(IsUsableHlae);
    }

    internal static bool IsUsableHlae(string hlaeExe) =>
        File.Exists(hlaeExe) && File.Exists(Path.Combine(Path.GetDirectoryName(hlaeExe)!, "x64", "AfxHookSource2.dll"));

    public DependencyStatus GetStatus()
    {
        var blur = FindBlurCli();
        var ff = FindFfmpeg();
        var hlae = FindHlae();
        return new DependencyStatus(
            Blur: new DepComponentStatus(blur != null, blur, BlurInstallDir),
            Ffmpeg: new DepComponentStatus(ff != null, ff, FfmpegInstallDir),
            Hlae: new DepComponentStatus(hlae != null, hlae, HlaeInstallDir),
            ReShade: new DepComponentStatus(FindReShade() != null, FindReShade(), ReShadeInstallDir),
            ReadyBasic: ff != null,
            ReadyFull: ff != null && blur != null);
    }

    public async Task<InstallPlan> GetInstallPlanAsync(CancellationToken ct = default)
    {
        InstallPlanItem? blurItem = null;
        try
        {
            var doc = JsonDocument.Parse(await Http.GetStringAsync(BlurApiUrl, ct));
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "latest";
            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (name.Equals("blur-Windows-Installer-x64.exe", StringComparison.OrdinalIgnoreCase))
                {
                    var url = asset.GetProperty("browser_download_url").GetString()!;
                    var size = asset.GetProperty("size").GetInt64();
                    ValidateHttpsUrl(url);
                    blurItem = new InstallPlanItem(tag, url, Math.Round(size / (1024.0 * 1024.0), 1),
                        "Motion blur, with FFmpeg included. Installs for you only.",
                        TryParseSha256Digest(asset));
                    break;
                }
            }
        }
        catch { }

        InstallPlanItem ffItem = new("release-essentials", GyanFfmpegZip, 85.0,
            "The official FFmpeg build. No motion blur.");
        try
        {
            var doc = JsonDocument.Parse(await Http.GetStringAsync(FfmpegApiUrl, ct));
            var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "latest";
            foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
            {
                var name = asset.GetProperty("name").GetString() ?? "";
                if (name.EndsWith("win64-gpl.zip", StringComparison.OrdinalIgnoreCase) && !name.Contains("shared"))
                {
                    var url = asset.GetProperty("browser_download_url").GetString()!;
                    var size = asset.GetProperty("size").GetInt64();
                    ValidateHttpsUrl(url);
                    ffItem = new InstallPlanItem(tag, url, Math.Round(size / (1024.0 * 1024.0), 1),
                        "FFmpeg for Windows, built by BtbN.",
                        TryParseSha256Digest(asset));
                    break;
                }
            }
        }
        catch { }

        InstallPlanItem? hlaeItem = null;
        try { hlaeItem = ParseHlaeRelease(await Http.GetStringAsync(HlaeApiUrl, ct)); }
        catch { }

        return new InstallPlan(blurItem, ffItem, hlaeItem);
    }

    /// <summary>
    /// Picks the portable HLAE zip. HLAE is loaded into CS2, so a release without a publisher
    /// SHA-256 is not offered at all instead of being installed unverified.
    /// </summary>
    internal static InstallPlanItem? ParseHlaeRelease(string json)
    {
        using var doc = JsonDocument.Parse(json);
        var tag = doc.RootElement.GetProperty("tag_name").GetString() ?? "latest";
        foreach (var asset in doc.RootElement.GetProperty("assets").EnumerateArray())
        {
            var name = asset.GetProperty("name").GetString() ?? "";
            if (!name.StartsWith("hlae_", StringComparison.OrdinalIgnoreCase) ||
                !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                continue;
            if (TryParseSha256Digest(asset) is not { } sha) return null;
            var url = asset.GetProperty("browser_download_url").GetString()!;
            ValidateHttpsUrl(url);
            return new InstallPlanItem(tag, url, Math.Round(asset.GetProperty("size").GetInt64() / (1024.0 * 1024.0), 1),
                "Hides the spectator bar in clips.", sha);
        }
        return null;
    }

    public Task StartInstallAsync(string mode) =>
        TryStartInstall(mode, out var worker) ? worker : Task.CompletedTask;

    /// <summary>Atomically claims an install and reports whether this call started it.</summary>
    public bool TryStartInstall(string mode, out Task worker)
    {
        lock (_gate)
        {
            if (_progress.Running)
            {
                worker = Task.CompletedTask;
                return false;
            }
            _progress = new InstallProgress(true, false, 0, "Starting install...", null);
        }

        worker = Task.Run(async () =>
        {
            try
            {
                if (string.Equals(mode, "blur", StringComparison.OrdinalIgnoreCase))
                    await InstallBlurSuiteAsync();
                else if (string.Equals(mode, "hlae", StringComparison.OrdinalIgnoreCase))
                    await InstallHlaeAsync();
                else if (string.Equals(mode, "reshade", StringComparison.OrdinalIgnoreCase))
                    await InstallReShadeAsync();
                else
                    await InstallFfmpegOnlyAsync();
            }
            catch (Exception ex)
            {
                SetProgress(false, false, 0, ex.Message, ex.Message);
            }
        });
        return true;
    }

    private async Task InstallBlurSuiteAsync()
    {
        SetProgress(true, false, 5, "Checking GitHub for the latest blur...");
        var plan = await GetInstallPlanAsync();
        if (plan.Blur == null)
            throw new InvalidOperationException("Could not resolve official blur installer URL from GitHub.");

        var tmpDir = Path.Combine(Path.GetTempPath(), $"cs2clipper_blur_dl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        var exePath = Path.Combine(tmpDir, "blur-Windows-Installer-x64.exe");

        try
        {
            var (sha, verified) = await DownloadWithProgressAsync(plan.Blur.Url, exePath, 10, 75, $"Downloading blur {plan.Blur.Version}", plan.Blur.ExpectedSha256);
            SetProgress(true, false, 80, verified
                ? $"Verified SHA-256 ({sha[..12]}...) matches the publisher's. Installing for your account into {BlurInstallDir}..."
                : $"Downloaded blur {plan.Blur.Version} . The publisher gives no checksum, so it could NOT be verified ({sha[..12]}...). Installing into {BlurInstallDir}...");
            Directory.CreateDirectory(BlurInstallDir);

            var args = $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /CURRENTUSER /DIR=\"{BlurInstallDir}\"";
            var rc = await RunInstallerAsync(exePath, args);
            if (FindBlurCli() == null)
            {
                SetProgress(true, false, 88, "Retrying installer with standard Inno Setup flags...");
                rc = await RunInstallerAsync(exePath, $"/VERYSILENT /SUPPRESSMSGBOXES /NORESTART /DIR=\"{BlurInstallDir}\"");
            }
            if (FindBlurCli() == null)
                throw new InvalidOperationException($"blur installer exited with code {rc} and blur-cli.exe was not found.");

            SetProgress(true, true, 100, $"Installed blur {plan.Blur.Version} and FFmpeg.");
        }
        finally
        {
            MarkNotRunning();
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private async Task InstallFfmpegOnlyAsync()
    {
        SetProgress(true, false, 5, "Checking official FFmpeg release...");
        var plan = await GetInstallPlanAsync();
        var item = plan.Ffmpeg ?? throw new InvalidOperationException("No FFmpeg download URL available.");

        var tmpDir = Path.Combine(Path.GetTempPath(), $"cs2clipper_ff_dl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        var zipPath = Path.Combine(tmpDir, "ffmpeg.zip");

        try
        {
            var (sha, verified) = await DownloadWithProgressAsync(item.Url, zipPath, 10, 80, $"Downloading FFmpeg ({item.Version})", item.ExpectedSha256);
            SetProgress(true, false, 85, verified
                ? $"Verified SHA-256 ({sha[..12]}...) matches the publisher's. Unpacking ffmpeg.exe..."
                : $"Downloaded FFmpeg {item.Version} . The publisher gives no checksum, so it could NOT be verified ({sha[..12]}...). Unpacking ffmpeg.exe...");
            Directory.CreateDirectory(FfmpegInstallDir);

            bool found = false;
            using (var zip = ZipFile.OpenRead(zipPath))
            {
                foreach (var entry in zip.Entries)
                {
                    if (entry.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase) ||
                        entry.Name.Equals("ffprobe.exe", StringComparison.OrdinalIgnoreCase))
                    {
                        entry.ExtractToFile(Path.Combine(FfmpegInstallDir, entry.Name), overwrite: true);
                        if (entry.Name.Equals("ffmpeg.exe", StringComparison.OrdinalIgnoreCase))
                            found = true;
                    }
                }
            }

            if (!found)
                throw new InvalidOperationException("Downloaded archive did not contain ffmpeg.exe.");

            SetProgress(true, true, 100, $"Installed FFmpeg {item.Version}.");
        }
        finally
        {
            MarkNotRunning();
            try { Directory.Delete(tmpDir, true); } catch { }
        }
    }

    private async Task InstallHlaeAsync()
    {
        SetProgress(true, false, 5, "Checking GitHub for the latest HLAE...");
        var item = (await GetInstallPlanAsync()).Hlae
            ?? throw new InvalidOperationException("Couldn't get a verifiable HLAE download from GitHub. Try again later.");

        var tmpDir = Path.Combine(Path.GetTempPath(), $"clipsharp_hlae_dl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        var staging = HlaeInstallDir + ".new";
        try
        {
            var zipPath = Path.Combine(tmpDir, "hlae.zip");
            await DownloadWithProgressAsync(item.Url, zipPath, 10, 80, $"Downloading HLAE {item.Version}", item.ExpectedSha256);
            SetProgress(true, false, 85, "Download matches the publisher's SHA-256. Unpacking HLAE...");

            // Unpack beside the old copy and swap, so a failed update keeps the working version.
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            ZipFile.ExtractToDirectory(zipPath, staging);
            if (!IsUsableHlae(Path.Combine(staging, "HLAE.exe")))
                throw new InvalidOperationException("The HLAE download has no CS2 support files.");
            if (Directory.Exists(HlaeInstallDir)) Directory.Delete(HlaeInstallDir, true);
            Directory.Move(staging, HlaeInstallDir);

            SetProgress(true, true, 100, $"Installed HLAE {item.Version}.");
        }
        finally
        {
            MarkNotRunning();
            try { Directory.Delete(tmpDir, true); } catch { }
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        }
    }

    private async Task InstallReShadeAsync()
    {
        // ReShade is loaded by HLAE, so it is no use without it.
        if (FindHlae() == null) await InstallHlaeAsync();
        SetProgress(true, false, 5, "Downloading ReShade...");

        var tmpDir = Path.Combine(Path.GetTempPath(), $"clipsharp_reshade_dl_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmpDir);
        var staging = ReShadeInstallDir + ".new";
        try
        {
            var files = new List<string>();
            for (var i = 0; i < ReShade.Downloads.Length; i++)
            {
                var item = ReShade.Downloads[i];
                var path = Path.Combine(tmpDir, item.Name);
                await DownloadWithProgressAsync(item.Url, path, 5 + i * 20, 25 + i * 20, $"Downloading ReShade ({i + 1}/{ReShade.Downloads.Length})", item.Sha256);
                files.Add(path);
            }

            SetProgress(true, false, 90, "Downloads match their pinned SHA-256. Unpacking ReShade...");
            if (Directory.Exists(staging)) Directory.Delete(staging, true);
            ReShade.Unpack(files[0], files[1], files[2], files[3], staging);
            if (!ReShade.IsUsable(staging))
                throw new InvalidOperationException("The ReShade download is missing files.");
            if (Directory.Exists(ReShadeInstallDir)) Directory.Delete(ReShadeInstallDir, true);
            Directory.Move(staging, ReShadeInstallDir);
            SetProgress(true, true, 100, "Installed ReShade.");
        }
        finally
        {
            MarkNotRunning();
            try { Directory.Delete(tmpDir, true); } catch { }
            try { if (Directory.Exists(staging)) Directory.Delete(staging, true); } catch { }
        }
    }

    private async Task<(string Sha256, bool Verified)> DownloadWithProgressAsync(string url, string dstPath, int pctStart, int pctEnd, string label, string? expectedSha256 = null)
    {
        ValidateHttpsUrl(url);
        using var resp = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead);
        resp.EnsureSuccessStatusCode();
        var total = resp.Content.Headers.ContentLength ?? 0;

        using var src = await resp.Content.ReadAsStreamAsync();
        using var dst = File.Create(dstPath);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        var buf = new byte[64 * 1024];
        long readTotal = 0;
        int read;
        while ((read = await src.ReadAsync(buf)) > 0)
        {
            await dst.WriteAsync(buf.AsMemory(0, read));
            hasher.AppendData(buf, 0, read);
            readTotal += read;
            if (total > 0)
            {
                var pct = pctStart + (int)((pctEnd - pctStart) * (readTotal / (double)total));
                SetProgress(true, false, pct, string.Create(CultureInfo.InvariantCulture,
                    $"{label} ({readTotal / (1024.0 * 1024.0):0.0} / {total / (1024.0 * 1024.0):0.0} MB)..."));
            }
        }

        var sha = Convert.ToHexString(hasher.GetHashAndReset()).ToLowerInvariant();

        // Only compare against a trusted expected hash when the publisher actually provides one
        // (GitHub release asset "digest"); otherwise report the download as unverified instead of
        // claiming a verification that never happened.
        if (expectedSha256 == null)
            return (sha, false);

        if (!string.Equals(sha, expectedSha256, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(
                $"SHA-256 mismatch for '{url}': expected {expectedSha256}, got {sha}. The file may be damaged or tampered with, so it wasn't installed.");

        return (sha, true);
    }

    private static async Task<int> RunInstallerAsync(string exePath, string arguments)
    {
        var psi = new ProcessStartInfo(exePath, arguments)
        {
            UseShellExecute = true,
            WindowStyle = ProcessWindowStyle.Hidden,
        };
        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch installer.");
        await proc.WaitForExitAsync();
        return proc.ExitCode;
    }

    private static void ValidateHttpsUrl(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) || uri.Scheme != Uri.UriSchemeHttps)
            throw new InvalidOperationException($"Blocked non-HTTPS URL: {url}");
    }

    /// <summary>
    /// Reads the publisher-provided "digest" field (format "sha256:&lt;hex&gt;") from a GitHub
    /// release asset. This is the only trusted expected hash available for downloads; when it is
    /// absent the download is reported as unverified rather than claiming verification.
    /// </summary>
    private static string? TryParseSha256Digest(JsonElement asset)
    {
        if (!asset.TryGetProperty("digest", out var digestEl)) return null;
        var s = digestEl.GetString();
        if (string.IsNullOrWhiteSpace(s)) return null;
        const string prefix = "sha256:";
        if (!s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        var hex = s[prefix.Length..].Trim();
        if (hex.Length != 64) return null;
        foreach (var c in hex)
            if (!Uri.IsHexDigit(c)) return null;
        return hex.ToLowerInvariant();
    }

    private static string? FindOnPath(string exeName)
    {
        var pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv)) return null;
        foreach (var dir in pathEnv.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                var cand = Path.Combine(dir, exeName);
                if (File.Exists(cand)) return cand;
            }
            catch { }
        }
        return null;
    }

    private static HttpClient CreateHttpClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromMinutes(15) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("ClipSharp/2.0");
        return c;
    }
}
