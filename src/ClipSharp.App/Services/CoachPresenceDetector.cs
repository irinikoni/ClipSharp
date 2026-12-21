using System.Diagnostics;
using Microsoft.Win32;

namespace ClipSharp.App;

public sealed record CoachPresence(bool Detected, string Reason)
{
    public static readonly CoachPresence Absent = new(false, "absent");
}

/// <summary>
/// Checks whether CoachSharp is running or installed/known on this PC.
/// Mirrors <c>ClipperPresenceDetector</c> in CoachSharp.
/// </summary>
internal static class CoachPresenceDetector
{
    private const string CoachMutexName = @"Local\CoachSharp_SingleInstance";

    public static CoachPresence Detect()
    {
        // 1. Suite registry pointer (suite_coach.json, strictly read-only)
        try
        {
            if (SuiteBridge.ReadPeerPointer() != null)
                return new(true, "suite registry");
        }
        catch { }

        // 2. Live single-instance mutex
        foreach (var mName in new[] { CoachMutexName, @"Local\CS2Coach_SingleInstance" })
        {
            try
            {
                if (Mutex.TryOpenExisting(mName, out var mutex))
                {
                    mutex.Dispose();
                    return new(true, "running (mutex)");
                }
            }
            catch { }
        }

        // 3. Running process by name (checks CoachSharp + legacy CS2Coach)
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
                if (any) return new(true, "running (PID)");
            }
            catch { }
        }

        // 4. Known app data directories (CoachSharp + legacy CS2Coach, strictly read-only)
        try
        {
            foreach (var coachData in SuiteBridge.EnumeratePeerDataDirs())
            {
                if (File.Exists(Path.Combine(coachData, "settings.json")))
                    return new(true, "installed (AppData)");
                if (File.Exists(Path.Combine(coachData, "matches.db")))
                    return new(true, "known DB (AppData)");
            }
        }
        catch { }

        // 5. Sibling executable next to ClipSharp.exe
        try
        {
            var baseDir = AppContext.BaseDirectory;
            if (!string.IsNullOrWhiteSpace(baseDir) && File.Exists(Path.Combine(baseDir, "CoachSharp.exe")))
                return new(true, "side-by-side exe");
        }
        catch { }

        // 6. Registered Windows Uninstall entry (HKCU / HKLM)
        if (HasUninstallEntry(Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall") ||
            HasUninstallEntry(Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Uninstall") ||
            HasUninstallEntry(Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"))
        {
            return new(true, "installed (Registry)");
        }

        return CoachPresence.Absent;
    }

    public static string? FindExecutablePath()
    {
        // 1. Suite registry pointer (suite_coach.json, strictly read-only)
        try
        {
            var ptr = SuiteBridge.ReadPeerPointer();
            if (ptr != null && File.Exists(ptr.ExePath))
                return ptr.ExePath;
        }
        catch { }

        // 2. Running CoachSharp / CS2Coach process path
        foreach (var pName in new[] { "CoachSharp", "CS2Coach" })
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(pName))
                {
                    try
                    {
                        var path = p.MainModule?.FileName;
                        if (!string.IsNullOrWhiteSpace(path) && File.Exists(path))
                            return path;
                    }
                    catch { }
                    finally { try { p.Dispose(); } catch { } }
                }
            }
            catch { }
        }

        // 3. Sibling / known install locations
        var candidates = new List<string>();
        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            candidates.Add(Path.Combine(baseDir, "CoachSharp.exe"));
            candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "..", "CoachSharp", "dist", "CoachSharp", "CoachSharp.exe")));
            candidates.Add(Path.GetFullPath(Path.Combine(baseDir, "..", "CoachSharp", "CoachSharp.exe")));
        }
        var localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrWhiteSpace(localApp))
        {
            candidates.Add(Path.Combine(localApp, "CoachSharp", "CoachSharp.exe"));
            candidates.Add(Path.Combine(localApp, "Programs", "CoachSharp", "CoachSharp.exe"));
        }
        var progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        if (!string.IsNullOrWhiteSpace(progFiles))
            candidates.Add(Path.Combine(progFiles, "CoachSharp", "CoachSharp.exe"));

        foreach (var c in candidates)
        {
            try { if (File.Exists(c)) return c; } catch { }
        }

        // 4. Registry Uninstall InstallLocation / DisplayIcon
        foreach (var (root, subPath) in new[]
        {
            (Registry.CurrentUser, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"Software\Microsoft\Windows\CurrentVersion\Uninstall"),
            (Registry.LocalMachine, @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"),
        })
        {
            var found = FindExeInUninstall(root, subPath);
            if (!string.IsNullOrEmpty(found)) return found;
        }

        return null;
    }

    private static string? FindExeInUninstall(RegistryKey root, string subPath)
    {
        try
        {
            using var key = root.OpenSubKey(subPath);
            if (key == null) return null;
            foreach (var name in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(name);
                var display = sub?.GetValue("DisplayName") as string;
                if (string.IsNullOrWhiteSpace(display) ||
                    (!display.Contains("CoachSharp", StringComparison.OrdinalIgnoreCase) &&
                     !display.Contains("CS2Coach", StringComparison.OrdinalIgnoreCase)))
                    continue;

                var loc = sub?.GetValue("InstallLocation") as string;
                if (!string.IsNullOrWhiteSpace(loc))
                {
                    var exe = Path.Combine(loc.Trim('"'), "CoachSharp.exe");
                    if (File.Exists(exe)) return exe;
                }
                var icon = sub?.GetValue("DisplayIcon") as string;
                if (!string.IsNullOrWhiteSpace(icon))
                {
                    var clean = icon.Split(',')[0].Trim().Trim('"');
                    if (clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(clean))
                        return clean;
                }
            }
        }
        catch { }
        return null;
    }

    private static bool HasUninstallEntry(RegistryKey root, string subPath)
    {
        try
        {
            using var key = root.OpenSubKey(subPath);
            if (key == null) return false;
            foreach (var name in key.GetSubKeyNames())
            {
                using var sub = key.OpenSubKey(name);
                var display = sub?.GetValue("DisplayName") as string;
                if (!string.IsNullOrWhiteSpace(display) &&
                    (display.Contains("CoachSharp", StringComparison.OrdinalIgnoreCase) ||
                     display.Contains("CS2Coach", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
            }
        }
        catch { }
        return false;
    }
}
