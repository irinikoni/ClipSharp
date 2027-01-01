using System.Globalization;
using ClipSharp.Core.Win32;

namespace ClipSharp.Core.Archive;

public sealed class ProtocolRouter
{
    private readonly CasPoolManager _pool;
    private readonly BlueprintService _blueprints;

    public ProtocolRouter(CasPoolManager pool, BlueprintService blueprints)
    {
        _pool = pool;
        _blueprints = blueprints;
    }

    public static bool IsProtocolCompatible(
        int demoProtocol,
        int buildProtocol,
        IReadOnlyList<Cs2BetaBranch>? branches = null)
    {
        if (demoProtocol == buildProtocol) return true;
        if (buildProtocol < demoProtocol) return false;

        if (branches is { Count: > 0 })
        {
            foreach (var b in branches)
            {
                // Each Valve beta checkpoint branch marks the final build before a breaking update:
                // a demo cannot cross strictly past a checkpoint branch (demo <= branch < build).
                if (b.Protocol >= demoProtocol && b.Protocol < buildProtocol)
                    return false;
            }
            return (buildProtocol - demoProtocol) <= 25;
        }

        return (buildProtocol - demoProtocol) <= 10;
    }

    public string ClassifyStatus(
        int? demoProtocol,
        string? liveCsgoDir,
        IReadOnlyList<Cs2BetaBranch>? branches = null,
        IReadOnlyList<string>? extraArchivedBuilds = null)
    {
        if (!demoProtocol.HasValue) return "unknown";

        var livePatch = SteamEnvironment.ReadPatchVersion(liveCsgoDir);
        var liveProto = SteamEnvironment.PatchVersionToProtocol(livePatch);
        if (liveProto.HasValue && IsProtocolCompatible(demoProtocol.Value, liveProto.Value, branches))
            return "live_ready";

        var archived = _pool.DiscoverArchivedBuilds(extraArchivedBuilds);
        var bestBuild = archived
            .Where(b => b.Protocol.HasValue && IsProtocolCompatible(demoProtocol.Value, b.Protocol.Value, branches))
            .OrderBy(b => b.Protocol!.Value - demoProtocol.Value)
            .ThenByDescending(b => b.CanDelete)
            .ThenBy(b => b.Id, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (bestBuild != null)
            return bestBuild.Source == "overlay" ? "overlay_ready" : "anchor_ready";

        var matchBranch = GuidedAcquisitionPlanner.FindClosestCompatibleBranch(demoProtocol.Value, branches);
        if (matchBranch != null)
            return $"needs_branch_{matchBranch.Name}";

        foreach (var bp in _blueprints.LoadAll(_pool.ArchiveRoot))
        {
            var anchorCsgo = Path.Combine(_pool.AnchorsDir, bp.PackId, "game", "csgo");
            bool anchorInstalled =
                File.Exists(Path.GetFullPath(Path.Combine(anchorCsgo, "..", "bin", "win64", "cs2.exe"))) ||
                File.Exists(Path.GetFullPath(Path.Combine(anchorCsgo, "..", "bin", "linuxsteamrt64", "cs2")));

            if (anchorInstalled && bp.AnchorProtocol == demoProtocol.Value)
                return "anchor_ready";

            if (bp.ProtocolMap.ContainsKey(demoProtocol.Value.ToString(CultureInfo.InvariantCulture)))
                return anchorInstalled ? "needs_overlay" : $"needs_pack_{bp.PackId}";
        }

        return "incompatible";
    }

    public string? ResolveCsgoDir(
        int? demoProtocol,
        string? steamPath,
        IReadOnlyList<Cs2BetaBranch>? branches = null,
        IReadOnlyList<string>? extraArchivedBuilds = null,
        string? csgoDirOverride = null)
    {
        var liveCsgo = SteamEnvironment.FindCsgoDir(steamPath, csgoDirOverride);
        if (!demoProtocol.HasValue) return liveCsgo;

        var liveProto = SteamEnvironment.PatchVersionToProtocol(SteamEnvironment.ReadPatchVersion(liveCsgo));
        if (liveProto.HasValue && IsProtocolCompatible(demoProtocol.Value, liveProto.Value, branches))
            return liveCsgo;

        var archived = _pool.DiscoverArchivedBuilds(extraArchivedBuilds);
        var bestBuild = archived
            .Where(b => b.Protocol.HasValue && IsProtocolCompatible(demoProtocol.Value, b.Protocol.Value, branches))
            .OrderBy(b => b.Protocol!.Value - demoProtocol.Value)
            .ThenByDescending(b => b.CanDelete)
            .ThenBy(b => b.Id, StringComparer.OrdinalIgnoreCase)
            .FirstOrDefault();
        if (bestBuild != null)
            return bestBuild.CsgoDir;

        // Never silently launch an incompatible live build. The caller will surface a
        // clear error and leave the user's config untouched instead of attempting a doomed render.
        return null;
    }
}
