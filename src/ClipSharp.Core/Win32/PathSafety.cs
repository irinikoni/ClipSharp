using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace ClipSharp.Core.Win32;

/// <summary>
/// Canonical path and single-component helpers for archive and output boundaries.
/// All paths are compared after GetFullPath and with a trailing separator on the root,
/// so a sibling such as archive-evil is never treated as a child of archive.
/// </summary>
public static class PathSafety
{
    private static readonly Regex UnsafeComponentChars = new(@"[^A-Za-z0-9_.-]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    public static string FullPath(string path) =>
        Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));

    public static bool IsWithin(string root, string candidate, bool includeRoot = false)
    {
        try
        {
            var fullRoot = FullPath(root);
            var fullCandidate = FullPath(candidate);
            if (string.Equals(fullRoot, fullCandidate, StringComparison.OrdinalIgnoreCase))
                return includeRoot;
            var prefix = Path.EndsInDirectorySeparator(fullRoot)
                ? fullRoot
                : fullRoot + Path.DirectorySeparatorChar;
            return fullCandidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    public static void EnsureWithin(string root, string candidate, string description, bool includeRoot = false)
    {
        if (!IsWithin(root, candidate, includeRoot))
            throw new InvalidOperationException($"Refusing {description} outside the allowed folder: '{candidate}'.");
    }

    /// <summary>
    /// Converts untrusted display text into one safe file/folder component. A short hash is
    /// appended when substitution occurred so distinct branch/highlight names do not collapse.
    /// </summary>
    public static string SanitizeComponent(string? value, string fallback = "item", int maxLength = 80, bool disambiguate = true)
    {
        var raw = value?.Trim() ?? "";
        var sanitized = UnsafeComponentChars.Replace(raw, "_").Trim(' ', '.', '_');
        if (sanitized.Length == 0) sanitized = fallback;
        if (sanitized is "." or "..") sanitized = fallback;
        if (sanitized.Length > maxLength)
            sanitized = sanitized[..maxLength].TrimEnd(' ', '.', '_');
        if (sanitized.Length == 0) sanitized = fallback;
        if (IsReservedWindowsName(sanitized)) sanitized = "_" + sanitized;

        if (disambiguate && !string.Equals(raw, sanitized, StringComparison.Ordinal))
        {
            var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..8].ToLowerInvariant();
            var suffix = $"_{hash}";
            if (sanitized.Length + suffix.Length > maxLength)
                sanitized = sanitized[..Math.Max(1, maxLength - suffix.Length)].TrimEnd(' ', '.', '_');
            sanitized += suffix;
        }
        return sanitized;
    }

    private static bool IsReservedWindowsName(string value)
    {
        var name = value.Split('.')[0];
        if (name.Equals("CON", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("PRN", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("AUX", StringComparison.OrdinalIgnoreCase) ||
            name.Equals("NUL", StringComparison.OrdinalIgnoreCase))
            return true;
        return (name.Length == 4 &&
                (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) ||
                 name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase)) &&
                name[3] is >= '1' and <= '9');
    }

    public static void EnsureSafeRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || Path.IsPathRooted(relativePath) ||
            (relativePath.Length >= 2 && char.IsLetter(relativePath[0]) && relativePath[1] == ':'))
            throw new InvalidOperationException("A relative, non-empty archive path is required.");
        var normalized = relativePath.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar);
        foreach (var part in normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            if (part is "." or ".." || part.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
                throw new InvalidOperationException($"Unsafe archive relative path: '{relativePath}'.");
        }
    }

    /// <summary>Recognizes a CS2 root, game folder, or game/csgo folder and returns game/csgo.</summary>
    public static string? ResolveCs2CsgoDir(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return null;
        try
        {
            var full = FullPath(rawPath.Trim().Trim('"'));
            static bool HasCs2Binary(string gameDir) =>
                File.Exists(Path.Combine(gameDir, "bin", "win64", "cs2.exe")) ||
                File.Exists(Path.Combine(gameDir, "bin", "linuxsteamrt64", "cs2"));

            // game/csgo: the executable is in the sibling game/bin directory.
            var parentGame = Path.GetFullPath(Path.Combine(full, ".."));
            if (string.Equals(Path.GetFileName(full), "csgo", StringComparison.OrdinalIgnoreCase) &&
                Directory.Exists(full) && HasCs2Binary(parentGame))
                return full;

            // CS2 root: <root>/game/csgo and <root>/game/bin/{win64|linuxsteamrt64}/cs2(.exe).
            var rootGame = Path.Combine(full, "game");
            var rootCsgo = Path.Combine(rootGame, "csgo");
            if (Directory.Exists(rootCsgo) && HasCs2Binary(rootGame))
                return FullPath(rootCsgo);

            // game folder: <root>/game/csgo and <root>/game/bin/{win64|linuxsteamrt64}/cs2(.exe).
            var gameCsgo = Path.Combine(full, "csgo");
            if (Directory.Exists(gameCsgo) && HasCs2Binary(full))
                return FullPath(gameCsgo);
        }
        catch { }
        return null;
    }
}
