using System.ComponentModel;
using System.Security.Cryptography;
using System.Text.Json.Serialization;
using ClipSharp.Core.Win32;

namespace ClipSharp.Core.Archive;

public sealed record ArchiveHealthProgress(
    [property: JsonPropertyName("phase")] string Phase,
    [property: JsonPropertyName("done")] int Done,
    [property: JsonPropertyName("total")] int Total,
    [property: JsonPropertyName("message")] string Message);

public sealed record ArchiveHealthReport(
    [property: JsonPropertyName("archive_root")] string ArchiveRoot,
    [property: JsonPropertyName("logical_bytes")] long LogicalBytes,
    [property: JsonPropertyName("unique_bytes")] long UniqueBytes,
    [property: JsonPropertyName("hardlink_savings_bytes")] long HardlinkSavingsBytes,
    [property: JsonPropertyName("reclaimable_duplicate_bytes")] long ReclaimableDuplicateBytes,
    [property: JsonPropertyName("overlay_logical_bytes")] long OverlayLogicalBytes,
    [property: JsonPropertyName("overlay_unique_bytes")] long OverlayUniqueBytes,
    [property: JsonPropertyName("scanned_files")] int ScannedFiles,
    [property: JsonPropertyName("mutable_skipped_files")] int MutableSkippedFiles,
    [property: JsonPropertyName("duplicate_group_count")] int DuplicateGroupCount,
    [property: JsonPropertyName("duplicate_file_count")] int DuplicateFileCount,
    [property: JsonPropertyName("skipped_errors")] int SkippedErrors);

public sealed record ArchiveRepairResult(
    [property: JsonPropertyName("archive_root")] string ArchiveRoot,
    [property: JsonPropertyName("repaired_files")] int RepairedFiles,
    [property: JsonPropertyName("reclaimed_bytes")] long ReclaimedBytes,
    [property: JsonPropertyName("duplicate_groups_repaired")] int DuplicateGroupsRepaired,
    [property: JsonPropertyName("mutable_skipped_files")] int MutableSkippedFiles,
    [property: JsonPropertyName("skipped_errors")] int SkippedErrors,
    [property: JsonPropertyName("errors")] List<string> Errors);

public sealed record ArchiveMoveResult(
    [property: JsonPropertyName("ok")] bool Ok,
    [property: JsonPropertyName("source")] string Source,
    [property: JsonPropertyName("destination")] string Destination,
    [property: JsonPropertyName("cross_volume")] bool CrossVolume,
    [property: JsonPropertyName("message")] string Message,
    [property: JsonPropertyName("command_hint")] string? CommandHint);

/// <summary>
/// Read-only archive hardlink health scanner, safe SHA-256-verified hardlink deduplicator,
/// and same-volume archive folder mover. Repair strictly operates inside anchors\* and pool\*
/// and excludes mutable runtime paths, steam.inf, snapshot markers, overlays\, and reparse points.
/// </summary>
public static class ArchiveHealthService
{
    private const int HashBufferBytes = 128 * 1024;
    private const int MaxRecordedErrors = 25;
    private const string SteamCs2FragmentWin = @"steamapps\common\counter-strike global offensive";
    private const string SteamCs2FragmentUnix = "steamapps/common/counter-strike global offensive";

    private sealed record CandidateFile(string Path, (uint Volume, uint IdHigh, uint IdLow) FileId, long Size);

    private sealed record DuplicateGroup(
        long Size,
        byte[] Sha256,
        List<( (uint Volume, uint IdHigh, uint IdLow) FileId, List<string> Paths )> Inodes);

    private sealed record ScanInternalResult(ArchiveHealthReport Report, List<DuplicateGroup> DuplicateGroups);

    public static async Task<ArchiveHealthReport> ScanAsync(
        string archiveRoot,
        CancellationToken ct,
        IProgress<ArchiveHealthProgress>? progress = null)
    {
        var result = await ScanInternalAsync(archiveRoot, ct, progress).ConfigureAwait(false);
        return result.Report;
    }

    public static async Task<ArchiveRepairResult> RepairAsync(
        string archiveRoot,
        CancellationToken ct,
        IProgress<ArchiveHealthProgress>? progress = null,
        string? liveCsgoDir = null)
    {
        if (string.IsNullOrWhiteSpace(archiveRoot))
            return EmptyRepairResult("");

        var fullRoot = PathSafety.FullPath(archiveRoot);
        ValidateSafeArchiveRoot(fullRoot, liveCsgoDir);

        if (!Directory.Exists(fullRoot))
            return EmptyRepairResult(fullRoot);

        var anchorsDir = Path.Combine(fullRoot, "anchors");
        var poolDir = Path.Combine(fullRoot, "pool");
        var overlaysDir = Path.Combine(fullRoot, "overlays");
        EnsureNotReparseIfExists(fullRoot);
        EnsureNotReparseIfExists(anchorsDir);
        EnsureNotReparseIfExists(poolDir);

        var scan = await ScanInternalAsync(fullRoot, ct, progress).ConfigureAwait(false);
        var errors = new List<string>();
        int repairedFiles = 0;
        long reclaimedBytes = 0;
        int duplicateGroupsRepaired = 0;
        int skippedErrors = scan.Report.SkippedErrors;
        int totalGroups = scan.DuplicateGroups.Count;
        int doneGroups = 0;

        foreach (var group in scan.DuplicateGroups)
        {
            ct.ThrowIfCancellationRequested();
            doneGroups++;
            progress?.Report(new ArchiveHealthProgress(
                "repair",
                doneGroups,
                totalGroups,
                $"Repairing duplicate group {doneGroups}/{totalGroups}..."));

            var orderedInodes = group.Inodes
                .OrderBy(i => i.Paths.Any(p => PathSafety.IsWithin(poolDir, p)) ? 0 : 1)
                .ThenBy(i => i.Paths.Min(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase)
                .ToList();

            var canonicalPath = orderedInodes[0].Paths
                .OrderBy(p => PathSafety.IsWithin(poolDir, p) ? 0 : 1)
                .ThenBy(p => p, StringComparer.OrdinalIgnoreCase)
                .First();

            if (!IsRepairablePath(canonicalPath, anchorsDir, poolDir, overlaysDir))
            {
                RecordError(ref skippedErrors, errors, $"Skipped unsafe canonical path: {canonicalPath}");
                continue;
            }

            if (!NativeMethods.TryGetFileInfo(canonicalPath, out var canonicalId, out _, out var canonicalSize) ||
                canonicalSize != group.Size)
            {
                RecordError(ref skippedErrors, errors, $"Canonical file changed before repair: {canonicalPath}");
                continue;
            }

            byte[] canonicalHash;
            try
            {
                canonicalHash = await ComputeSha256Async(canonicalPath, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                RecordError(ref skippedErrors, errors, $"Could not hash canonical {canonicalPath}: {ex.Message}");
                continue;
            }

            if (!CryptographicOperations.FixedTimeEquals(canonicalHash, group.Sha256))
            {
                RecordError(ref skippedErrors, errors, $"Canonical file modified since scan: {canonicalPath}");
                continue;
            }

            bool groupRepairedAny = false;
            foreach (var inode in orderedInodes.Skip(1))
            {
                foreach (var targetPath in inode.Paths.OrderBy(p => p, StringComparer.OrdinalIgnoreCase))
                {
                    ct.ThrowIfCancellationRequested();
                    if (string.Equals(targetPath, canonicalPath, StringComparison.OrdinalIgnoreCase))
                        continue;
                    if (!IsRepairablePath(targetPath, anchorsDir, poolDir, overlaysDir))
                    {
                        RecordError(ref skippedErrors, errors, $"Skipped unsafe target path: {targetPath}");
                        continue;
                    }

                    var targetDir = Path.GetDirectoryName(targetPath);
                    if (string.IsNullOrEmpty(targetDir))
                    {
                        RecordError(ref skippedErrors, errors, $"Invalid target directory: {targetPath}");
                        continue;
                    }

                    try
                    {
                        var attrs = File.GetAttributes(targetPath);
                        if ((attrs & FileAttributes.ReparsePoint) != 0)
                        {
                            RecordError(ref skippedErrors, errors, $"Skipped reparse point: {targetPath}");
                            continue;
                        }
                        if ((attrs & FileAttributes.ReadOnly) != 0)
                        {
                            RecordError(ref skippedErrors, errors, $"Skipped read-only file: {targetPath}");
                            continue;
                        }
                    }
                    catch (Exception ex)
                    {
                        RecordError(ref skippedErrors, errors, $"Cannot inspect {targetPath}: {ex.Message}");
                        continue;
                    }

                    if (!NativeMethods.TryGetFileInfo(targetPath, out var targetId, out var targetLinks, out var targetSize))
                    {
                        RecordError(ref skippedErrors, errors, $"Cannot query file info: {targetPath}");
                        continue;
                    }
                    if (targetId == canonicalId)
                        continue;
                    if (targetSize != canonicalSize)
                    {
                        RecordError(ref skippedErrors, errors, $"Target size changed before repair: {targetPath}");
                        continue;
                    }

                    byte[] targetHash;
                    try
                    {
                        targetHash = await ComputeSha256Async(targetPath, ct).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                    catch (Exception ex)
                    {
                        RecordError(ref skippedErrors, errors, $"Could not verify {targetPath}: {ex.Message}");
                        continue;
                    }

                    if (!CryptographicOperations.FixedTimeEquals(targetHash, canonicalHash))
                    {
                        RecordError(ref skippedErrors, errors, $"Target content changed before repair: {targetPath}");
                        continue;
                    }

                    var tmpPath = Path.Combine(targetDir, $".clipsharp_hl_{Guid.NewGuid():N}.tmp");
                    try
                    {
                        NativeMethods.CreateHardLinkOrThrow(tmpPath, canonicalPath);
                        File.Move(tmpPath, targetPath, overwrite: true);
                        repairedFiles++;
                        groupRepairedAny = true;
                        if (targetLinks <= 1)
                            reclaimedBytes += canonicalSize;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or Win32Exception)
                    {
                        RecordError(ref skippedErrors, errors, $"Could not hardlink {targetPath}: {ex.Message}");
                    }
                    finally
                    {
                        if (File.Exists(tmpPath))
                        {
                            try { NativeMethods.DeleteFilePreservingSharedReadOnly(tmpPath); }
                            catch { }
                        }
                    }
                }
            }

            if (groupRepairedAny)
                duplicateGroupsRepaired++;
        }

        progress?.Report(new ArchiveHealthProgress(
            "done",
            totalGroups,
            totalGroups,
            $"Repaired {repairedFiles} file(s)."));

        return new ArchiveRepairResult(
            ArchiveRoot: fullRoot,
            RepairedFiles: repairedFiles,
            ReclaimedBytes: reclaimedBytes,
            DuplicateGroupsRepaired: duplicateGroupsRepaired,
            MutableSkippedFiles: scan.Report.MutableSkippedFiles,
            SkippedErrors: skippedErrors,
            Errors: errors);
    }

    public static ArchiveMoveResult MoveArchiveSameVolume(
        string src,
        string dst,
        Func<bool>? isCs2Running = null,
        bool hasActiveJobs = false,
        string? liveCsgoDir = null)
    {
        if (string.IsNullOrWhiteSpace(src) || string.IsNullOrWhiteSpace(dst))
            return new ArchiveMoveResult(false, src ?? "", dst ?? "", false, "Source and destination paths are required.", null);

        if (hasActiveJobs)
            return new ArchiveMoveResult(false, src, dst, false, "Wait for active scans, renders, sync, or vault jobs to finish before moving the archive.", null);

        var checkCs2 = isCs2Running ?? SteamEnvironment.IsCs2Running;
        if (checkCs2())
            return new ArchiveMoveResult(false, src, dst, false, "Close CS2 before moving the archive folder.", null);

        string fullSrc;
        string fullDst;
        try
        {
            fullSrc = PathSafety.FullPath(src.Trim().Trim('"'));
            fullDst = PathSafety.FullPath(dst.Trim().Trim('"'));
        }
        catch (Exception ex)
        {
            return new ArchiveMoveResult(false, src, dst, false, $"Invalid path: {ex.Message}", null);
        }

        if (string.Equals(fullSrc, fullDst, StringComparison.OrdinalIgnoreCase))
            return new ArchiveMoveResult(false, fullSrc, fullDst, false, "Destination matches the current archive folder.", null);

        if (!Directory.Exists(fullSrc))
            return new ArchiveMoveResult(false, fullSrc, fullDst, false, $"Archive folder not found: '{fullSrc}'.", null);

        try
        {
            if ((File.GetAttributes(fullSrc) & FileAttributes.ReparsePoint) != 0)
                return new ArchiveMoveResult(false, fullSrc, fullDst, false, "Refusing to move a reparse-point archive folder.", null);
        }
        catch (Exception ex)
        {
            return new ArchiveMoveResult(false, fullSrc, fullDst, false, $"Cannot inspect archive folder: {ex.Message}", null);
        }

        if (OverlapsLiveSteam(fullSrc, liveCsgoDir))
            return new ArchiveMoveResult(false, fullSrc, fullDst, false, "Refusing to move a live Steam CS2 folder.", null);

        if (OverlapsLiveSteam(fullDst, liveCsgoDir))
            return new ArchiveMoveResult(false, fullSrc, fullDst, false, "Refusing to move the archive into a live Steam CS2 folder.", null);

        var srcRoot = Path.GetPathRoot(fullSrc);
        var dstRoot = Path.GetPathRoot(fullDst);
        if (string.IsNullOrEmpty(srcRoot) || string.IsNullOrEmpty(dstRoot))
            return new ArchiveMoveResult(false, fullSrc, fullDst, false, "Both paths must include a valid drive root.", null);

        if (!string.Equals(srcRoot, dstRoot, StringComparison.OrdinalIgnoreCase))
        {
            var hint = BuildCrossVolumeCommandHint(fullSrc, fullDst);
            return new ArchiveMoveResult(
                Ok: false,
                Source: fullSrc,
                Destination: fullDst,
                CrossVolume: true,
                Message: $"Cross-volume move refused ({srcRoot} to {dstRoot}). Copy on the target drive instead, verify files, then update Archive folder in Settings.",
                CommandHint: hint);
        }

        var dstParent = Path.GetDirectoryName(fullDst);
        if (string.IsNullOrEmpty(dstParent) || !Directory.Exists(dstParent))
            return new ArchiveMoveResult(false, fullSrc, fullDst, false, $"Destination parent folder does not exist: '{dstParent ?? fullDst}'.", null);

        if (PathSafety.IsWithin(fullSrc, fullDst))
            return new ArchiveMoveResult(false, fullSrc, fullDst, false, "Destination cannot be inside the current archive folder.", null);

        if (Directory.Exists(fullDst) || File.Exists(fullDst))
            return new ArchiveMoveResult(false, fullSrc, fullDst, false, $"Destination already exists: '{fullDst}'.", null);

        try
        {
            Directory.Move(fullSrc, fullDst);
            return new ArchiveMoveResult(true, fullSrc, fullDst, false, "Archive folder moved.", null);
        }
        catch (Exception ex)
        {
            return new ArchiveMoveResult(false, fullSrc, fullDst, false, $"Move failed: {ex.Message}", null);
        }
    }

    private static string BuildCrossVolumeCommandHint(string src, string dst) =>
        $"robocopy \"{src}\" \"{dst}\" /E /COPY:DAT /DCOPY:DAT /R:2 /W:2";

    private static async Task<ScanInternalResult> ScanInternalAsync(
        string archiveRoot,
        CancellationToken ct,
        IProgress<ArchiveHealthProgress>? progress)
    {
        if (string.IsNullOrWhiteSpace(archiveRoot))
            return new ScanInternalResult(EmptyReport(""), []);

        var fullRoot = PathSafety.FullPath(archiveRoot);
        if (!Directory.Exists(fullRoot))
            return new ScanInternalResult(EmptyReport(fullRoot), []);

        var anchorsDir = Path.Combine(fullRoot, "anchors");
        var poolDir = Path.Combine(fullRoot, "pool");
        var overlaysDir = Path.Combine(fullRoot, "overlays");

        long logicalBytes = 0;
        long uniqueBytes = 0;
        long overlayLogicalBytes = 0;
        long overlayUniqueBytes = 0;
        int scannedFiles = 0;
        int mutableSkippedFiles = 0;
        int skippedErrors = 0;

        var seenFileIds = new HashSet<(uint Volume, uint IdHigh, uint IdLow)>();
        var overlaySeenFileIds = new HashSet<(uint Volume, uint IdHigh, uint IdLow)>();
        var bySize = new Dictionary<long, List<CandidateFile>>();

        progress?.Report(new ArchiveHealthProgress("enumerate", 0, 0, "Scanning archive folders..."));

        if (Directory.Exists(anchorsDir) && !IsReparsePoint(anchorsDir))
        {
            var anchorFiles = EnumerateFilesNoReparse(anchorsDir, ct, out var enumErrors);
            skippedErrors += enumErrors;
            foreach (var fp in anchorFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (!NativeMethods.TryGetFileInfo(fp, out var fileId, out _, out var size))
                {
                    skippedErrors++;
                    continue;
                }

                scannedFiles++;
                logicalBytes += size;
                if (seenFileIds.Add(fileId))
                    uniqueBytes += size;

                var rel = GetRelativeToAnchorBuild(anchorsDir, fp);
                if (CasPoolManager.IsMutableRuntimePath(rel))
                {
                    mutableSkippedFiles++;
                    continue;
                }
                if (IsExcludedFromDedup(rel))
                    continue;
                if (size > 0)
                    AddCandidate(bySize, new CandidateFile(fp, fileId, size));
            }
        }

        if (Directory.Exists(poolDir) && !IsReparsePoint(poolDir))
        {
            var poolFiles = EnumerateFilesNoReparse(poolDir, ct, out var enumErrors);
            skippedErrors += enumErrors;
            foreach (var fp in poolFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (!NativeMethods.TryGetFileInfo(fp, out var fileId, out _, out var size))
                {
                    skippedErrors++;
                    continue;
                }

                scannedFiles++;
                logicalBytes += size;
                if (seenFileIds.Add(fileId))
                    uniqueBytes += size;

                var rel = Path.GetRelativePath(poolDir, fp).Replace('\\', '/');
                if (CasPoolManager.IsMutableRuntimePath(rel))
                {
                    mutableSkippedFiles++;
                    continue;
                }
                if (IsExcludedFromDedup(rel))
                    continue;
                if (size > 0)
                    AddCandidate(bySize, new CandidateFile(fp, fileId, size));
            }
        }

        if (Directory.Exists(overlaysDir) && !IsReparsePoint(overlaysDir))
        {
            var overlayFiles = EnumerateFilesNoReparse(overlaysDir, ct, out var enumErrors);
            skippedErrors += enumErrors;
            foreach (var fp in overlayFiles)
            {
                ct.ThrowIfCancellationRequested();
                if (!NativeMethods.TryGetFileInfo(fp, out var fileId, out _, out var size))
                {
                    skippedErrors++;
                    continue;
                }

                overlayLogicalBytes += size;
                logicalBytes += size;
                if (overlaySeenFileIds.Add(fileId))
                    overlayUniqueBytes += size;
                if (seenFileIds.Add(fileId))
                    uniqueBytes += size;
            }
        }

        var candidateGroups = new List<(long Size, List<IGrouping<(uint Volume, uint IdHigh, uint IdLow), CandidateFile>> Inodes)>();
        int totalToHash = 0;
        foreach (var kv in bySize)
        {
            var inodes = kv.Value.GroupBy(c => c.FileId).ToList();
            if (inodes.Count >= 2)
            {
                candidateGroups.Add((kv.Key, inodes));
                totalToHash += inodes.Count;
            }
        }

        var duplicateGroups = new List<DuplicateGroup>();
        long reclaimableBytes = 0;
        int duplicateFileCount = 0;
        int hashed = 0;

        foreach (var (size, inodes) in candidateGroups)
        {
            var byHash = new Dictionary<string, (byte[] Hash, List<((uint Volume, uint IdHigh, uint IdLow) FileId, List<string> Paths)> Inodes)>(StringComparer.Ordinal);
            foreach (var inode in inodes)
            {
                ct.ThrowIfCancellationRequested();
                hashed++;
                var repPath = inode.OrderBy(c => c.Path, StringComparer.OrdinalIgnoreCase).First().Path;
                progress?.Report(new ArchiveHealthProgress(
                    "hash",
                    hashed,
                    totalToHash,
                    $"Hashing candidate {hashed}/{totalToHash}..."));

                byte[] hash;
                try
                {
                    hash = await ComputeSha256Async(repPath, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
                catch
                {
                    skippedErrors++;
                    continue;
                }

                var key = Convert.ToHexString(hash);
                if (!byHash.TryGetValue(key, out var bucket))
                {
                    bucket = (hash, []);
                    byHash[key] = bucket;
                }
                bucket.Inodes.Add((inode.Key, inode.Select(c => c.Path).ToList()));
            }

            foreach (var bucket in byHash.Values)
            {
                if (bucket.Inodes.Count < 2) continue;
                duplicateGroups.Add(new DuplicateGroup(size, bucket.Hash, bucket.Inodes));
                reclaimableBytes += (long)(bucket.Inodes.Count - 1) * size;

                var canonicalInode = bucket.Inodes
                    .OrderBy(i => i.Paths.Any(p => PathSafety.IsWithin(poolDir, p)) ? 0 : 1)
                    .ThenBy(i => i.Paths.Min(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase)
                    .First();
                duplicateFileCount += bucket.Inodes.Sum(i => i.Paths.Count) - canonicalInode.Paths.Count;
            }
        }

        progress?.Report(new ArchiveHealthProgress("done", totalToHash, totalToHash, "Scan complete."));

        var report = new ArchiveHealthReport(
            ArchiveRoot: fullRoot,
            LogicalBytes: logicalBytes,
            UniqueBytes: uniqueBytes,
            HardlinkSavingsBytes: Math.Max(0, logicalBytes - uniqueBytes),
            ReclaimableDuplicateBytes: reclaimableBytes,
            OverlayLogicalBytes: overlayLogicalBytes,
            OverlayUniqueBytes: overlayUniqueBytes,
            ScannedFiles: scannedFiles,
            MutableSkippedFiles: mutableSkippedFiles,
            DuplicateGroupCount: duplicateGroups.Count,
            DuplicateFileCount: duplicateFileCount,
            SkippedErrors: skippedErrors);

        return new ScanInternalResult(report, duplicateGroups);
    }

    private static void AddCandidate(Dictionary<long, List<CandidateFile>> bySize, CandidateFile candidate)
    {
        if (!bySize.TryGetValue(candidate.Size, out var list))
        {
            list = [];
            bySize[candidate.Size] = list;
        }
        list.Add(candidate);
    }

    private static string GetRelativeToAnchorBuild(string anchorsDir, string filePath)
    {
        var relToAnchors = Path.GetRelativePath(anchorsDir, filePath).Replace('\\', '/');
        var slash = relToAnchors.IndexOf('/');
        return slash >= 0 ? relToAnchors[(slash + 1)..] : relToAnchors;
    }

    private static bool IsExcludedFromDedup(string relativePath)
    {
        if (CasPoolManager.IsSteamInfPath(relativePath))
            return true;
        var name = Path.GetFileName(relativePath);
        return string.Equals(name, "snapshot.complete", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, ".snapshot.inprogress", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRepairablePath(string path, string anchorsDir, string poolDir, string overlaysDir)
    {
        string full;
        try { full = PathSafety.FullPath(path); }
        catch { return false; }

        if (PathSafety.IsWithin(overlaysDir, full, includeRoot: true))
            return false;

        if (PathSafety.IsWithin(anchorsDir, full))
        {
            var rel = GetRelativeToAnchorBuild(anchorsDir, full);
            return !CasPoolManager.IsMutableRuntimePath(rel) && !IsExcludedFromDedup(rel);
        }

        if (PathSafety.IsWithin(poolDir, full))
        {
            var rel = Path.GetRelativePath(poolDir, full).Replace('\\', '/');
            return !CasPoolManager.IsMutableRuntimePath(rel) && !IsExcludedFromDedup(rel);
        }

        return false;
    }

    private static void ValidateSafeArchiveRoot(string fullRoot, string? liveCsgoDir)
    {
        if (OverlapsLiveSteam(fullRoot, liveCsgoDir))
            throw new InvalidOperationException("Refusing to repair hardlinks inside a live Steam CS2 installation.");
    }

    private static bool OverlapsLiveSteam(string fullPath, string? liveCsgoDir)
    {
        if (fullPath.Contains(SteamCs2FragmentWin, StringComparison.OrdinalIgnoreCase) ||
            fullPath.Contains(SteamCs2FragmentUnix, StringComparison.OrdinalIgnoreCase))
            return true;

        string? resolvedLive = liveCsgoDir;
        if (string.IsNullOrWhiteSpace(resolvedLive))
        {
            try { resolvedLive = SteamEnvironment.FindCsgoDir(SteamEnvironment.FindSteamPath()); }
            catch { resolvedLive = null; }
        }

        if (!string.IsNullOrWhiteSpace(resolvedLive))
        {
            try
            {
                var liveRoot = PathSafety.FullPath(Path.Combine(PathSafety.FullPath(resolvedLive), "..", ".."));
                if (string.Equals(fullPath, liveRoot, StringComparison.OrdinalIgnoreCase) ||
                    PathSafety.IsWithin(liveRoot, fullPath) ||
                    PathSafety.IsWithin(fullPath, liveRoot))
                    return true;
            }
            catch { }
        }

        return false;
    }

    private static void EnsureNotReparseIfExists(string path)
    {
        if (Directory.Exists(path) && IsReparsePoint(path))
            throw new InvalidOperationException($"Refusing to operate on reparse-point folder: '{path}'.");
    }

    private static bool IsReparsePoint(string path)
    {
        try { return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0; }
        catch { return true; }
    }

    private static IEnumerable<string> EnumerateFilesNoReparse(string root, CancellationToken ct, out int directoryErrors)
    {
        directoryErrors = 0;
        var results = new List<string>();
        var pending = new Stack<string>();
        pending.Push(PathSafety.FullPath(root));
        while (pending.Count > 0)
        {
            ct.ThrowIfCancellationRequested();
            var current = pending.Pop();
            if (IsReparsePoint(current))
                continue;

            List<string> files;
            try { files = Directory.EnumerateFiles(current, "*", SearchOption.TopDirectoryOnly).ToList(); }
            catch { directoryErrors++; continue; }

            foreach (var fp in files)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if ((File.GetAttributes(fp) & FileAttributes.ReparsePoint) != 0)
                        continue;
                }
                catch
                {
                    directoryErrors++;
                    continue;
                }
                results.Add(fp);
            }

            List<string> dirs;
            try { dirs = Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly).ToList(); }
            catch { directoryErrors++; continue; }

            foreach (var sub in dirs)
                pending.Push(sub);
        }
        return results;
    }

    private static async Task<byte[]> ComputeSha256Async(string filePath, CancellationToken ct)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, HashBufferBytes, useAsync: true);
        var buf = new byte[HashBufferBytes];
        int read;
        while ((read = await fs.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false)) > 0)
            hash.AppendData(buf, 0, read);
        return hash.GetHashAndReset();
    }

    private static void RecordError(ref int skippedErrors, List<string> errors, string message)
    {
        skippedErrors++;
        if (errors.Count < MaxRecordedErrors)
            errors.Add(message);
    }

    private static ArchiveHealthReport EmptyReport(string root) =>
        new(root, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0);

    private static ArchiveRepairResult EmptyRepairResult(string root) =>
        new(root, 0, 0, 0, 0, 0, []);
}
