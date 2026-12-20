using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace CS2Clipper.Core.Archive;

/// <summary>Pure parsing helpers for DepotDownloader's console protocol.</summary>
public static partial class DepotDownloaderOutput
{
    public const string QrHeading = "Use the Steam Mobile App to sign in with this QR code:";

    public static bool IsQrArtLine(string line)
    {
        if (line.Length == 0) return false;
        foreach (var c in line)
            if (c is not (' ' or '\t' or '█' or '▀' or '▄' or '■' or '□' or '▛' or '▜' or '▙' or '▟'))
                return false;
        return true;
    }

    /// <summary>Captures full-block QR rows, including all-space quiet-zone rows, only while active.</summary>
    public sealed class QrCapture
    {
        private readonly StringBuilder _text = new();
        private bool _active;

        public string Text => _text.ToString();

        public string? Capture(string line)
        {
            if (line.Contains(QrHeading, StringComparison.OrdinalIgnoreCase) ||
                line.Contains("The QR code has changed", StringComparison.OrdinalIgnoreCase))
            {
                _text.Clear();
                _active = true;
                return "";
            }

            if (!_active) return null;
            if (!IsQrArtLine(line))
            {
                _active = false;
                return null;
            }

            _text.AppendLine(line);
            return _text.ToString();
        }
    }

    public static string? TryParseSavedAccount(string line)
    {
        var match = SavedAccountRegex().Match(line);
        return match.Success ? match.Groups["account"].Value.Trim() : null;
    }

    public static string? FindAuthenticationFailure(IEnumerable<string> lines)
    {
        foreach (var line in lines)
        {
            if (line.Contains("Unable to get steam3 credentials", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Failed to authenticate with Steam", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Enter account password", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Access token was rejected", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Unable to login to Steam3", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("This account is protected by Steam Guard", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Error: InitializeSteam failed", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("InvalidPassword", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
                return line;
        }
        return null;
    }

    public static bool IsAuthenticationFailure(string text) =>
        FindAuthenticationFailure(text.Replace("\r", "\n").Split('\n', StringSplitOptions.RemoveEmptyEntries)) != null;

    /// <summary>
    /// DepotDownloader 3.4.0 gracefully skips depots the account cannot access and still exits
    /// zero; in manifest-only mode (no explicit -depot pin) such a denial is NOT fatal — the
    /// manifest parser simply never sees that depot, and the planner/verifier fail closed on any
    /// missing required file. A denial is fatal only when the denied depot was explicitly pinned
    /// via -depot, or when DepotDownloader failed to obtain a key/manifest code for a depot it
    /// was actually processing.
    /// </summary>
    public static string? FindDepotAccessFailure(IEnumerable<string> lines, IReadOnlySet<uint> pinnedDepots)
    {
        foreach (var line in lines)
        {
            if (line.Contains("No valid depot key", StringComparison.OrdinalIgnoreCase) ||
                line.Contains("No manifest request code was returned", StringComparison.OrdinalIgnoreCase))
                return line;

            if (!line.Contains("not available from this account", StringComparison.OrdinalIgnoreCase))
                continue;

            // Unparseable phrasing: fail closed. A parseable denial is fatal only when the
            // depot was explicitly pinned for download; otherwise it is an optional skip.
            var denied = TryParseDeniedDepotId(line);
            if (!denied.HasValue || pinnedDepots.Contains(denied.Value))
                return line;
        }
        return null;
    }

    /// <summary>Parses the depot id from "Depot 2347777 is not available from this account."</summary>
    public static uint? TryParseDeniedDepotId(string line)
    {
        var match = DeniedDepotRegex().Match(line);
        return match.Success && uint.TryParse(match.Groups["depot"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id)
            ? id
            : null;
    }

    public static string FailureSummary(IEnumerable<string> lines, string priorityLine, int maxCharacters = 1200)
    {
        if (maxCharacters < 1) throw new ArgumentOutOfRangeException(nameof(maxCharacters));
        var tail = lines.TakeLast(4).Where(line => !string.Equals(line, priorityLine, StringComparison.Ordinal));
        var text = string.Join(Environment.NewLine, new[] { priorityLine }.Concat(tail)).Trim();
        return text.Length <= maxCharacters ? text : text[..(maxCharacters - 1)] + "…";
    }

    public static (long? Compressed, long? Uncompressed) ParseTotalDownloaded(IEnumerable<string> lines)
    {
        long? compressed = null, uncompressed = null;
        foreach (var line in lines)
        {
            var match = TotalDownloadedRegex().Match(line);
            if (!match.Success) continue;
            if (long.TryParse(match.Groups["compressed"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var c))
                compressed = c;
            if (long.TryParse(match.Groups["uncompressed"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var u))
                uncompressed = u;
        }
        return (compressed, uncompressed);
    }

    public static string ErrorTail(IEnumerable<string> lines, int maxCharacters = 3000)
    {
        var text = string.Join(Environment.NewLine, lines.TakeLast(24)).Trim();
        if (text.Length <= maxCharacters) return text;
        return text[^maxCharacters..];
    }

    [GeneratedRegex(@"Depot\s+(?<depot>[0-9]+)\s+is not available from this account", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DeniedDepotRegex();

    [GeneratedRegex(@"Success! Next time you can login with -username (?<account>.+?) -remember-password instead of -qr", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SavedAccountRegex();

    [GeneratedRegex(@"Total downloaded:\s*(?<compressed>[0-9]+)\s*bytes\s*\((?<uncompressed>[0-9]+)\s*bytes uncompressed\)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex TotalDownloadedRegex();
}
