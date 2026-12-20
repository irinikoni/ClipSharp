using CS2Clipper.Core.Win32;

namespace CS2Clipper.Core.Diagnostics;

/// <summary>
/// Thread-safe rolling log file at %LOCALAPPDATA%\CS2Clipper\app.log (~1 MB cap).
/// </summary>
public static class AppLog
{
    private const long MaxBytes = 1024 * 1024;
    private static readonly object Gate = new();
    private static string? _logPath;

    public static string LogPath => _logPath ??= Path.Combine(SteamEnvironment.GetAppDataDir(), "app.log");

    public static void Info(string message) => Write("INFO", message);
    public static void Warn(string message) => Write("WARN", message);
    public static void Error(string message, Exception? ex = null) =>
        Write("ERR ", ex == null ? message : $"{message}: {ex.GetType().Name}: {ex.Message}\n{ex.StackTrace}");

    private static void Write(string level, string message)
    {
        lock (Gate)
        {
            try
            {
                var path = LogPath;
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                {
                    var old = path + ".1";
                    File.Move(path, old, overwrite: true);
                }
                File.AppendAllText(path, $"{DateTime.UtcNow:O} [{level}] {message}{Environment.NewLine}");
            }
            catch { }
        }
    }

    public static void CleanupOrphanedTempFiles(string? archiveStagingDir = null)
    {
        try
        {
            var tmp = Path.GetTempPath();
            foreach (var dir in Directory.EnumerateDirectories(tmp, "cs2clip_*"))
            {
                try
                {
                    var di = new DirectoryInfo(dir);
                    if (DateTime.UtcNow - di.LastWriteTimeUtc > TimeSpan.FromHours(1))
                        Directory.Delete(dir, true);
                }
                catch { }
            }
            foreach (var fp in Directory.EnumerateFiles(tmp, "cs2clip_raw_*.mp4"))
            {
                try
                {
                    if (DateTime.UtcNow - File.GetLastWriteTimeUtc(fp) > TimeSpan.FromHours(1))
                        File.Delete(fp);
                }
                catch { }
            }
        }
        catch { }

        if (!string.IsNullOrEmpty(archiveStagingDir) && Directory.Exists(archiveStagingDir))
        {
            try
            {
                foreach (var fp in Directory.EnumerateFiles(archiveStagingDir))
                {
                    try
                    {
                        if (DateTime.UtcNow - File.GetLastWriteTimeUtc(fp) > TimeSpan.FromHours(1))
                            File.Delete(fp);
                    }
                    catch { }
                }

                foreach (var dir in Directory.EnumerateDirectories(archiveStagingDir))
                {
                    try
                    {
                        var name = Path.GetFileName(dir);
                        if (!name.Contains(".incomplete-", StringComparison.OrdinalIgnoreCase) &&
                            !name.StartsWith("auto_", StringComparison.OrdinalIgnoreCase))
                            continue;
                        var di = new DirectoryInfo(dir);
                        if (DateTime.UtcNow - di.LastWriteTimeUtc <= TimeSpan.FromHours(1))
                            continue;
                        DeleteStagingDirectorySafe(dir);
                    }
                    catch { }
                }
            }
            catch { }
        }
    }

    private static void DeleteStagingDirectorySafe(string dir)
    {
        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(dir, recursive: false);
            return;
        }
        foreach (var fp in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly))
        {
            try
            {
                CS2Clipper.Core.Win32.NativeMethods.DeleteFilePreservingSharedReadOnly(fp);
            }
            catch { }
        }
        foreach (var sub in Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly))
        {
            try { DeleteStagingDirectorySafe(sub); } catch { }
        }
        Directory.Delete(dir, recursive: false);
    }
}
