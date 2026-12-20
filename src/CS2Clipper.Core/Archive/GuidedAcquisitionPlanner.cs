using CS2Clipper.Core.Win32;

namespace CS2Clipper.Core.Archive;

/// <summary>
/// Chooses Steam checkpoint branches for automatic delta and guided snapshots. Render and
/// Archive Packs share exactly the same compatibility decision; only the acquisition mechanism
/// differs (pinned depot delta versus user-selected Steam beta).
/// </summary>
public static class GuidedAcquisitionPlanner
{
    public static Cs2BetaBranch? FindClosestCompatibleBranch(
        int demoProtocol,
        IReadOnlyList<Cs2BetaBranch>? branches)
    {
        if (demoProtocol <= 0 || branches is not { Count: > 0 }) return null;

        return branches
            .Where(b => !string.IsNullOrWhiteSpace(b.Name) && b.Protocol > 0 &&
                        ProtocolRouter.IsProtocolCompatible(demoProtocol, b.Protocol, branches))
            .OrderBy(b => b.Protocol - demoProtocol)
            .ThenBy(b => b.Name, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
    }

    public static List<Cs2BetaBranch> FindCheckpointTargets(
        IEnumerable<int> demoProtocols,
        IReadOnlyList<Cs2BetaBranch>? branches)
    {
        var targets = new List<Cs2BetaBranch>();
        foreach (var protocol in demoProtocols.Where(p => p > 0).Distinct().OrderByDescending(p => p))
        {
            var target = FindClosestCompatibleBranch(protocol, branches);
            if (target == null || targets.Any(t => t.Protocol == target.Protocol &&
                    string.Equals(t.Name, target.Name, StringComparison.OrdinalIgnoreCase)))
                continue;
            targets.Add(target);
        }

        return targets
            .OrderBy(t => t.Protocol)
            .ThenBy(t => t.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }
}
