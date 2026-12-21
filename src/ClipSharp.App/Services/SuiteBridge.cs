using System.Diagnostics;
using System.Text.Json;
using ClipSharp.Core.Config;
using ClipSharp.Core.Suite;
using ClipSharp.Core.Win32;

namespace ClipSharp.App;

/// <summary>
/// File-based suite handshake for ClipSharp. Writes <c>suite.json</c> and consumes
/// <c>clipsharp_action.json</c> under <see cref="SteamEnvironment.GetAppDataDir"/>,
/// and reads CoachSharp's <c>suite_coach.json</c> strictly read-only.
/// </summary>
internal static class SuiteBridge
{
    internal static string[] EnumeratePeerDataDirs()
    {
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (string.IsNullOrWhiteSpace(localApp)) return [];
        return
        [
            Path.Combine(localApp, "CoachSharp"),
            Path.Combine(localApp, "CS2Coach"),
        ];
    }

    private static string? FindExistingPeerDataDir()
    {
        var dirs = EnumeratePeerDataDirs();
        foreach (var dir in dirs)
        {
            if (File.Exists(Path.Combine(dir, SuiteProtocol.CoachPointerFileName)) ||
                File.Exists(Path.Combine(dir, "settings.json")) ||
                File.Exists(Path.Combine(dir, "matches.db")))
            {
                return dir;
            }
        }
        foreach (var dir in dirs)
        {
            if (Directory.Exists(dir)) return dir;
        }
        return null;
    }

    private static string GetOwnPointerPath() =>
        Path.Combine(SteamEnvironment.GetAppDataDir(), SuiteProtocol.ClipPointerFileName);

    private static string GetOwnActionPath() =>
        Path.Combine(SteamEnvironment.GetAppDataDir(), SuiteProtocol.ClipActionFileName);

    public static void WritePointer()
    {
        try
        {
            var ptr = new SuitePointerDto(
                ExePath: Environment.ProcessPath ?? "",
                Pid: Environment.ProcessId,
                UpdatedAtUtc: DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Version: typeof(SuiteBridge).Assembly.GetName().Version?.ToString() ?? "0.0.0");

            var path = GetOwnPointerPath();
            WriteAtomic(path, JsonSerializer.Serialize(ptr, CoreJsonContext.Default.SuitePointerDto));
        }
        catch { }
    }

    public static SuitePointerDto? ReadPeerPointer()
    {
        foreach (var dir in EnumeratePeerDataDirs())
        {
            var path = Path.Combine(dir, SuiteProtocol.CoachPointerFileName);
            var ptr = TryReadPointer(path);
            if (ptr != null) return ptr;
        }
        return null;
    }

    public static bool WritePendingAction(SuiteActionDto action)
    {
        if (!CoachPresenceDetector.Detect().Detected)
            return false;

        var stamped = action.CreatedAtUtc <= 0
            ? action with { CreatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }
            : action;

        if (!SuiteActionValidator.IsValid(stamped))
            return false;

        // Strictly never create CoachSharp's AppData directory on a ClipSharp-only PC.
        var peerDir = FindExistingPeerDataDir();
        if (peerDir == null) return false;

        try
        {
            var path = Path.Combine(peerDir, SuiteProtocol.CoachActionFileName);
            WriteAtomic(path, JsonSerializer.Serialize(stamped, CoreJsonContext.Default.SuiteActionDto));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool WriteSelfPendingAction(SuiteActionDto action)
    {
        var stamped = action.CreatedAtUtc <= 0
            ? action with { CreatedAtUtc = DateTimeOffset.UtcNow.ToUnixTimeSeconds() }
            : action;

        if (!SuiteActionValidator.IsValid(stamped))
            return false;

        try
        {
            var path = GetOwnActionPath();
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            WriteAtomic(path, JsonSerializer.Serialize(stamped, CoreJsonContext.Default.SuiteActionDto));
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static void DeletePointerIfOwned()
    {
        try
        {
            var path = GetOwnPointerPath();
            var ptr = TryReadPointer(path);
            if (ptr != null && ptr.Pid == Environment.ProcessId)
                File.Delete(path);
        }
        catch { }
    }

    public static bool IsPeerRunning()
    {
        foreach (var mName in new[] { @"Local\CoachSharp_SingleInstance", @"Local\CS2Coach_SingleInstance" })
        {
            try
            {
                if (Mutex.TryOpenExisting(mName, out var mutex))
                {
                    mutex.Dispose();
                    return true;
                }
            }
            catch { }
        }
        foreach (var pName in new[] { "CoachSharp", "CS2Coach" })
        {
            try
            {
                var procs = Process.GetProcessesByName(pName);
                bool any = procs.Length > 0;
                foreach (var p in procs)
                {
                    try { p.Dispose(); } catch { }
                }
                if (any) return true;
            }
            catch { }
        }
        return false;
    }

    public static void SignalActionReady(string eventName)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(eventName, out var evt))
            {
                using (evt) evt.Set();
            }
        }
        catch { }
    }

    public static bool TryConsumePendingAction(out SuiteActionDto? action)
    {
        action = null;
        var path = GetOwnActionPath();
        if (!File.Exists(path)) return false;

        var claimPath = path + "." + Guid.NewGuid().ToString("N") + ".claiming";
        try
        {
            File.Move(path, claimPath, overwrite: true);
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
        catch
        {
            return false;
        }

        try
        {
            var json = File.ReadAllText(claimPath);
            var validated = SuiteActionValidator.ParseAndValidate(json);
            if (validated == null) return false;
            action = validated;
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            try { File.Delete(claimPath); } catch { }
        }
    }

    public static void SignalLedgerUpdated()
    {
        SignalActionReady(SuiteProtocol.LedgerUpdatedEventName);
    }

    private static SuitePointerDto? TryReadPointer(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(fs);
            var json = reader.ReadToEnd();
            if (string.IsNullOrWhiteSpace(json)) return null;
            var ptr = JsonSerializer.Deserialize(json, CoreJsonContext.Default.SuitePointerDto);
            if (ptr == null || !IsSafeExePath(ptr.ExePath) || !File.Exists(ptr.ExePath))
                return null;
            return ptr;
        }
        catch
        {
            return null;
        }
    }

    private static bool IsSafeExePath(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        if (!string.Equals(exePath, exePath.Trim(), StringComparison.Ordinal)) return false;
        if (exePath.IndexOf('\0') >= 0 || exePath.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;
        var norm = exePath.Replace('/', '\\');
        if (norm.StartsWith(@"\\", StringComparison.Ordinal) || norm.StartsWith(@"\??\", StringComparison.Ordinal))
            return false;
        if (norm.Length < 4 || !char.IsAsciiLetter(norm[0]) || norm[1] != ':' || norm[2] != '\\')
            return false;
        if (norm.IndexOf(':', 2) >= 0) return false;
        if (!Path.IsPathFullyQualified(exePath)) return false;
        return exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase);
    }

    private static void WriteAtomic(string path, string content)
    {
        var tmp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, content);
            File.Move(tmp, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(tmp); } catch { }
            throw;
        }
    }
}
