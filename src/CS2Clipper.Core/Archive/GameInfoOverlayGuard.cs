using System.Text.Json;
using System.Text.RegularExpressions;
using CS2Clipper.Core.Config;
using CS2Clipper.Core.Win32;

namespace CS2Clipper.Core.Archive;

/// <summary>
/// Crash-safe backup/restore mount for an archived CS2 build's gameinfo.gi so a compact
/// cs2clip_overlay/pak02_dir.vpk overrides pak01 during demo playback without mutating live CS2.
/// </summary>
public sealed partial class GameInfoOverlayGuard : IDisposable
{
    public const string OverlayFolderName = "cs2clip_overlay";
    private readonly string _csgoDir;
    private readonly string _gameInfoPath;
    private readonly string _backupDir;
    private bool _wasReadOnly;
    private bool _mounted;
    private bool _restored;

    public static string DefaultBackupDir => Path.Combine(SteamEnvironment.GetAppDataDir(), "gameinfo_backup");

    public GameInfoOverlayGuard(string archivedCsgoDir, string? backupDir = null)
    {
        _csgoDir = Path.GetFullPath(archivedCsgoDir);
        _gameInfoPath = Path.Combine(_csgoDir, "gameinfo.gi");
        _backupDir = backupDir ?? DefaultBackupDir;
    }

    public static bool RecoverIfStale(string? backupDir = null)
    {
        var dir = backupDir ?? DefaultBackupDir;
        var bakPath = Path.Combine(dir, "gameinfo.gi.bak");
        var targetTxt = Path.Combine(dir, "target.txt");
        var metaTxt = Path.Combine(dir, "meta.txt");
        if (!File.Exists(bakPath) || !File.Exists(targetTxt))
            return false;
        if (SteamEnvironment.IsCs2Running())
            return false;

        bool ok = false;
        string? dst = null;
        try
        {
            dst = File.ReadAllText(targetTxt).Trim();
            if (!string.IsNullOrEmpty(dst) && Directory.Exists(Path.GetDirectoryName(dst)!))
            {
                bool wasReadOnly = File.Exists(metaTxt) &&
                    File.ReadAllText(metaTxt).Contains("was_readonly=true", StringComparison.OrdinalIgnoreCase);
                ReplaceFileAtomically(bakPath, dst, copySource: true, restoreReadOnly: wasReadOnly);
                var gameRoot = Path.GetFullPath(Path.Combine(Path.GetDirectoryName(dst)!, ".."));
                var overlayDir = Path.Combine(gameRoot, OverlayFolderName);
                if (Directory.Exists(overlayDir))
                {
                    try { Directory.Delete(overlayDir, true); } catch { }
                }
                ok = true;
            }
        }
        catch { }
        finally
        {
            if (ok)
            {
                try { Directory.Delete(dir, true); } catch { }
            }
        }
        return ok;
    }

    private static void ReplaceFileAtomically(string srcPath, string dstPath, bool copySource, bool restoreReadOnly)
    {
        var tmp = dstPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.Copy(srcPath, tmp, overwrite: true);
            if (!copySource)
            {
                try { File.Delete(srcPath); } catch { }
            }
            if (File.Exists(dstPath))
            {
                NativeMethods.DeleteFilePreservingSharedReadOnly(dstPath);
            }
            File.Move(tmp, dstPath, overwrite: true);
            if (restoreReadOnly)
                File.SetAttributes(dstPath, File.GetAttributes(dstPath) | FileAttributes.ReadOnly);
        }
        finally
        {
            try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
        }
    }

    public bool TryMountOverlay(string overlayDirVpkPath)
    {
        // Strictly refuse to touch live Steam CS2 installs.
        if (_csgoDir.Contains(@"steamapps\common\counter-strike global offensive", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to modify gameinfo.gi inside live Steam CS2 installation.");

        if (!File.Exists(_gameInfoPath) || !File.Exists(overlayDirVpkPath))
            return false;

        // Recover any prior interrupted mount; refuse to overwrite an unrecovered backup.
        var bakPath = Path.Combine(_backupDir, "gameinfo.gi.bak");
        var targetTxt = Path.Combine(_backupDir, "target.txt");
        if (File.Exists(bakPath) || File.Exists(targetTxt))
        {
            RecoverIfStale(_backupDir);
            if (File.Exists(bakPath) || File.Exists(targetTxt))
                throw new InvalidOperationException("An unrecovered gameinfo.gi backup already exists; refusing to overwrite it.");
        }

        var gameRoot = Path.GetFullPath(Path.Combine(_csgoDir, ".."));
        var overlayDir = Path.Combine(gameRoot, OverlayFolderName);
        Directory.CreateDirectory(overlayDir);

        // Copy/hardlink pak02_dir.vpk and all matching pak02_NNN.vpk shards into ../cs2clip_overlay/.
        var srcDir = Path.GetDirectoryName(Path.GetFullPath(overlayDirVpkPath))!;
        var srcBase = Path.GetFileName(overlayDirVpkPath);
        var prefix = srcBase.EndsWith("_dir.vpk", StringComparison.OrdinalIgnoreCase)
            ? srcBase[..^"_dir.vpk".Length]
            : Path.GetFileNameWithoutExtension(srcBase);

        bool backupCreated = false;
        try
        {
            foreach (var existing in Directory.EnumerateFiles(overlayDir, "pak01_*.vpk"))
            {
                try
                {
                    NativeMethods.DeleteFilePreservingSharedReadOnly(existing);
                }
                catch { }
            }
            foreach (var fp in Directory.EnumerateFiles(srcDir, $"{prefix}_*.vpk"))
            {
                // Name as pak01_* inside cs2clip_overlay so Source 2 mounts it via Game cs2clip_overlay search path.
                var suffix = Path.GetFileName(fp)[prefix.Length..];
                var dst = Path.Combine(overlayDir, "pak01" + suffix);
                if (File.Exists(dst))
                {
                    NativeMethods.DeleteFilePreservingSharedReadOnly(dst);
                }
                // Prefer 0-byte NTFS hardlink (no SSD write amplification); fall back to copy if cross-volume.
                try
                {
                    NativeMethods.CreateHardLinkOrThrow(dst, fp);
                }
                catch
                {
                    File.Copy(fp, dst, overwrite: true);
                }
            }

            _wasReadOnly = (File.GetAttributes(_gameInfoPath) & FileAttributes.ReadOnly) != 0;
            Directory.CreateDirectory(_backupDir);
            File.Copy(_gameInfoPath, bakPath, overwrite: true);
            File.WriteAllText(targetTxt, _gameInfoPath);
            File.WriteAllText(Path.Combine(_backupDir, "meta.txt"), $"was_readonly={(_wasReadOnly ? "true" : "false")}\n");
            backupCreated = true;

            var txt = File.ReadAllText(_gameInfoPath);
            var updated = InjectOverlaySearchPath(txt);
            var tmp = _gameInfoPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(tmp, updated);
                ReplaceFileAtomically(tmp, _gameInfoPath, copySource: false, restoreReadOnly: false);
            }
            finally
            {
                try { if (File.Exists(tmp)) File.Delete(tmp); } catch { }
            }
            _mounted = true;
            return true;
        }
        catch
        {
            if (backupCreated && !_mounted)
            {
                try { Directory.Delete(_backupDir, true); } catch { }
            }
            try { if (Directory.Exists(overlayDir)) Directory.Delete(overlayDir, true); } catch { }
            throw;
        }
    }

    public static string InjectOverlaySearchPath(string gameInfoText)
    {
        if (gameInfoText.Contains(OverlayFolderName, StringComparison.OrdinalIgnoreCase))
            return gameInfoText;
        var m = GameCsgoLineRegex().Match(gameInfoText);
        if (!m.Success)
            return gameInfoText;
        var insert = $"{m.Groups[1].Value}Game\t{OverlayFolderName}\r\n{m.Value}";
        return gameInfoText.Remove(m.Index, m.Length).Insert(m.Index, insert);
    }

    public void Restore()
    {
        if (!_mounted || _restored) return;
        var bak = Path.Combine(_backupDir, "gameinfo.gi.bak");
        bool fileRestored = !File.Exists(bak);
        try
        {
            if (File.Exists(bak))
            {
                ReplaceFileAtomically(bak, _gameInfoPath, copySource: true, restoreReadOnly: _wasReadOnly);
                fileRestored = true;
                try { Directory.Delete(_backupDir, true); } catch { }
            }
            var overlayDir = Path.Combine(Path.GetFullPath(Path.Combine(_csgoDir, "..")), OverlayFolderName);
            if (Directory.Exists(overlayDir))
            {
                try { Directory.Delete(overlayDir, true); } catch { }
            }
            if (fileRestored)
                _restored = true;
        }
        catch { }
    }

    public void Dispose() => Restore();

    [GeneratedRegex(@"^([ \t]*)Game[ \t]+csgo[ \t]*\r?$", RegexOptions.Multiline | RegexOptions.IgnoreCase)]
    private static partial Regex GameCsgoLineRegex();
}
