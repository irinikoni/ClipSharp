using ClipSharp.Core.Win32;

namespace ClipSharp.Core.Recording;

/// <summary>
/// A copy of the user's CS2 settings that one recording session reads and writes, through CS2's
/// USRLOCALCSGO variable. The real settings are never edited, so a crash cannot leave them changed.
/// </summary>
internal sealed class TempCs2Settings : IDisposable
{
    public string Folder { get; }

    private TempCs2Settings(string folder) => Folder = folder;

    public static TempCs2Settings Create(
        string userCfgDir, int width, int height, string graphicsPreset, string? root = null, bool reShade = false)
    {
        root ??= Path.Combine(SteamEnvironment.GetAppDataDir(), "render_settings");
        // Only one recording CS2 runs at a time, so anything still here was left by a crash.
        TryDelete(root);

        var folder = Path.Combine(root, Guid.NewGuid().ToString("N"));
        var cfg = Directory.CreateDirectory(Path.Combine(folder, "cfg")).FullName;
        foreach (var file in Directory.EnumerateFiles(userCfgDir))
        {
            var copy = Path.Combine(cfg, Path.GetFileName(file));
            File.Copy(file, copy, overwrite: true);
            File.SetAttributes(copy, FileAttributes.Normal);
        }
        SafeConfigGuard.WriteVideoOverrides(Path.Combine(cfg, "cs2_video.txt"), width, height, graphicsPreset, reShade);
        return new TempCs2Settings(folder);
    }

    public void Dispose() => TryDelete(Folder);

    private static void TryDelete(string dir)
    {
        try
        {
            if (Directory.Exists(dir)) Directory.Delete(dir, recursive: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
