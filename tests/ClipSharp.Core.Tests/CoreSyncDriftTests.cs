using Xunit;

namespace ClipSharp.Core.Tests;

public sealed class CoreSyncDriftTests
{
    private static readonly string[] SharedFiles =
    [
        @"Demos\CoachingModels.cs",
        @"Demos\CoachingTelemetry.cs",
        @"Demos\CoachingEngine.cs",
        @"Demos\DemoAnalyzer.cs",
        @"Demos\DemoModels.cs",
        @"Data\MatchLedgerStore.cs",
        @"Steam\Cs2GsiListener.cs",
        @"Suite\SuiteProtocol.cs",
        @"Win32\SteamEnvironment.cs",
    ];

    private static string? FindRepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir != null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "ClipSharp.sln")) &&
                Directory.Exists(Path.Combine(dir.FullName, "src", "ClipSharp.Core")))
            {
                return dir.FullName;
            }
            dir = dir.Parent;
        }
        return null;
    }

    private static string? FindSiblingCoachCore(string clipRepoRoot)
    {
        var repoInfo = new DirectoryInfo(clipRepoRoot);
        var suiteRoot = repoInfo.Parent;
        if (suiteRoot == null) return null;

        string siblingName = repoInfo.Name switch
        {
            var n when n.EndsWith(" Prototype", StringComparison.OrdinalIgnoreCase) => "CoachSharp Prototype",
            var n when n.EndsWith(" Live", StringComparison.OrdinalIgnoreCase) => "CoachSharp Live",
            _ => "CoachSharp",
        };

        var candidate = Path.Combine(suiteRoot.FullName, siblingName, "src", "CoachSharp.Core");
        return Directory.Exists(candidate) ? candidate : null;
    }

    private static string ReadNormalized(string path, string fromNs, string toNs)
    {
        var text = File.ReadAllText(path);
        if (text.Length > 0 && text[0] == '\uFEFF')
            text = text[1..];
        text = text.Replace("\r\n", "\n").Replace("\r", "\n");
        return fromNs == toNs ? text : text.Replace(fromNs, toNs, StringComparison.Ordinal);
    }

    [Fact]
    public void SharedCoreFiles_MatchSiblingCoachSharp_WhenPresent()
    {
        var clipRepoRoot = FindRepoRoot();
        if (clipRepoRoot == null) return;

        var coachCore = FindSiblingCoachCore(clipRepoRoot);
        if (coachCore == null) return; // Standalone clone without sibling CoachSharp

        var clipCore = Path.Combine(clipRepoRoot, "src", "ClipSharp.Core");
        var drifted = new List<string>();

        foreach (var rel in SharedFiles)
        {
            var coachPath = Path.Combine(coachCore, rel);
            var clipPath = Path.Combine(clipCore, rel);

            if (!File.Exists(coachPath))
            {
                drifted.Add($"MISSING_IN_COACH: {rel}");
                continue;
            }
            if (!File.Exists(clipPath))
            {
                drifted.Add($"MISSING_IN_CLIP: {rel}");
                continue;
            }

            var coachNorm = ReadNormalized(coachPath, "CoachSharp.Core", "ClipSharp.Core");
            var clipNorm = ReadNormalized(clipPath, "ClipSharp.Core", "ClipSharp.Core");
            if (!string.Equals(coachNorm, clipNorm, StringComparison.Ordinal))
                drifted.Add($"DRIFT: {rel}");
        }

        Assert.True(
            drifted.Count == 0,
            "Shared Core files drifted from sibling CoachSharp:\n  " +
            string.Join("\n  ", drifted) +
            "\nRun scripts\\sync-core.ps1 -Direction Check to inspect.");
    }
}
