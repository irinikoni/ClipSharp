using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using ClipSharp.Core.Config;

namespace ClipSharp.Core.Win32;

/// <summary>
/// Crash-safe backup & restore for CS2 cfg files, preserving Read-Only attributes.
/// Each automatic backup gets its own directory. A pending backup is never overwritten:
/// it must be recovered successfully before another render can start.
/// </summary>
public sealed partial class SafeConfigGuard : IDisposable
{
    public static readonly string[] TrackedFiles =
    [
        "cs2_machine_convars.vcfg",
        "cs2_user_convars_0_slot0.vcfg",
        "cs2_video.txt",
    ];

    public sealed record BackupManifest(string UserCfgDir, List<string> Files, List<string> ReadOnlyFiles);

    private readonly string _userCfgDir;
    private readonly string _backupDir;
    private readonly bool _automaticBackupDir;
    private readonly List<string> _readOnlyFiles = [];
    private readonly List<string> _backedUpFiles = [];
    private bool _backedUp;
    private bool _restored;

    public static string DefaultBackupDir => Path.Combine(SteamEnvironment.GetAppDataDir(), "config_backup");
    public string BackupDir => _backupDir;

    public SafeConfigGuard(string userCfgDir, string? backupDir = null)
    {
        _userCfgDir = PathSafety.FullPath(userCfgDir);
        _automaticBackupDir = backupDir == null;
        _backupDir = backupDir == null
            ? Path.Combine(DefaultBackupDir, $"{DateTime.UtcNow:yyyyMMdd-HHmmss-fff}-{Guid.NewGuid():N}")
            : PathSafety.FullPath(backupDir);
    }

    private static readonly TimeSpan AbandonedBuildingAge = TimeSpan.FromMinutes(10);

    private static void SweepAbandonedBuildingDirectories(string root)
    {
        try
        {
            if (!Directory.Exists(root)) return;
            foreach (var dir in Directory.EnumerateDirectories(root, "*.building-*", SearchOption.TopDirectoryOnly))
            {
                // A manifest means this is a pending backup, not an abandoned construction
                // directory; recovery below must handle it instead of deleting it here.
                if (File.Exists(Path.Combine(dir, "meta.json"))) continue;
                if (DateTime.UtcNow - Directory.GetLastWriteTimeUtc(dir) < AbandonedBuildingAge) continue;
                Directory.Delete(dir, recursive: true);
            }
        }
        catch { /* cleanup is best-effort and must never block recovery/rendering */ }
    }

    private static IEnumerable<string> PendingBackupDirectories(string root)
    {
        if (!Directory.Exists(root)) yield break;
        if (File.Exists(Path.Combine(root, "meta.json"))) yield return root;
        foreach (var dir in Directory.EnumerateDirectories(root))
        {
            if (File.Exists(Path.Combine(dir, "meta.json"))) yield return dir;
        }
    }

    public static bool HasPendingBackups(string? backupDir = null) =>
        PendingBackupDirectories(backupDir ?? DefaultBackupDir).Any();

    public static bool RecoverIfStale(string? backupDir = null)
    {
        var root = backupDir ?? DefaultBackupDir;
        List<string> candidates;
        try
        {
            SweepAbandonedBuildingDirectories(root);
            candidates = PendingBackupDirectories(root).ToList();
        }
        catch { return false; }
        if (candidates.Count == 0) return false;

        // Never restore files underneath a live game, and leave every manifest for a later attempt.
        if (SteamEnvironment.IsCs2Running()) return false;

        var recoveredAny = false;
        foreach (var dir in candidates)
        {
            try
            {
                var manifestPath = Path.Combine(dir, "meta.json");
                var json = File.ReadAllText(manifestPath);
                var meta = JsonSerializer.Deserialize(json, CoreJsonContext.Default.BackupManifest);
                if (meta == null || !Directory.Exists(meta.UserCfgDir) || !ValidManifest(meta))
                    continue;

                if (!RestoreFrom(dir, meta.UserCfgDir, meta.Files, meta.ReadOnlyFiles))
                    continue;

                // The backup is removed only after every tracked file has been restored and verified.
                if (TryDeleteDirectory(dir)) recoveredAny = true;
            }
            catch { /* keep this backup pending for a later recovery attempt */ }
        }
        return recoveredAny;
    }

    private static bool ValidManifest(BackupManifest meta)
    {
        if (meta.Files == null || meta.ReadOnlyFiles == null) return false;
        var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var fn in meta.Files)
        {
            if (!IsSafeTrackedFileName(fn) || !files.Add(fn)) return false;
        }
        return meta.ReadOnlyFiles.All(fn => IsSafeTrackedFileName(fn) && files.Contains(fn));
    }

    private static bool IsSafeTrackedFileName(string? fn) =>
        !string.IsNullOrWhiteSpace(fn) &&
        TrackedFiles.Contains(fn, StringComparer.OrdinalIgnoreCase) &&
        string.Equals(Path.GetFileName(fn), fn, StringComparison.OrdinalIgnoreCase) &&
        !Path.IsPathRooted(fn);

    public void Backup()
    {
        if (_backedUp) return;

        // Automatic backups share a recovery root. If an earlier render left a pending
        // backup, recover it first; if recovery is not possible, refuse to start another one.
        if (_automaticBackupDir)
        {
            SweepAbandonedBuildingDirectories(DefaultBackupDir);
            if (HasPendingBackups(DefaultBackupDir) && !RecoverIfStale(DefaultBackupDir))
                throw new InvalidOperationException(
                    "An earlier CS2 settings backup isn't restored yet. Close CS2 and restart ClipSharp to restore it, then render again.");
        }

        var parent = Path.GetDirectoryName(_backupDir) ?? throw new InvalidOperationException("Invalid backup directory.");
        Directory.CreateDirectory(parent);

        // Explicit backup directories are used by tests/tools and may be reused. Never
        // overwrite any existing pending or partially written backup.
        if (Directory.Exists(_backupDir) && Directory.EnumerateFileSystemEntries(_backupDir).Any())
        {
            if (!File.Exists(Path.Combine(_backupDir, "meta.json")) || !RecoverIfStale(_backupDir))
                throw new InvalidOperationException($"Refusing to overwrite pending config backup '{_backupDir}'.");
        }

        // Build beside the final directory and rename only after every copy and the manifest
        // are complete. A crash during construction leaves the original config untouched and
        // never exposes a seemingly valid partial backup at the final path.
        var buildingDir = _backupDir + ".building-" + Guid.NewGuid().ToString("N");
        Directory.CreateDirectory(buildingDir);
        try
        {
            _readOnlyFiles.Clear();
            _backedUpFiles.Clear();
            var savedFiles = new List<string>();
            foreach (var fn in TrackedFiles)
            {
                var src = Path.Combine(_userCfgDir, fn);
                if (!File.Exists(src)) continue;

                if ((File.GetAttributes(src) & FileAttributes.ReadOnly) != 0)
                    _readOnlyFiles.Add(fn);

                File.Copy(src, Path.Combine(buildingDir, fn), overwrite: false);
                savedFiles.Add(fn);
            }

            var meta = new BackupManifest(_userCfgDir, savedFiles, _readOnlyFiles.ToList());
            File.WriteAllText(Path.Combine(buildingDir, "meta.json"), JsonSerializer.Serialize(meta, CoreJsonContext.Default.BackupManifest));

            if (Directory.Exists(_backupDir) && Directory.EnumerateFileSystemEntries(_backupDir).Any())
                throw new InvalidOperationException($"Refusing to overwrite pending config backup '{_backupDir}'.");
            if (Directory.Exists(_backupDir)) Directory.Delete(_backupDir, recursive: false);
            Directory.Move(buildingDir, _backupDir);
            _backedUpFiles.AddRange(savedFiles);
            _backedUp = true;
        }
        catch
        {
            try { if (Directory.Exists(buildingDir)) Directory.Delete(buildingDir, recursive: true); } catch { }
            throw;
        }
    }

    public void ApplyVideoOverrides(int width, int height, string graphicsPreset)
    {
        if (!_backedUp) Backup();
        WriteVideoOverrides(Path.Combine(_userCfgDir, "cs2_video.txt"), width, height, graphicsPreset);
    }

    internal static void WriteVideoOverrides(
        string videoTxt, int width, int height, string graphicsPreset, bool reShade = false)
    {
        if (!File.Exists(videoTxt))
            return;

        var overrides = new Dictionary<string, string>
        {
            ["setting.defaultres"] = width.ToString(CultureInfo.InvariantCulture),
            ["setting.defaultresheight"] = height.ToString(CultureInfo.InvariantCulture),
            ["setting.aspectratiomode"] = SteamEnvironment.AspectRatioModeForRes(width, height),
            ["setting.fullscreen"] = "0",
            ["setting.nowindowborder"] = "1",
        };

        if (!string.Equals(graphicsPreset, "user", StringComparison.OrdinalIgnoreCase))
        {
            bool ultra = string.Equals(graphicsPreset, "max-ultra", StringComparison.OrdinalIgnoreCase);
            overrides["setting.mat_vsync"] = "0";
            overrides["setting.videocfg_shadow_quality"] = "3";
            overrides["setting.videocfg_dynamic_shadows"] = "1";
            overrides["setting.videocfg_texture_detail"] = "2";
            overrides["setting.videocfg_ao_detail"] = "2";
            overrides["setting.videocfg_particle_detail"] = ultra ? "3" : "2";
            overrides["setting.videocfg_fsr_detail"] = "0";
            overrides["setting.videocfg_hdr_detail"] = "3";
            overrides["setting.r_texturefilteringquality"] = "5";
            overrides["setting.shaderquality"] = "1";
            overrides["setting.msaa_samples"] = ultra ? "4" : "2";
            overrides["setting.r_csgo_cmaa_enable"] = "0";
            overrides["setting.videocfg_parallax_detail"] = "1";
        }

        if (reShade)
        {
            // ReShade needs MSAA off; CMAA2 keeps edges smooth instead.
            overrides["setting.msaa_samples"] = "0";
            overrides["setting.r_csgo_cmaa_enable"] = "1";
        }

        var txt = File.ReadAllText(videoTxt);
        foreach (var (key, val) in overrides)
        {
            var pat = KeyOverrideRegexCache.GetOrAdd(key, static k => new Regex($@"(""{Regex.Escape(k)}""\s+)""[^""]*""", RegexOptions.Compiled | RegexOptions.CultureInvariant));
            if (pat.IsMatch(txt))
                txt = pat.Replace(txt, $"$1\"{val}\"");
            else
                txt = TrailingBraceRegex().Replace(txt, $"\t\"{key}\"\t\t\"{val}\"\n}}\n");
        }

        ClearReadOnly(videoTxt);
        File.WriteAllText(videoTxt, txt);
    }

    /// <summary>Best-effort restore for Dispose; use RestoreOrThrow when success is required.</summary>
    public void Restore()
    {
        try { TryRestore(); } catch { }
    }

    public void RestoreOrThrow()
    {
        if (!TryRestore())
            throw new InvalidOperationException(
                $"Couldn't confirm your CS2 settings were restored. The original backup is at '{_backupDir}'.");
    }

    public bool TryRestore()
    {
        if (!_backedUp || _restored) return _restored;

        try
        {
            // A live CS2 process can rewrite the files after they are restored.
            if (SteamEnvironment.IsCs2Running())
                return false;

            if (!RestoreFrom(_backupDir, _userCfgDir, _backedUpFiles, _readOnlyFiles))
                return false;

            if (!TryDeleteDirectory(_backupDir))
                return false;

            _restored = true;
            return true;
        }
        catch
        {
            // Keep the backup pending so a later recovery can retry safely.
            return false;
        }
    }

    public void Dispose() => Restore();

    private static bool RestoreFrom(string backupDir, string userCfgDir, IEnumerable<string> files, IEnumerable<string> readOnlyFiles)
    {
        var roSet = new HashSet<string>(readOnlyFiles, StringComparer.OrdinalIgnoreCase);
        var success = true;
        foreach (var fn in files)
        {
            if (!IsSafeTrackedFileName(fn))
            {
                success = false;
                continue;
            }

            var src = PathSafety.FullPath(Path.Combine(backupDir, fn));
            var dst = PathSafety.FullPath(Path.Combine(userCfgDir, fn));
            if (!PathSafety.IsWithin(backupDir, src) || !PathSafety.IsWithin(userCfgDir, dst))
            {
                success = false;
                continue;
            }

            if (!File.Exists(src))
            {
                success = false;
                continue;
            }

            try
            {
                Directory.CreateDirectory(userCfgDir);
                ClearReadOnly(dst);
                File.Copy(src, dst, overwrite: true);
                if (roSet.Contains(fn))
                    File.SetAttributes(dst, File.GetAttributes(dst) | FileAttributes.ReadOnly);

                // Do not discard the only good copy if a copy failed or was truncated.
                if (!File.Exists(dst) || !FilesAreEqual(src, dst))
                    success = false;
                if (roSet.Contains(fn) && (File.GetAttributes(dst) & FileAttributes.ReadOnly) == 0)
                    success = false;
            }
            catch
            {
                success = false;
            }
        }
        return success;
    }

    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, Regex> KeyOverrideRegexCache = new(StringComparer.Ordinal);

    [GeneratedRegex(@"\}\s*$")]
    private static partial Regex TrailingBraceRegex();

    private static bool FilesAreEqual(string pathA, string pathB)
    {
        using var fsA = File.OpenRead(pathA);
        using var fsB = File.OpenRead(pathB);
        if (fsA.Length != fsB.Length) return false;
        var bufA = new byte[16 * 1024];
        var bufB = new byte[16 * 1024];
        while (true)
        {
            int nA = fsA.Read(bufA, 0, bufA.Length);
            int nB = fsB.Read(bufB, 0, bufB.Length);
            if (nA != nB) return false;
            if (nA == 0) return true;
            if (!bufA.AsSpan(0, nA).SequenceEqual(bufB.AsSpan(0, nB))) return false;
        }
    }

    public static void ClearReadOnly(string path)
    {
        if (!File.Exists(path)) return;
        var attrs = File.GetAttributes(path);
        if ((attrs & FileAttributes.ReadOnly) != 0)
            File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
    }

    private static bool TryDeleteDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path))
                return true;

            foreach (var fp in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                ClearReadOnly(fp);
            Directory.Delete(path, recursive: true);
            return !Directory.Exists(path);
        }
        catch
        {
            return false;
        }
    }
}
