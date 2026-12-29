using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using ClipSharp.Core.Recording;

namespace ClipSharp.App;

/// <summary>Owns clip listing, thumbnails, derivative creation, deletion, and shell opening.</summary>
internal sealed partial class ClipService
{
    private readonly AppServiceRegistry _registry;
    private readonly Func<IntPtr>? _getHwnd;
    private readonly Func<Func<string?>, string?>? _invokeUiString;

    internal ClipService(AppServiceRegistry registry, Func<IntPtr>? getHwnd = null, Func<Func<string?>, string?>? invokeUiString = null)
    {
        _registry = registry;
        _getHwnd = getHwnd;
        _invokeUiString = invokeUiString;
    }

    internal async Task<JsonObject> ListAsync()
    {
        var dir = _registry.Settings.Current.OutputDir;
        Directory.CreateDirectory(dir);
        _registry.NotifyOutputDirChanged(dir);
        var ff = _registry.Dependencies.FindFfmpeg();

        var files = Directory.EnumerateFiles(dir, "*.mp4", SearchOption.TopDirectoryOnly)
            .Select(p => new FileInfo(p))
            // Never expose or thumbnail hidden/temporary MP4s while FFmpeg is writing them.
            .Where(f => !f.Name.StartsWith(".", StringComparison.Ordinal) &&
                        !f.Name.EndsWith(".tmp.mp4", StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(f => f.LastWriteTimeUtc)
            .ToList();

        var groups = files.GroupBy(f => SiblingKey(f.Name)).ToDictionary(g => g.Key, g => g.Select(x => x.Name).ToList());
        var clipsArr = new JsonArray();
        var toGenerate = new List<(string Src, string Dst)>();

        foreach (var f in files)
        {
            var thumbKey = ComputeThumbKey(f);
            var thumbFile = Path.Combine(_registry.ThumbsDir, $"{thumbKey}.jpg");
            if (!File.Exists(thumbFile) && ff != null && toGenerate.Count < 12)
                toGenerate.Add((f.FullName, thumbFile));
        }
        if (toGenerate.Count > 0 && ff != null)
        {
            await Parallel.ForEachAsync(
                toGenerate,
                new ParallelOptions { MaxDegreeOfParallelism = Math.Clamp(_registry.Hardware.ThumbParallelism, 1, 8) },
                async (item, ct) =>
                {
                    try { await DiscordCompressor.GenerateThumbnailAsync(ff, item.Src, item.Dst, ct); }
                    catch { }
                });
        }

        foreach (var f in files)
        {
            var thumbKey = ComputeThumbKey(f);
            var thumbFile = Path.Combine(_registry.ThumbsDir, $"{thumbKey}.jpg");
            string? thumbUrl = File.Exists(thumbFile)
                ? BuildThumbUrl(thumbKey)
                : null;

            var sibArr = new JsonArray();
            if (groups.TryGetValue(SiblingKey(f.Name), out var sList) && sList.Count > 1)
            {
                foreach (var sn in sList) IpcJson.AddStr(sibArr, sn);
            }

            IpcJson.AddObj(clipsArr, new JsonObject
            {
                ["name"] = f.Name,
                ["size_mb"] = Math.Round(f.Length / (1024.0 * 1024.0), 1),
                ["mtime_str"] = f.LastWriteTime.ToString("yyyy-MM-dd HH:mm"),
                ["url"] = BuildVideoUrl(f.Name),
                ["thumb_url"] = thumbUrl,
                ["siblings"] = sibArr,
            });
        }

        foreach (var clip in clipsArr.OfType<JsonObject>())
        {
            var track = InputTrack.Load(Path.Combine(dir, (string)clip["name"]!));
            if (track != null)
                clip["keys"] = JsonSerializer.SerializeToNode(track, ClipSharp.Core.Config.CoreJsonContext.Default.InputTrack)!["changes"]!.DeepClone();
        }

        return new JsonObject { ["output_dir"] = dir, ["clips"] = clipsArr, ["show_keys"] = _registry.Settings.Current.ShowKeys };
    }

    internal JsonObject SetShowKeys(JsonElement args)
    {
        var next = _registry.Settings.Current.Clone();
        next.ShowKeys = args.GetProperty("on").GetBoolean();
        _registry.SaveSettingsLocked(next);
        return new JsonObject { ["ok"] = true };
    }

    internal async Task<JsonObject> CreateDiscordCopyAsync(JsonElement args)
    {
        var name = args.GetProperty("name").GetString() ?? "";
        var mb = args.TryGetProperty("mb", out var mbEl) ? mbEl.GetDouble() : 20.0;
        if (!double.IsFinite(mb) || mb < 1.0 || mb > 1024.0)
            throw new ArgumentOutOfRangeException(nameof(args), "Target size must be between 1 and 1024 MB.");
        var path = Path.Combine(_registry.Settings.Current.OutputDir, Path.GetFileName(name));
        var ff = _registry.Dependencies.FindFfmpeg() ?? throw new InvalidOperationException("FFmpeg not installed.");
        var source = await InputOverlayShare.SourceAsync(ff, path, _registry.Settings.Current.ShowKeys);
        var outPath = await DiscordCompressor.CreateDiscordCopyAsync(ff, "libx264", source, mb);
        return new JsonObject { ["name"] = Path.GetFileName(outPath), ["path"] = outPath };
    }

    internal async Task<JsonObject> TrimAsync(JsonElement args)
    {
        var name = args.GetProperty("name").GetString() ?? "";
        var startS = args.GetProperty("start_s").GetDouble();
        var endS = args.GetProperty("end_s").GetDouble();
        var path = Path.Combine(_registry.Settings.Current.OutputDir, Path.GetFileName(name));
        var ff = _registry.Dependencies.FindFfmpeg() ?? throw new InvalidOperationException("FFmpeg not installed.");
        var outPath = await DiscordCompressor.TrimLosslessAsync(ff, path, startS, endS);
        if (InputTrack.Load(path) is { } keys)
        {
            // A lossless cut starts on the keyframe before the chosen point, so measure where it landed.
            var (length, _) = await DiscordCompressor.ProbeDurationAndFpsAsync(ff, outPath, CancellationToken.None);
            var from = length is { } l ? Math.Max(0, Math.Min(startS, endS - l)) : startS;
            keys.Slice(from, endS).Save(outPath);
        }
        return new JsonObject { ["name"] = Path.GetFileName(outPath), ["path"] = outPath };
    }

    internal JsonObject Delete(JsonElement args)
    {
        var name = Path.GetFileName(args.GetProperty("name").GetString() ?? "");
        if (string.IsNullOrEmpty(name)) throw new ArgumentException("Missing clip name.");
        var path = Path.Combine(_registry.Settings.Current.OutputDir, name);
        string? thumbFile = null;
        if (File.Exists(path))
        {
            try
            {
                var fi = new FileInfo(path);
                thumbFile = Path.Combine(_registry.ThumbsDir, $"{ComputeThumbKey(fi)}.jpg");
            }
            catch { }
            File.Delete(path);
            File.Delete(InputTrack.PathFor(path));
        }
        if (!string.IsNullOrEmpty(thumbFile) && File.Exists(thumbFile))
        {
            try { File.Delete(thumbFile); } catch { }
        }
        return new JsonObject { ["deleted"] = name };
    }

    internal JsonObject OpenFolder(JsonElement args)
    {
        var name = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("name", out var n) ? n.GetString() : null;
        if (!string.IsNullOrEmpty(name))
        {
            var full = Path.Combine(_registry.Settings.Current.OutputDir, Path.GetFileName(name));
            if (File.Exists(full))
            {
                Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{full}\"") { UseShellExecute = true });
                return new JsonObject { ["ok"] = true };
            }
        }
        Directory.CreateDirectory(_registry.Settings.Current.OutputDir);
        Process.Start(new ProcessStartInfo("explorer.exe", $"\"{_registry.Settings.Current.OutputDir}\"") { UseShellExecute = true });
        return new JsonObject { ["ok"] = true };
    }

    // Must use the hosts MainWindow maps to the output/thumbnail folders, or WebView2 cannot load them.
    internal static string BuildVideoUrl(string fileName) =>
        $"https://{MainWindow.VideosHost}/{Uri.EscapeDataString(fileName)}";

    internal static string BuildThumbUrl(string thumbKey) =>
        $"https://{MainWindow.ThumbsHost}/{thumbKey}.jpg";

    private static string ComputeThumbKey(FileInfo f) =>
        Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(string.Create(CultureInfo.InvariantCulture, $"{f.FullName}|{f.Length}|{f.LastWriteTimeUtc.Ticks}")))).ToLowerInvariant()[..16];

    internal async Task<JsonObject> CopyToClipboardAsync(JsonElement args)
    {
        var name = Path.GetFileName(args.GetProperty("name").GetString() ?? "");
        if (string.IsNullOrEmpty(name)) throw new ArgumentException("Missing clip name.");
        var full = Path.Combine(_registry.Settings.Current.OutputDir, name);
        if (!File.Exists(full)) throw new FileNotFoundException("Clip file not found.", full);
        full = await InputOverlayShare.SourceAsync(_registry.Dependencies.FindFfmpeg(), full, _registry.Settings.Current.ShowKeys);

        bool copied = false;
        var hwnd = _getHwnd?.Invoke() ?? IntPtr.Zero;
        if (_invokeUiString != null)
            copied = _invokeUiString(() => NativeDialogs.CopyFileToClipboard(hwnd, full) ? "1" : null) == "1";
        else
            copied = NativeDialogs.CopyFileToClipboard(hwnd, full);

        if (!copied) throw new InvalidOperationException("Failed to copy file to clipboard.");
        return new JsonObject { ["ok"] = true, ["name"] = name };
    }

    internal static string SiblingKey(string name)
    {
        var stem = Path.GetFileNameWithoutExtension(name);
        stem = SiblingSuffixRegex().Replace(stem, "");
        return stem.ToLowerInvariant();
    }

    // Strips trailing variant/derived suffixes so the A/B sibling switcher groups files.
    [GeneratedRegex(@"(_(?:lowflash_xray|xray|slowmo|tight|fragmovie|cinematic|review|copy\d+|discord(?:\d+mb)?|keys|trim\d*))+$", RegexOptions.IgnoreCase)]
    private static partial Regex SiblingSuffixRegex();
}
