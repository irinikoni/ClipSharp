using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;

namespace CS2Clipper.Core.Recording;

public static partial class DiscordCompressor
{
    public static async Task<(double? DurationS, double? Fps)> ProbeDurationAndFpsAsync(string ffmpegPath, string videoPath, CancellationToken ct = default)
    {
        var psi = new ProcessStartInfo(ffmpegPath)
        {
            RedirectStandardError = true,
            RedirectStandardOutput = true,
            UseShellExecute = false,
            CreateNoWindow = true,
        };
        psi.ArgumentList.Add("-hide_banner");
        psi.ArgumentList.Add("-i");
        psi.ArgumentList.Add(videoPath);

        using var p = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start ffmpeg.");
        try
        {
            var err = await p.StandardError.ReadToEndAsync(ct);
            await p.WaitForExitAsync(ct);

            double? dur = null;
            var dm = DurationRegex().Match(err);
            if (dm.Success)
            {
                dur = int.Parse(dm.Groups[1].Value, CultureInfo.InvariantCulture) * 3600
                      + int.Parse(dm.Groups[2].Value, CultureInfo.InvariantCulture) * 60
                      + double.Parse(dm.Groups[3].Value, CultureInfo.InvariantCulture);
            }

            double? fps = null;
            var fm = FpsRegex().Match(err);
            if (fm.Success)
                fps = double.Parse(fm.Groups[1].Value, CultureInfo.InvariantCulture);

            return (dur, fps);
        }
        catch (Exception)
        {
            // ReadToEndAsync/WaitForExitAsync cancellation must not leave ffmpeg behind.
            ClipRecorderService.KillAndWait(p);
            throw;
        }
    }

    public static async Task<string> CreateDiscordCopyAsync(
        string ffmpegPath,
        string encoder,
        string inputMp4,
        double targetMb = 20.0,
        CancellationToken ct = default,
        string? outputPathOverride = null)
    {
        if (!double.IsFinite(targetMb) || targetMb < 1.0 || targetMb > 1024.0)
            throw new ArgumentOutOfRangeException(nameof(targetMb), "Target size must be between 1 and 1024 MB.");

        _ = encoder; // Strict 2-pass libx264 guarantees deterministic target size.
        var (dur, _) = await ProbeDurationAndFpsAsync(ffmpegPath, inputMp4, ct);
        if (!dur.HasValue || dur.Value <= 0)
            throw new InvalidOperationException($"Could not determine duration of '{inputMp4}'.");

        long targetBytes = (long)(targetMb * 995_000.0);
        int audioKbps = dur.Value > 90 ? 48 : dur.Value > 45 ? 64 : dur.Value > 22 ? 96 : 128;
        int vKbps = Math.Max(100, (int)(((targetBytes * 8.0 / 1000.0) / dur.Value) * 0.94) - audioKbps);

        var vfParts = new List<string>();
        if (vKbps < 650)
            vfParts.Add("scale='min(960,iw)':-2:flags=lanczos");
        else if (vKbps < 1400)
            vfParts.Add("scale='min(1280,iw)':-2:flags=lanczos");
        if (vKbps < 1200 && dur.Value > 32)
            vfParts.Add("fps=30");

        var dir = Path.GetDirectoryName(inputMp4)!;
        var baseName = Path.GetFileNameWithoutExtension(inputMp4);
        var ext = Path.GetExtension(inputMp4);
        var discordTag = FormattableString.Invariant($"_discord{(int)Math.Round(targetMb)}mb");
        var outPath = Path.Combine(dir, $"{baseName}{discordTag}{ext}");
        var copyIndex = 1;

        // A derivative that already exists must not fail an otherwise successful render:
        // pick a unique sibling name (…_discord10mb_copy2.mp4, …_copy3, …) instead of
        // overwriting or throwing. PublishOutput still publishes with CreateNew, so an
        // existing file is never replaced even if the name check races another writer.
        while (File.Exists(outPath))
        {
            copyIndex++;
            outPath = Path.Combine(dir, FormattableString.Invariant($"{baseName}{discordTag}_copy{copyIndex}{ext}"));
        }

        var passDir = Path.Combine(Path.GetTempPath(), $"cs2clipper_2pass_{Guid.NewGuid():N}");
        Directory.CreateDirectory(passDir);
        var passLog = Path.Combine(passDir, "x264_2pass");
        var encodedOutPath = Path.Combine(passDir, "discord.mp4");

        try
        {
            List<string> pass1 = ["-y", "-hide_banner", "-loglevel", "warning", "-i", inputMp4];
            if (vfParts.Count > 0) pass1.AddRange(["-vf", string.Join(",", vfParts)]);
            pass1.AddRange([
                "-c:v", "libx264", "-preset", "fast",
                "-b:v", FormattableString.Invariant($"{vKbps}k"),
                "-pass", "1", "-passlogfile", passLog,
                "-pix_fmt", "yuv420p", "-an",
                "-f", "mp4", "NUL",
            ]);
            await ClipRecorderService.RunProcessAsync(ffmpegPath, pass1, null, ct);

            async Task RunPass2Async(int bitrateKbps)
            {
                List<string> pass2 = ["-y", "-hide_banner", "-loglevel", "warning", "-i", inputMp4];
                if (vfParts.Count > 0) pass2.AddRange(["-vf", string.Join(",", vfParts)]);
                pass2.AddRange([
                    "-c:v", "libx264", "-preset", "fast",
                    "-b:v", FormattableString.Invariant($"{bitrateKbps}k"),
                    "-pass", "2", "-passlogfile", passLog,
                    "-pix_fmt", "yuv420p",
                    "-c:a", "aac", "-b:a", FormattableString.Invariant($"{audioKbps}k"),
                    "-movflags", "+faststart",
                    encodedOutPath,
                ]);
                await ClipRecorderService.RunProcessAsync(ffmpegPath, pass2, null, ct);
            }

            await RunPass2Async(vKbps);
            if (File.Exists(encodedOutPath))
            {
                var actualSize = new FileInfo(encodedOutPath).Length;
                if (actualSize > targetBytes)
                {
                    int tightened = Math.Max(100, (int)(vKbps * (targetBytes / (double)actualSize) * 0.94));
                    await RunPass2Async(tightened);
                }
            }

            if (!string.IsNullOrWhiteSpace(outputPathOverride))
            {
                var overrideDir = Path.GetDirectoryName(outputPathOverride);
                if (!string.IsNullOrEmpty(overrideDir)) Directory.CreateDirectory(overrideDir);
                ClipRecorderService.PublishOutput(encodedOutPath, outputPathOverride);
                return outputPathOverride;
            }

            // Publish with CreateNew so an existing Discord copy is never silently replaced.
            // If another writer wins the name race, retain both files and retry the next name.
            while (true)
            {
                try
                {
                    ClipRecorderService.PublishOutput(encodedOutPath, outPath);
                    return outPath;
                }
                catch (IOException) when (File.Exists(outPath))
                {
                    copyIndex++;
                    outPath = Path.Combine(dir, FormattableString.Invariant($"{baseName}{discordTag}_copy{copyIndex}{ext}"));
                }
            }
        }
        finally
        {
            try { Directory.Delete(passDir, true); } catch { }
        }
    }

    public static async Task<string> GenerateThumbnailAsync(
        string ffmpegPath,
        string videoPath,
        string thumbOutPath,
        CancellationToken ct = default)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(thumbOutPath)!);
        var (dur, _) = await ProbeDurationAndFpsAsync(ffmpegPath, videoPath, ct);
        double seekS = dur.HasValue && dur.Value > 1.0 ? Math.Round(Math.Min(dur.Value * 0.45, Math.Max(0.5, dur.Value - 0.5)), 2) : 0.2;

        List<string> args =
        [
            "-n", "-hide_banner", "-loglevel", "error",
            "-ss", seekS.ToString("0.00", CultureInfo.InvariantCulture),
            "-i", videoPath,
            "-frames:v", "1",
            "-vf", "scale=320:-1",
            "-q:v", "4",
            thumbOutPath,
        ];
        await ClipRecorderService.RunProcessAsync(ffmpegPath, args, null, ct);
        return thumbOutPath;
    }

    public static async Task<string> TrimLosslessAsync(
        string ffmpegPath,
        string inputMp4,
        double startSec,
        double endSec,
        CancellationToken ct = default)
    {
        if (!double.IsFinite(startSec) || !double.IsFinite(endSec) || startSec < 0 || endSec <= startSec + 0.3)
            throw new ArgumentException("Trim range is invalid (end must be at least 0.3s after start).");

        double durationSec = endSec - startSec;
        var dir = Path.GetDirectoryName(inputMp4)!;
        var baseName = Path.GetFileNameWithoutExtension(inputMp4);
        var ext = Path.GetExtension(inputMp4);
        var outPath = Path.Combine(dir, $"{baseName}_trim{ext}");
        int idx = 2;
        while (File.Exists(outPath))
            outPath = Path.Combine(dir, FormattableString.Invariant($"{baseName}_trim{idx++}{ext}"));

        var tempDir = Path.Combine(Path.GetTempPath(), $"cs2clipper_trim_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        var tempOut = Path.Combine(tempDir, "trimmed.mp4");
        try
        {
            List<string> args =
            [
                "-y", "-hide_banner", "-loglevel", "warning",
                "-ss", startSec.ToString("0.00", CultureInfo.InvariantCulture),
                "-i", inputMp4,
                "-t", durationSec.ToString("0.00", CultureInfo.InvariantCulture),
                "-c", "copy",
                "-movflags", "+faststart",
                tempOut,
            ];
            await ClipRecorderService.RunProcessAsync(ffmpegPath, args, null, ct);

            while (true)
            {
                try
                {
                    ClipRecorderService.PublishOutput(tempOut, outPath);
                    return outPath;
                }
                catch (IOException) when (File.Exists(outPath))
                {
                    outPath = Path.Combine(dir, FormattableString.Invariant($"{baseName}_trim{idx++}{ext}"));
                }
            }
        }
        finally
        {
            try { Directory.Delete(tempDir, true); } catch { }
        }
    }

    [GeneratedRegex(@"Duration:\s*(\d+):(\d+):(\d+(?:\.\d+)?)")]
    private static partial Regex DurationRegex();

    [GeneratedRegex(@"(\d+(?:\.\d+)?)\s+fps")]
    private static partial Regex FpsRegex();
}
