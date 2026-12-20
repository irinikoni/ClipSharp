using System.Security.Cryptography;
using CS2Clipper.Core.Win32;

namespace CS2Clipper.Core.Archive;

/// <summary>
/// Compares a pinned target manifest with local build sources. Only verified unchanged,
/// non-mutable files from complete archived builds may be hardlinked; incomplete-base, changed,
/// read-only, config, signature, and live-fallback files are independent staging copies.
/// </summary>
public static class DeltaAcquisitionPlanner
{
    private const int UserConfigFlags = 1 | 2;
    private const int SymlinkFlag = 512;

    public static IReadOnlyList<CasPoolManager.ArchivedBuildInfo> RankBaseCandidates(
        IEnumerable<CasPoolManager.ArchivedBuildInfo> builds,
        int targetProtocol)
    {
        return builds
            .Where(b => b.Protocol.HasValue && b.CanDelete &&
                        b.Source is "pack" or "snapshot" or "branch")
            .OrderByDescending(b => b.IsComplete)
            .ThenBy(b => Math.Abs((long)b.Protocol!.Value - targetProtocol))
            .ThenBy(b => b.Protocol!.Value)
            .ThenBy(b => b.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static DeltaAcquisitionPlan CreatePlan(
        DepotManifestSet manifests,
        string branchName,
        int targetProtocol,
        CasPoolManager.ArchivedBuildInfo? baseBuild = null,
        string? baseRoot = null,
        IProgress<DepotBackendProgress>? progress = null,
        CancellationToken ct = default,
        string? fallbackRoot = null)
    {
        if (string.IsNullOrWhiteSpace(branchName)) throw new ArgumentException("A target branch is required.", nameof(branchName));
        if (targetProtocol <= 0) throw new ArgumentOutOfRangeException(nameof(targetProtocol));
        if (baseBuild != null && string.IsNullOrWhiteSpace(baseRoot))
            throw new ArgumentException("A base build requires its root directory.", nameof(baseRoot));

        var planned = new List<DeltaPlannedFile>();
        long targetBytes = 0, reusedBytes = 0, hardlinkBytes = 0, changedBytes = 0, missingBytes = 0, localCopyBytes = 0;
        long fallbackReusedBytes = 0;
        var sourceRoot = string.IsNullOrWhiteSpace(baseRoot) ? null : PathSafety.FullPath(baseRoot);
        var fallbackSourceRoot = string.IsNullOrWhiteSpace(fallbackRoot) ? null : PathSafety.FullPath(fallbackRoot);
        if (fallbackSourceRoot != null && sourceRoot != null &&
            string.Equals(fallbackSourceRoot, sourceRoot, StringComparison.OrdinalIgnoreCase))
            fallbackSourceRoot = null;
        foreach (var link in manifests.Files.Where(f => (f.Flags & SymlinkFlag) != 0))
            throw new InvalidDataException($"Target manifest contains unsupported symlink '{link.RelativePath}'. Refusing to publish an ambiguous payload.");
        var files = manifests.Files
            .Where(ShouldIncludeManifestFile)
            .OrderBy(f => f.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToList();

        foreach (var file in files)
        {
            ct.ThrowIfCancellationRequested();
            ValidateTargetPath(file.RelativePath);
            targetBytes = SaturatingAdd(targetBytes, file.Size);
            string? source = null;
            var kind = DeltaReuseKind.Download;
            var unchanged = false;
            var primarySource = sourceRoot == null ? null : FindExistingSource(sourceRoot, file.RelativePath);
            var exactSource = primarySource != null && IsExactMatch(primarySource, file) ? primarySource : null;
            var usedFallback = false;

            // The optional fallback is normally the changing live CS2 installation. Only exact
            // matches are accepted, and they are always copied so Steam can never mutate staging.
            if (exactSource == null && fallbackSourceRoot != null)
            {
                var fallbackSource = FindExistingSource(fallbackSourceRoot, file.RelativePath);
                if (fallbackSource != null && IsExactMatch(fallbackSource, file))
                {
                    exactSource = fallbackSource;
                    usedFallback = true;
                }
            }

            if (exactSource != null)
            {
                source = exactSource;
                unchanged = true;
                reusedBytes = SaturatingAdd(reusedBytes, file.Size);
                if (usedFallback)
                {
                    kind = DeltaReuseKind.Copy;
                    localCopyBytes = SaturatingAdd(localCopyBytes, file.Size);
                    fallbackReusedBytes = SaturatingAdd(fallbackReusedBytes, file.Size);
                }
                else if (baseBuild?.IsComplete != true)
                {
                    // An interrupted tree has no immutability guarantee. Reuse its bytes only as
                    // independent copies so later writes cannot corrupt the published snapshot.
                    kind = DeltaReuseKind.Copy;
                    localCopyBytes = SaturatingAdd(localCopyBytes, file.Size);
                }
                else if ((File.GetAttributes(source) & FileAttributes.ReadOnly) != 0 ||
                         CasPoolManager.IsMutableRuntimePath(file.RelativePath))
                {
                    // Never hardlink read-only or runtime-written files: their attributes and
                    // contents belong to the shared inode and could alter the base pack.
                    kind = DeltaReuseKind.Copy;
                    localCopyBytes = SaturatingAdd(localCopyBytes, file.Size);
                }
                else
                {
                    kind = DeltaReuseKind.Hardlink;
                    hardlinkBytes = SaturatingAdd(hardlinkBytes, file.Size);
                }
            }
            else if (primarySource != null)
            {
                // Preserve the primary mismatched file for downloader validation/chunk reuse.
                source = primarySource;
                kind = DeltaReuseKind.Copy;
                changedBytes = SaturatingAdd(changedBytes, file.Size);
                localCopyBytes = SaturatingAdd(localCopyBytes, file.Size);
            }
            else
            {
                missingBytes = SaturatingAdd(missingBytes, file.Size);
            }

            planned.Add(new DeltaPlannedFile(file, kind, source, unchanged));
            if (planned.Count % 128 == 0)
                progress?.Report(new DepotBackendProgress($"Compared {planned.Count}/{files.Count} files with local build sources..."));
        }

        var plannedPaths = planned.Select(f => f.ManifestFile.RelativePath).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var required in new[]
                 {
                     "game/bin/win64/cs2.exe",
                     "game/csgo/steam.inf",
                     "game/csgo/cfg/user_keys_default.vcfg",
                 })
            if (!plannedPaths.Contains(required))
                throw new InvalidDataException($"The target manifest is missing required runtime file '{required}'.");

        return new DeltaAcquisitionPlan
        {
            BranchName = branchName,
            TargetProtocol = targetProtocol,
            Depots = manifests.Depots,
            Files = planned,
            BasePackId = baseBuild?.Id,
            BaseProtocol = baseBuild?.Protocol,
            BaseRoot = sourceRoot,
            TargetDataBytes = targetBytes,
            ReusedBytes = reusedBytes,
            FallbackReusedBytes = fallbackReusedBytes,
            HardlinkBytes = hardlinkBytes,
            ChangedBytes = changedBytes,
            MissingBytes = missingBytes,
            LocalCopyBytes = localCopyBytes,
        };
    }

    private static string? FindExistingSource(string sourceRoot, string relativePath)
    {
        var source = PathSafety.FullPath(Path.Combine(sourceRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        PathSafety.EnsureWithin(sourceRoot, source, "a delta base file");
        if (!File.Exists(source)) return null;
        EnsureNoReparsePoints(sourceRoot, source);
        return source;
    }

    private static bool IsExactMatch(string source, DepotManifestFile file)
    {
        var info = new FileInfo(source);
        return info.Length == file.Size &&
               ComputeSha1(source).Equals(file.Sha1Hex, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ShouldIncludeManifestFile(DepotManifestFile file)
    {
        if (CasPoolManager.IsCsgoConfigPath(file.RelativePath))
            return (file.Flags & UserConfigFlags) == 0 || CasPoolManager.IsRequiredLaunchConfigPath(file.RelativePath);
        if (CasPoolManager.IsRuntimeSignaturePath(file.RelativePath) || CasPoolManager.IsGameInfoPath(file.RelativePath))
            return (file.Flags & UserConfigFlags) == 0;
        return (file.Flags & UserConfigFlags) == 0 && !CasPoolManager.IsMutableRuntimePath(file.RelativePath);
    }

    private static void EnsureNoReparsePoints(string sourceRoot, string source)
    {
        if ((File.GetAttributes(source) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidDataException($"Delta base file '{source}' is a reparse point; refusing to follow or hardlink it.");

        var root = PathSafety.FullPath(sourceRoot);
        var current = Path.GetDirectoryName(PathSafety.FullPath(source))
            ?? throw new InvalidDataException("Delta base file has no parent directory.");
        while (true)
        {
            PathSafety.EnsureWithin(root, current, "a delta base parent directory", includeRoot: true);
            if (Directory.Exists(current) && (File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException($"Delta base directory '{current}' is a reparse point; refusing to follow it.");
            if (string.Equals(PathSafety.FullPath(current), root, StringComparison.OrdinalIgnoreCase)) break;
            current = Directory.GetParent(current)?.FullName
                ?? throw new InvalidDataException("Delta base parent directory escaped the archive root.");
        }
    }

    public static string ComputeSha1(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return Convert.ToHexString(SHA1.HashData(stream)).ToLowerInvariant();
    }

    public static void ValidateTargetPath(string relativePath)
    {
        PathSafety.EnsureSafeRelativePath(relativePath);
        var normalized = relativePath.Replace('\\', '/');
        if (normalized.Equals("snapshot.complete", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(".DepotDownloader/", StringComparison.OrdinalIgnoreCase) ||
            normalized.StartsWith(".cs2clipper/", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException($"Target manifest path '{relativePath}' collides with CS2 Clipper snapshot metadata.");
    }

    private static long SaturatingAdd(long a, long b)
    {
        try { return checked(a + b); }
        catch (OverflowException) { return long.MaxValue; }
    }
}
