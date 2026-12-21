using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using ClipSharp.Core.Config;

namespace ClipSharp.Core.Suite;

public static class SuiteProtocol
{
    public const string LedgerUpdatedEventName = @"Local\CSharpSuite_LedgerUpdated";
    public const string ClipActionReadyEventName = @"Local\ClipSharp_ActionReady";
    public const string CoachActionReadyEventName = @"Local\CoachSharp_ActionReady";
    public const string ClipPointerFileName = "suite.json";
    public const string CoachPointerFileName = "suite_coach.json";
    public const string ClipActionFileName = "clipsharp_action.json";
    public const string CoachActionFileName = "coachsharp_action.json";
    public const string OpenMatchAction = "open_match";
    public const string RenderDeathClipAction = "render_death_clip";
    public const int StaleActionSeconds = 30;
}

public sealed record SuitePointerDto(
    [property: JsonPropertyName("exe_path")] string ExePath,
    [property: JsonPropertyName("pid")] int Pid,
    [property: JsonPropertyName("updated_at_utc")] long UpdatedAtUtc,
    [property: JsonPropertyName("version")] string Version);

public sealed record SuiteActionDto(
    [property: JsonPropertyName("action")] string Action,
    [property: JsonPropertyName("match_id")] string? MatchId = null,
    [property: JsonPropertyName("steamid64")] string? SteamId64 = null,
    [property: JsonPropertyName("demo_path")] string? DemoPath = null,
    [property: JsonPropertyName("round")] int? Round = null,
    [property: JsonPropertyName("tick")] int? Tick = null,
    [property: JsonPropertyName("created_at_utc")] long CreatedAtUtc = 0);

public static class SuiteActionValidator
{
    public static bool IsValidAction(string? action) =>
        action is SuiteProtocol.OpenMatchAction or SuiteProtocol.RenderDeathClipAction;

    public static bool IsSafeMatchId(string? matchId)
    {
        if (string.IsNullOrWhiteSpace(matchId)) return false;
        if (!string.Equals(matchId, matchId.Trim(), StringComparison.Ordinal)) return false;
        if (matchId.Length > 256) return false;
        foreach (var ch in matchId)
        {
            if (char.IsControl(ch) || ch is '/' or '\\' or '"')
                return false;
        }
        return true;
    }

    public static bool IsValidSteamId64(string? value)
    {
        if (string.IsNullOrEmpty(value)) return false;
        foreach (var ch in value)
        {
            if (!char.IsAsciiDigit(ch)) return false;
        }
        return ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var sid) && sid > 0;
    }

    public static bool IsSafeDemoPath(string? demoPath, string? allowedRoot = null)
    {
        if (string.IsNullOrWhiteSpace(demoPath)) return false;
        if (!string.Equals(demoPath, demoPath.Trim(), StringComparison.Ordinal)) return false;
        if (demoPath.IndexOf('\0') >= 0 || demoPath.IndexOfAny(Path.GetInvalidPathChars()) >= 0) return false;

        var norm = demoPath.Replace('/', '\\');
        if (norm.StartsWith(@"\\?\", StringComparison.Ordinal) ||
            norm.StartsWith(@"\\.\", StringComparison.Ordinal) ||
            norm.StartsWith(@"\??\", StringComparison.Ordinal))
            return false;

        var invalidFileChars = Path.GetInvalidFileNameChars();
        bool isUnc = norm.StartsWith(@"\\", StringComparison.Ordinal);
        string[] segments;

        if (isUnc)
        {
            if (string.IsNullOrWhiteSpace(allowedRoot)) return false;
            if (norm.IndexOf(':') >= 0) return false;
            var uncParts = norm[2..].Split('\\');
            if (uncParts.Length < 3 || uncParts.Any(string.IsNullOrEmpty)) return false;
            segments = uncParts;
        }
        else
        {
            if (norm.Length < 4 || !char.IsAsciiLetter(norm[0]) || norm[1] != ':' || norm[2] != '\\')
                return false;
            if (norm.IndexOf(':', 2) >= 0) return false;
            segments = norm[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 0) return false;
        }

        foreach (var segment in segments)
        {
            if (segment == ".." || segment.IndexOfAny(invalidFileChars) >= 0)
                return false;
        }

        if (!Path.IsPathFullyQualified(demoPath)) return false;
        if (!string.Equals(Path.GetExtension(demoPath), ".dem", StringComparison.OrdinalIgnoreCase)) return false;

        try
        {
            var full = Path.GetFullPath(demoPath);
            if (!string.Equals(Path.GetExtension(full), ".dem", StringComparison.OrdinalIgnoreCase))
                return false;

            if (!string.IsNullOrWhiteSpace(allowedRoot))
            {
                var rootNorm = allowedRoot.Replace('/', '\\');
                if (rootNorm.StartsWith(@"\\?\", StringComparison.Ordinal) ||
                    rootNorm.StartsWith(@"\\.\", StringComparison.Ordinal) ||
                    rootNorm.StartsWith(@"\??\", StringComparison.Ordinal))
                    return false;

                bool rootIsUnc = rootNorm.StartsWith(@"\\", StringComparison.Ordinal);
                if (isUnc != rootIsUnc) return false;

                var fullRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(allowedRoot));
                if (string.Equals(fullRoot, full, StringComparison.OrdinalIgnoreCase))
                    return false;

                var prefix = Path.EndsInDirectorySeparator(fullRoot)
                    ? fullRoot
                    : fullRoot + Path.DirectorySeparatorChar;
                if (!full.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    return false;
            }

            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsValid(SuiteActionDto? dto, long? nowUtcSeconds = null, string? allowedRoot = null)
    {
        if (dto == null) return false;
        if (!IsValidAction(dto.Action)) return false;
        if (dto.CreatedAtUtc <= 0) return false;
        if (dto.Round is < 0 || dto.Tick is < 0) return false;
        if (dto.MatchId is not null && !IsSafeMatchId(dto.MatchId)) return false;
        if (dto.SteamId64 is not null && !IsValidSteamId64(dto.SteamId64)) return false;
        if (dto.Action == SuiteProtocol.RenderDeathClipAction &&
            (dto.MatchId is null || dto.SteamId64 is null || dto.Round is null || dto.Tick is null))
            return false;

        var now = nowUtcSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var minAllowed = now - SuiteProtocol.StaleActionSeconds;
        var maxAllowed = now + SuiteProtocol.StaleActionSeconds;
        if (dto.CreatedAtUtc < minAllowed || dto.CreatedAtUtc > maxAllowed) return false;

        if (dto.DemoPath is not null && !IsSafeDemoPath(dto.DemoPath, allowedRoot)) return false;
        return true;
    }

    public static SuiteActionDto? ParseAndValidate(string? json, long? nowUtcSeconds = null, string? allowedRoot = null)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var dto = JsonSerializer.Deserialize(json, CoreJsonContext.Default.SuiteActionDto);
            return IsValid(dto, nowUtcSeconds, allowedRoot) ? dto : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

public static class CliActionParser
{
    public static SuiteActionDto? Parse(string[]? args, long? nowUtcSeconds = null)
    {
        if (args == null || args.Length == 0) return null;

        var now = nowUtcSeconds ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var head = args[0];

        if (string.IsNullOrWhiteSpace(head)) return null;

        SuiteActionDto? dto;
        if (!head.StartsWith("-", StringComparison.Ordinal))
        {
            if (args.Length != 1 || !SuiteActionValidator.IsSafeDemoPath(head))
                return null;
            dto = new SuiteActionDto(
                Action: SuiteProtocol.OpenMatchAction,
                DemoPath: head,
                CreatedAtUtc: now);
        }
        else if (string.Equals(head, "--open-match", StringComparison.OrdinalIgnoreCase))
        {
            dto = ParseOpenMatch(args, now);
        }
        else if (string.Equals(head, "--demo", StringComparison.OrdinalIgnoreCase))
        {
            if (args.Length != 2 || !TryTakeValue(args, 1, out var demoPath) || !SuiteActionValidator.IsSafeDemoPath(demoPath))
                return null;
            dto = new SuiteActionDto(
                Action: SuiteProtocol.OpenMatchAction,
                DemoPath: demoPath,
                CreatedAtUtc: now);
        }
        else if (string.Equals(head, "--render-death", StringComparison.OrdinalIgnoreCase))
        {
            dto = ParseRenderDeath(args, now);
        }
        else
        {
            return null;
        }

        return SuiteActionValidator.IsValid(dto, now) ? dto : null;
    }

    private static SuiteActionDto? ParseOpenMatch(string[] args, long now)
    {
        if (args.Length < 2 || !TryTakeValue(args, 1, out var matchId) || !SuiteActionValidator.IsSafeMatchId(matchId))
            return null;

        string? demoPath = null;
        for (int i = 2; i < args.Length; i += 2)
        {
            if (!string.Equals(args[i], "--demo", StringComparison.OrdinalIgnoreCase) || demoPath != null)
                return null;
            if (!TryTakeValue(args, i + 1, out var val) || !SuiteActionValidator.IsSafeDemoPath(val))
                return null;
            demoPath = val;
        }

        return new SuiteActionDto(
            Action: SuiteProtocol.OpenMatchAction,
            MatchId: matchId,
            DemoPath: demoPath,
            CreatedAtUtc: now);
    }

    private static SuiteActionDto? ParseRenderDeath(string[] args, long now)
    {
        string? matchId = null;
        string? steamId = null;
        string? demoPath = null;
        int? round = null;
        int? tick = null;

        for (int i = 1; i < args.Length; i += 2)
        {
            var flag = args[i];
            if (!TryTakeValue(args, i + 1, out var val))
                return null;

            if (string.Equals(flag, "--match", StringComparison.OrdinalIgnoreCase))
            {
                if (matchId != null || !SuiteActionValidator.IsSafeMatchId(val)) return null;
                matchId = val;
            }
            else if (string.Equals(flag, "--steamid", StringComparison.OrdinalIgnoreCase))
            {
                if (steamId != null || !SuiteActionValidator.IsValidSteamId64(val)) return null;
                steamId = val;
            }
            else if (string.Equals(flag, "--round", StringComparison.OrdinalIgnoreCase))
            {
                if (round != null || !int.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out var r) || r < 0)
                    return null;
                round = r;
            }
            else if (string.Equals(flag, "--tick", StringComparison.OrdinalIgnoreCase))
            {
                if (tick != null || !int.TryParse(val, NumberStyles.None, CultureInfo.InvariantCulture, out var t) || t < 0)
                    return null;
                tick = t;
            }
            else if (string.Equals(flag, "--demo", StringComparison.OrdinalIgnoreCase))
            {
                if (demoPath != null || !SuiteActionValidator.IsSafeDemoPath(val)) return null;
                demoPath = val;
            }
            else
            {
                return null;
            }
        }

        if (matchId == null || steamId == null || round == null || tick == null)
            return null;

        return new SuiteActionDto(
            Action: SuiteProtocol.RenderDeathClipAction,
            MatchId: matchId,
            SteamId64: steamId,
            DemoPath: demoPath,
            Round: round,
            Tick: tick,
            CreatedAtUtc: now);
    }

    private static bool TryTakeValue(string[] args, int index, out string value)
    {
        value = "";
        if (index >= args.Length) return false;
        var candidate = args[index];
        if (string.IsNullOrWhiteSpace(candidate) || candidate.StartsWith("--", StringComparison.Ordinal))
            return false;
        value = candidate;
        return true;
    }
}
