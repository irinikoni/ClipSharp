using System.Globalization;
using ClipSharp.Core.Data;
using ClipSharp.Core.Win32;

namespace ClipSharp.Core.Archive;

/// <summary>
/// Content-addressed immutable file pool on the same NTFS volume as live CS2.
/// All Anchor Packs and Thin Overlays hardlink into pool\ or live CS2 (0 extra bytes).
/// Removing a pack deletes its hardlink tree and sweeps pool\ entries with nNumberOfLinks == 1.
/// </summary>
public sealed class CasPoolManager
{
    private readonly MatchLedgerStore _ledger;

    public string ArchiveRoot { get; }
    public string PoolDir => Path.Combine(ArchiveRoot, "pool");
    public string AnchorsDir => Path.Combine(ArchiveRoot, "anchors");
    public string OverlaysDir => Path.Combine(ArchiveRoot, "overlays");
    public string StagingDir => Path.Combine(ArchiveRoot, "staging");
    public string DemosDir => Path.Combine(ArchiveRoot, "demos");

    public CasPoolManager(string archiveRoot, MatchLedgerStore ledger)
    {
        ArchiveRoot = Path.GetFullPath(archiveRoot);
        _ledger = ledger;
    }

    public static string DefaultArchiveRoot(string? csgoDir)
    {
        var root = !string.IsNullOrEmpty(csgoDir) ? Path.GetPathRoot(Path.GetFullPath(csgoDir)) : null;
        if (string.IsNullOrEmpty(root))
            root = Path.GetPathRoot(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData)) ?? @"C:\";
        return Path.Combine(root, "ClipSharp_Archive");
    }

    public void EnsureDirectories()
    {
        Directory.CreateDirectory(PoolDir);
        Directory.CreateDirectory(AnchorsDir);
        Directory.CreateDirectory(OverlaysDir);
        Directory.CreateDirectory(StagingDir);
        Directory.CreateDirectory(DemosDir);
    }

    public void ValidateSameNtfsVolume(string csgoDir)
    {
        var archRootVol = Path.GetPathRoot(Path.GetFullPath(ArchiveRoot));
        var cs2RootVol = Path.GetPathRoot(Path.GetFullPath(csgoDir));

        if (!string.Equals(archRootVol, cs2RootVol, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException(
                $"Archive root '{ArchiveRoot}' must be on the same NTFS drive as CS2 ('{cs2RootVol}') for 0-byte hardlinks.");

        if (!NativeMethods.IsNtfsVolume(ArchiveRoot))
            throw new InvalidOperationException($"Archive volume '{archRootVol}' must be formatted as NTFS.");
    }

    public void LinkIntoTree(string treeRoot, string relativePath, string targetFilePath)
    {
        PathSafety.EnsureSafeRelativePath(relativePath);
        var root = PathSafety.FullPath(treeRoot);
        var dest = PathSafety.FullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        PathSafety.EnsureWithin(root, dest, "a hardlink destination");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (File.Exists(dest))
        {
            NativeMethods.DeleteFilePreservingSharedReadOnly(dest);
        }
        NativeMethods.CreateHardLinkOrThrow(dest, targetFilePath);
    }

    private static void CopyIntoTree(string treeRoot, string relativePath, string sourceFilePath)
    {
        PathSafety.EnsureSafeRelativePath(relativePath);
        var root = PathSafety.FullPath(treeRoot);
        var dest = PathSafety.FullPath(Path.Combine(root, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        PathSafety.EnsureWithin(root, dest, "an independent snapshot copy");
        Directory.CreateDirectory(Path.GetDirectoryName(dest)!);
        if (File.Exists(dest))
        {
            NativeMethods.DeleteFilePreservingSharedReadOnly(dest);
        }
        File.Copy(sourceFilePath, dest, overwrite: false);
        SafeConfigGuard.ClearReadOnly(dest);
    }

    public void EnsureMutableRuntimeDirs(string treeRoot)
    {
        // Keep cfg/, replays/, and movie_ace_tmp/ real & writable inside each anchor/overlay.
        Directory.CreateDirectory(Path.Combine(treeRoot, "game", "csgo", "cfg"));
        Directory.CreateDirectory(Path.Combine(treeRoot, "game", "csgo", "replays"));
        Directory.CreateDirectory(Path.Combine(treeRoot, "game", "csgo", "movie_ace_tmp"));
    }

    public static bool IsCsgoConfigPath(string relativePath)
    {
        var rel = relativePath.Replace('\\', '/').TrimStart('/');
        return rel.StartsWith("game/csgo/cfg/", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsRequiredLaunchConfigPath(string relativePath)
    {
        var rel = relativePath.Replace('\\', '/').TrimStart('/');
        return rel.Equals("game/csgo/cfg/user_keys_default.vcfg", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsRuntimeSignaturePath(string relativePath)
    {
        var rel = relativePath.Replace('\\', '/').TrimStart('/');
        return rel.StartsWith("game/bin/win64/", StringComparison.OrdinalIgnoreCase) &&
               rel.EndsWith(".signatures", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsGameInfoPath(string relativePath)
    {
        var rel = relativePath.Replace('\\', '/').TrimStart('/');
        return rel.Equals("game/csgo/gameinfo.gi", StringComparison.OrdinalIgnoreCase);
    }

    public static bool IsSteamInfPath(string relativePath)
    {
        var rel = relativePath.Replace('\\', '/').TrimStart('/');
        return rel.Equals("game/csgo/steam.inf", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>Runtime-written paths must never be shared through reusable hardlinks.</summary>
    public static bool IsMutableRuntimePath(string relativePath)
    {
        var rel = relativePath.Replace('\\', '/').TrimStart('/');
        return rel.StartsWith("game/csgo/replays/", StringComparison.OrdinalIgnoreCase) ||
               rel.StartsWith("game/csgo/movie_ace_tmp/", StringComparison.OrdinalIgnoreCase) ||
               IsCsgoConfigPath(rel) ||
               IsRuntimeSignaturePath(rel) ||
               IsGameInfoPath(rel) ||
               rel.EndsWith(".mdmp", StringComparison.OrdinalIgnoreCase) ||
               rel.Equals("game/csgo/console.log", StringComparison.OrdinalIgnoreCase);
    }

    private static bool HasRequiredLaunchConfig(string csgoDir)
    {
        var path = Path.Combine(csgoDir, "cfg", "user_keys_default.vcfg");
        return File.Exists(path) && new FileInfo(path).Length > 0;
    }

    public sealed record ArchivedBuildInfo(
        string Id,
        string CsgoDir,
        string? PatchVersion,
        int? Protocol,
        string? VersionDate,
        bool CanDelete,
        string Source,
        bool IsComplete = true);

    public static string? ResolveCs2CsgoDir(string rawPath) => PathSafety.ResolveCs2CsgoDir(rawPath);

    private bool IsStrictlyInsideArchiveRoot(string targetPath) =>
        PathSafety.IsWithin(ArchiveRoot, targetPath);

    public List<ArchivedBuildInfo> DiscoverArchivedBuilds(
        IEnumerable<string>? extraDirs = null,
        bool includeIncompleteSnapshots = false)
    {
        var list = new List<ArchivedBuildInfo>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void TryAdd(string dir, string id, string source, bool isComplete = true)
        {
            var csgo = ResolveCs2CsgoDir(dir);
            if (csgo == null || !seen.Add(csgo)) return;
            var patch = SteamEnvironment.ReadPatchVersion(csgo);
            var proto = SteamEnvironment.PatchVersionToProtocol(patch);
            var vdate = SteamEnvironment.ReadVersionDate(csgo);
            var buildRoot = Path.GetFullPath(Path.Combine(csgo, "..", ".."));
            list.Add(new ArchivedBuildInfo(id, csgo, patch, proto, vdate,
                IsStrictlyInsideArchiveRoot(buildRoot), source, isComplete));
        }

        if (Directory.Exists(AnchorsDir))
        {
            foreach (var sub in Directory.EnumerateDirectories(AnchorsDir))
            {
                var name = Path.GetFileName(sub);
                var isLiveSnapshot = name.StartsWith("live_", StringComparison.OrdinalIgnoreCase);
                var isGuidedSnapshot = name.StartsWith("branch_", StringComparison.OrdinalIgnoreCase);
                // Legacy numeric pack anchors predate completion markers and remain supported.
                // Live/guided snapshots must prove that their link pass finished before routing to them.
                // Routing uses the default and never receives an incomplete tree. Acquisition opt-in
                // is read-only: incomplete trees are repair sources only and are never migrated here.
                var isComplete = true;
                if (isLiveSnapshot || isGuidedSnapshot)
                {
                    isComplete = IsCompleteSnapshot(sub);
                    if (!isComplete && !includeIncompleteSnapshots)
                        isComplete = TryMigrateLegacySnapshotIfIdle(sub);
                    if (!isComplete && !includeIncompleteSnapshots)
                        continue;
                }
                var src = isLiveSnapshot ? "snapshot" : isGuidedSnapshot ? "branch" : "pack";
                TryAdd(sub, name, src, isComplete);
            }
        }

        if (Directory.Exists(OverlaysDir))
        {
            foreach (var sub in Directory.EnumerateDirectories(OverlaysDir))
                TryAdd(sub, $"overlay_{Path.GetFileName(sub)}", "overlay");
        }

        if (extraDirs != null)
        {
            foreach (var extra in extraDirs)
            {
                if (string.IsNullOrWhiteSpace(extra)) continue;
                var name = Path.GetFileName(Path.TrimEndingDirectorySeparator(extra));
                TryAdd(extra, string.IsNullOrEmpty(name) ? extra : name, "extra");
            }
        }

        return list
            .OrderByDescending(b => b.Protocol ?? 0)
            .ThenBy(b => SourcePriority(b.Source))
            .ThenByDescending(b => b.CanDelete)
            .ThenBy(b => b.Id, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private static int SourcePriority(string source) => source switch
    {
        "branch" => 0,
        "snapshot" => 1,
        "pack" => 2,
        "overlay" => 3,
        "extra" => 4,
        _ => 5,
    };

    public (int DeletedFiles, long ReclaimedBytes) DeleteArchivedBuildSafe(string targetCsgoOrRootDir, string? liveCsgoDir)
    {
        if (string.IsNullOrWhiteSpace(targetCsgoOrRootDir))
            throw new ArgumentException("Build folder path is required.");

        var normInput = Path.TrimEndingDirectorySeparator(Path.GetFullPath(targetCsgoOrRootDir));
        var resolvedCsgo = ResolveCs2CsgoDir(normInput);
        string buildRoot;
        if (resolvedCsgo != null)
        {
            buildRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(resolvedCsgo, "..", "..")));
        }
        else if (Path.GetFileName(normInput).Equals("csgo", StringComparison.OrdinalIgnoreCase) &&
                 string.Equals(Path.GetFileName(Path.GetDirectoryName(normInput) ?? ""), "game", StringComparison.OrdinalIgnoreCase))
        {
            buildRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(normInput, "..", "..")));
        }
        else
        {
            buildRoot = normInput;
        }

        if (!Directory.Exists(buildRoot))
            throw new DirectoryNotFoundException($"Build folder not found: {buildRoot}");
        if ((File.GetAttributes(buildRoot) & FileAttributes.ReparsePoint) != 0)
            throw new InvalidOperationException("Refusing to delete a reparse-point build folder.");

        if (!string.IsNullOrEmpty(liveCsgoDir))
        {
            var liveRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.Combine(liveCsgoDir, "..", "..")));
            var livePrefix = liveRoot + Path.DirectorySeparatorChar;
            if (string.Equals(buildRoot, liveRoot, StringComparison.OrdinalIgnoreCase) ||
                buildRoot.StartsWith(livePrefix, StringComparison.OrdinalIgnoreCase) ||
                liveRoot.StartsWith(buildRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refusing to delete your main live Steam CS2 installation.");
        }

        if (buildRoot.Contains(@"steamapps\common\counter-strike global offensive", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to delete a Steam library Counter-Strike Global Offensive folder.");

        var archRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(ArchiveRoot));
        if (string.Equals(buildRoot, archRoot, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to delete the entire Archive Root folder.");

        if (!IsStrictlyInsideArchiveRoot(buildRoot))
            throw new InvalidOperationException("For safety, 'Delete Files' only deletes builds inside your configured Archive Root folder.");

        // Also block deleting the top-level anchors/overlays/pool/demos/vault/blueprints container directories themselves.
        var protectedDirs = new[] { PoolDir, AnchorsDir, OverlaysDir, StagingDir, DemosDir, Path.Combine(ArchiveRoot, "vault"), Path.Combine(ArchiveRoot, "blueprints") }
            .Select(p => Path.TrimEndingDirectorySeparator(Path.GetFullPath(p)));
        if (protectedDirs.Any(pd => string.Equals(buildRoot, pd, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException("Refusing to delete an archive container directory.");

        lock (SnapshotGate)
        {
            var packId = Path.GetFileName(buildRoot);
            var (delFiles, delBytes) = DeleteTreeSafe(buildRoot);
            _ledger.RemoveInstalledPack(packId);
            var (gcFiles, gcBytes) = GarbageCollectPool();
            return (delFiles + gcFiles, delBytes + gcBytes);
        }
    }

    /// <summary>
    /// Removes unused map .vpk files from an archived build's game\csgo\maps\ folder (never live CS2),
    /// keeping only maps matching neededMapNames (and *_vanity menu maps), then runs Pool GC.
    /// </summary>
    public (int DeletedMaps, long ReclaimedBytes) PruneUnusedMaps(
        string archivedCsgoDir,
        IReadOnlyCollection<string> neededMapNames,
        string? liveCsgoDir)
    {
        var normCsgo = Path.TrimEndingDirectorySeparator(PathSafety.FullPath(archivedCsgoDir));
        var buildRoot = Path.TrimEndingDirectorySeparator(PathSafety.FullPath(Path.Combine(normCsgo, "..", "..")));

        if (!string.IsNullOrEmpty(liveCsgoDir))
        {
            var liveRoot = Path.TrimEndingDirectorySeparator(PathSafety.FullPath(Path.Combine(PathSafety.FullPath(liveCsgoDir), "..", "..")));
            if (string.Equals(buildRoot, liveRoot, StringComparison.OrdinalIgnoreCase) ||
                buildRoot.StartsWith(liveRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
                liveRoot.StartsWith(buildRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Refusing to prune maps inside live Steam CS2 installation.");
        }
        if (normCsgo.Contains(@"steamapps\common\counter-strike global offensive", StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Refusing to prune maps inside a Steam library Counter-Strike Global Offensive folder.");
        if (!IsStrictlyInsideArchiveRoot(buildRoot))
            throw new InvalidOperationException("For safety, map pruning only runs inside your configured Archive Root folder.");

        var mapsDir = Path.Combine(normCsgo, "maps");
        if (!Directory.Exists(mapsDir)) return (0, 0);

        var keep = new HashSet<string>(
            neededMapNames.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim().ToLowerInvariant()),
            StringComparer.OrdinalIgnoreCase);

        int deleted = 0;
        long reclaimed = 0;
        foreach (var fp in Directory.EnumerateFiles(mapsDir, "*.vpk", SearchOption.TopDirectoryOnly))
        {
            var stem = Path.GetFileNameWithoutExtension(fp);
            if (stem.EndsWith("_vanity", StringComparison.OrdinalIgnoreCase)) continue;
            if (keep.Contains(stem)) continue;

            try
            {
                if (!NativeMethods.TryGetFileInfo(fp, out _, out var links, out var len))
                    continue;
                NativeMethods.DeleteFilePreservingSharedReadOnly(fp);
                deleted++;
                if (links <= 1) reclaimed += len;
            }
            catch { }
        }

        var (_, gcBytes) = GarbageCollectPool();
        return (deleted, reclaimed + gcBytes);
    }

    public static bool IsNonRuntimeBloatPath(string relativePath)
    {
        var rel = relativePath.Replace('\\', '/').TrimStart('/');
        // Keeps csgo_lv and import_scripts intact so Steam manifest completeness invariants remain satisfied.
        return rel.StartsWith("game/csgo_community_addons/", StringComparison.OrdinalIgnoreCase) ||
               rel.StartsWith("game/csgo_addons/", StringComparison.OrdinalIgnoreCase) ||
               rel.StartsWith("game/csgo/maps/prefabs/", StringComparison.OrdinalIgnoreCase) ||
               rel.StartsWith("game/csgo/maps/editor/", StringComparison.OrdinalIgnoreCase) ||
               rel.StartsWith("game/csgo/maps/templates/", StringComparison.OrdinalIgnoreCase) ||
               rel.StartsWith("game/csgo/panorama/videos/", StringComparison.OrdinalIgnoreCase) ||
               rel.StartsWith("game/csgo/_iconcache/", StringComparison.OrdinalIgnoreCase) ||
               rel.StartsWith("game/csgo/tools/", StringComparison.OrdinalIgnoreCase);
    }

    public (int DeletedFiles, long ReclaimedBytes) GarbageCollectPool()
    {
        if (!Directory.Exists(PoolDir)) return (0, 0);
        int deleted = 0;
        long reclaimed = 0;

        foreach (var fp in Directory.EnumerateFiles(PoolDir, "*", SearchOption.AllDirectories))
        {
            try
            {
                if (NativeMethods.GetHardLinkCount(fp) <= 1)
                {
                    var len = new FileInfo(fp).Length;
                    SafeConfigGuard.ClearReadOnly(fp);
                    File.Delete(fp);
                    deleted++;
                    reclaimed += len;
                }
            }
            catch { }
        }
        return (deleted, reclaimed);
    }

    public long EstimateExclusivePoolBytes()
    {
        var seen = new HashSet<(uint Volume, uint IdHigh, uint IdLow)>();
        long total = 0;
        foreach (var root in new[] { PoolDir, AnchorsDir })
        {
            if (!Directory.Exists(root)) continue;
            foreach (var fp in EnumerateFilesNoReparse(root))
            {
                if (NativeMethods.TryGetFileInfo(fp, out var fileId, out _, out var len) && seen.Add(fileId))
                    total += len;
            }
        }
        return total;
    }

    public (long PoolBytes, long DemosBytes, long FreeDriveBytes, long TotalDriveBytes) GetDiskUsageSummary()
    {
        long poolBytes = EstimateExclusivePoolBytes();
        long demosBytes = 0;
        if (Directory.Exists(DemosDir))
        {
            foreach (var fp in Directory.EnumerateFiles(DemosDir, "*.dem", SearchOption.AllDirectories))
            {
                try { demosBytes += new FileInfo(fp).Length; } catch { }
            }
        }
        long freeBytes = 0, totalBytes = 0;
        try
        {
            var root = Path.GetPathRoot(ArchiveRoot);
            if (!string.IsNullOrEmpty(root))
            {
                var di = new DriveInfo(root);
                freeBytes = di.AvailableFreeSpace;
                totalBytes = di.TotalSize;
            }
        }
        catch { }
        return (poolBytes, demosBytes, freeBytes, totalBytes);
    }

    private const string SnapshotMarkerFileName = "snapshot.complete";
    private const string SnapshotInProgressFileName = ".snapshot.inprogress";
    private const int SnapshotMarkerVersion = 2;
    private static readonly object SnapshotGate = new();

    /// <summary>
    /// Returns true only for a readable completion marker, an executable payload, and a
    /// readable steam.inf whose actual protocol matches the marker. Version-less markers from
    /// the previous fix pass remain readable; newly written markers carry a version, source
    /// patch, and completion timestamp.
    /// </summary>
    public static bool IsCompleteSnapshot(string snapshotDir, int? expectedProtocol = null)
    {
        try
        {
            var markerPath = Path.Combine(snapshotDir, SnapshotMarkerFileName);
            if (!File.Exists(markerPath) ||
                !File.Exists(Path.Combine(snapshotDir, "game", "bin", "win64", "cs2.exe")))
                return false;

            int? protocol = null;
            var markerVersion = 1;
            var complete = true;
            foreach (var line in File.ReadLines(markerPath))
            {
                if (line.StartsWith("protocol=", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(line["protocol=".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
                        protocol = parsed;
                }
                else if (line.StartsWith("complete=", StringComparison.OrdinalIgnoreCase))
                {
                    if (!bool.TryParse(line["complete=".Length..].Trim(), out complete)) return false;
                }
                else if (line.StartsWith("version=", StringComparison.OrdinalIgnoreCase))
                {
                    if (!int.TryParse(line["version=".Length..].Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) ||
                        version < 1 || version > SnapshotMarkerVersion)
                        return false;
                    markerVersion = version;
                }
            }

            if (!complete || protocol is not > 0 ||
                (expectedProtocol.HasValue && protocol.Value != expectedProtocol.Value))
                return false;

            // A marker alone is not routable: discovery derives the build protocol from
            // steam.inf, so prove that the payload is readable and agrees with the marker.
            var csgo = PathSafety.ResolveCs2CsgoDir(snapshotDir);
            if (csgo == null) return false;
            var actualProtocol = SteamEnvironment.PatchVersionToProtocol(SteamEnvironment.ReadPatchVersion(csgo));
            if (!actualProtocol.HasValue || actualProtocol.Value != protocol.Value) return false;
            // Version-less legacy markers remain compatible. Every newly guided/delta-published
            // marker must also prove that CS2's required default keybinding config is present.
            return markerVersion < 2 || HasRequiredLaunchConfig(csgo);
        }
        catch
        {
            return false;
        }
    }

    private static void WriteSnapshotMarker(
        string snapshotDir,
        int protocol,
        string? patchVersion,
        bool legacyValidated,
        IEnumerable<string>? additionalLines = null)
    {
        var markerPath = Path.Combine(snapshotDir, SnapshotMarkerFileName);
        var markerTmp = markerPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var lines = new List<string>
            {
                $"version={SnapshotMarkerVersion.ToString(CultureInfo.InvariantCulture)}",
                $"protocol={protocol.ToString(CultureInfo.InvariantCulture)}",
                $"patch_version={patchVersion ?? ""}",
                $"complete=true",
                $"legacy_validated={(legacyValidated ? "true" : "false")}",
                $"completed_utc={DateTime.UtcNow:O}",
            };
            if (additionalLines != null)
                lines.AddRange(additionalLines.Select(SanitizeMarkerLine));
            File.WriteAllLines(markerTmp, lines);
            // Never replace an existing marker: a concurrent/complete snapshot wins and the
            // caller can re-check it instead of overwriting its provenance.
            File.Move(markerTmp, markerPath, overwrite: false);
        }
        finally
        {
            try { if (File.Exists(markerTmp)) File.Delete(markerTmp); } catch { }
        }
    }

    private static string SanitizeMarkerLine(string line)
    {
        var sanitized = (line ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (sanitized.Length > 256) sanitized = sanitized[..256];
        foreach (var reserved in new[] { "version=", "protocol=", "patch_version=", "complete=", "legacy_validated=", "completed_utc=" })
            if (sanitized.StartsWith(reserved, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException($"Snapshot metadata cannot override reserved marker field '{reserved}'.");
        return sanitized;
    }

    /// <summary>
    /// Atomically publishes a fully verified automatic-delta staging tree. The completion
    /// marker is written before the rename, so discovery can never observe a partial target.
    /// Returns false when another complete snapshot won the race.
    /// </summary>
    public bool PublishDeltaSnapshot(
        string stagedDirectory,
        string customFolderName,
        int protocol,
        IEnumerable<string>? additionalMarkerLines = null)
    {
        lock (SnapshotGate)
        {
            var staged = PathSafety.FullPath(stagedDirectory);
            PathSafety.EnsureWithin(StagingDir, staged, "an automatic-delta staging directory");
            var csgo = PathSafety.ResolveCs2CsgoDir(staged)
                       ?? throw new InvalidDataException("The staged CS2 payload is not routable.");
            if (!PathSafety.IsWithin(staged, csgo))
                throw new InvalidDataException("The staged CS2 payload escapes its staging directory.");
            var patch = SteamEnvironment.ReadPatchVersion(csgo);
            var actualProtocol = SteamEnvironment.PatchVersionToProtocol(patch);
            if (actualProtocol != protocol)
                throw new InvalidDataException($"Staged CS2 protocol {actualProtocol?.ToString() ?? "unknown"} does not match target {protocol}.");

            EnsureMutableRuntimeDirs(staged);
            WriteSnapshotMarker(staged, protocol, patch, legacyValidated: false, additionalMarkerLines);
            if (!IsCompleteSnapshot(staged, protocol))
                throw new InvalidDataException("The staged CS2 snapshot failed completion validation.");

            var destination = ResolveSnapshotDir(protocol, customFolderName);
            if (IsCompleteSnapshot(destination, protocol)) return false;
            if (IsCompleteSnapshot(destination, expectedProtocol: null))
                throw new InvalidOperationException($"Target snapshot folder '{Path.GetFileName(destination)}' already holds a complete snapshot for a different protocol; refusing to quarantine it.");
            if (Directory.Exists(destination) && !TryCleanIncompleteSnapshot(destination, Path.GetFileName(destination)))
                throw new InvalidOperationException("The existing incomplete target snapshot could not be quarantined safely.");

            Directory.Move(staged, destination);
            if (!IsCompleteSnapshot(destination, protocol))
            {
                TryCleanIncompleteSnapshot(destination, Path.GetFileName(destination));
                throw new InvalidDataException("The published CS2 snapshot failed post-rename validation and was quarantined.");
            }

            Diagnostics.AppLog.Info($"Published automatic-delta CS2 snapshot protocol {protocol} at {destination}.");
            return true;
        }
    }

    /// <summary>
    /// Read-path migration used by discovery/status polls. If snapshot creation or another
    /// migration holds the process-wide gate, skip this candidate instead of blocking the UI;
    /// a later poll retries after the marker/link pass finishes. Monitor is re-entrant, so a
    /// caller that already owns SnapshotGate keeps the original behavior.
    /// </summary>
    private static bool TryMigrateLegacySnapshotIfIdle(string snapshotDir, int? expectedProtocol = null)
    {
        if (!Monitor.TryEnter(SnapshotGate)) return false;
        try { return TryMigrateLegacySnapshot(snapshotDir, expectedProtocol); }
        finally { Monitor.Exit(SnapshotGate); }
    }

    /// <summary>
    /// Validates and marks a pre-marker live/branch snapshot. This is deliberately separate
    /// from snapshot creation: an old directory is never considered complete merely because
    /// cs2.exe exists. Mutable runtime directories and a readable matching steam.inf are
    /// required, and any temporary/incomplete marker artifacts reject the migration.
    /// </summary>
    public static bool TryMigrateLegacySnapshot(string snapshotDir, int? expectedProtocol = null)
    {
        lock (SnapshotGate)
        {
            try
            {
                if (IsCompleteSnapshot(snapshotDir, expectedProtocol)) return true;
                var root = PathSafety.FullPath(snapshotDir);
                var markerPath = Path.Combine(root, SnapshotMarkerFileName);
                if (File.Exists(markerPath) ||
                    File.Exists(Path.Combine(root, SnapshotInProgressFileName)) ||
                    Directory.EnumerateFiles(root, SnapshotMarkerFileName + ".*.tmp", SearchOption.TopDirectoryOnly).Any())
                    return false;

                var csgo = PathSafety.ResolveCs2CsgoDir(root);
                if (csgo == null || !PathSafety.IsWithin(root, csgo)) return false;
                var patch = SteamEnvironment.ReadPatchVersion(csgo);
                var protocol = SteamEnvironment.PatchVersionToProtocol(patch);
                if (!protocol.HasValue || protocol.Value <= 0 ||
                    (expectedProtocol.HasValue && protocol.Value != expectedProtocol.Value))
                    return false;

                foreach (var relative in new[] { "cfg", "replays", "movie_ace_tmp" })
                    if (!Directory.Exists(Path.Combine(csgo, relative))) return false;
                if (!File.Exists(Path.Combine(root, "game", "bin", "win64", "cs2.exe")) ||
                    !HasRequiredLaunchConfig(csgo)) return false;

                WriteSnapshotMarker(root, protocol.Value, patch, legacyValidated: true);
                Diagnostics.AppLog.Info($"Validated and marked legacy CS2 snapshot at {root} (protocol {protocol.Value}).");
                return IsCompleteSnapshot(root, expectedProtocol);
            }
            catch (Exception ex)
            {
                Diagnostics.AppLog.Warn($"Legacy snapshot validation failed at {snapshotDir}: {ex.Message}");
                return false;
            }
        }
    }

    private string ResolveSnapshotDir(int liveProtocol, string? customFolderName)
    {
        var requestedFolder = string.IsNullOrWhiteSpace(customFolderName)
            ? string.Create(CultureInfo.InvariantCulture, $"live_{liveProtocol}")
            : customFolderName.Trim();
        var folder = PathSafety.SanitizeComponent(requestedFolder, "snapshot", maxLength: 96, disambiguate: !string.IsNullOrWhiteSpace(customFolderName));
        var snapDir = PathSafety.FullPath(Path.Combine(AnchorsDir, folder));
        PathSafety.EnsureWithin(AnchorsDir, snapDir, "a snapshot destination");
        if (string.Equals(snapDir, PathSafety.FullPath(AnchorsDir), StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("A snapshot must have its own folder inside the anchors directory.");
        return snapDir;
    }

    /// <summary>Checks the exact custom snapshot folder using the same sanitization as creation.</summary>
    public bool HasCompleteSnapshot(int protocol, string customFolderName)
    {
        if (string.IsNullOrWhiteSpace(customFolderName))
            throw new ArgumentException("A custom snapshot folder is required.", nameof(customFolderName));
        return IsCompleteSnapshot(ResolveSnapshotDir(protocol, customFolderName), protocol);
    }

    /// <summary>
    /// Creates a 0-byte NTFS hardlink snapshot of live CS2 into anchors\live_&lt;proto&gt;\
    /// so future breaking updates won't prevent rendering already-captured demos.
    /// A snapshot only counts as complete when its marker file exists; the marker is written
    /// exclusively after the whole link pass succeeded.
    /// </summary>
    public bool TrySnapshotLiveCs2(
        string liveCsgoDir,
        int liveProtocol,
        double minFreeFraction = 0.20,
        string? customFolderName = null,
        IReadOnlyCollection<string>? onlyMaps = null,
        CancellationToken ct = default)
    {
        // Snapshot creation and legacy migration share a process-wide gate. This prevents
        // concurrent markers/quarantine moves from invalidating one another's link pass.
        lock (SnapshotGate)
            return TrySnapshotLiveCs2Core(liveCsgoDir, liveProtocol, minFreeFraction, customFolderName, onlyMaps, ct);
    }

    private bool TrySnapshotLiveCs2Core(
        string liveCsgoDir,
        int liveProtocol,
        double minFreeFraction,
        string? customFolderName,
        IReadOnlyCollection<string>? onlyMaps = null,
        CancellationToken ct = default)
    {
        var liveRoot = Path.GetFullPath(Path.Combine(liveCsgoDir, "..", ".."));
        if (!Directory.Exists(liveRoot)) return false;

        ValidateSameNtfsVolume(liveCsgoDir);
        EnsureDirectories();

        var snapDir = ResolveSnapshotDir(liveProtocol, customFolderName);

        // A bare cs2.exe (or a stale/incomplete marker) proves nothing because it may have
        // been linked before an interrupted copy finished.
        if (IsCompleteSnapshot(snapDir, liveProtocol))
            return false;
        if (IsCompleteSnapshot(snapDir, expectedProtocol: null))
            throw new InvalidOperationException($"Target snapshot folder '{Path.GetFileName(snapDir)}' already holds a complete snapshot for a different protocol; refusing to quarantine it.");
        if (Directory.Exists(snapDir) && TryMigrateLegacySnapshot(snapDir, liveProtocol))
            return false;

        // Guard against snapshotting while Steam is mid-update. Only the state read is
        // best-effort; the deliberate rejection is outside that catch so it cannot be swallowed.
        var sourcePatch = SteamEnvironment.ReadPatchVersion(liveCsgoDir);
        var sourceProtocol = SteamEnvironment.PatchVersionToProtocol(sourcePatch);
        if (!sourceProtocol.HasValue)
            throw new InvalidOperationException("Could not verify the live CS2 patch version; refusing to mark a snapshot complete.");
        if (sourceProtocol.Value != liveProtocol)
            throw new InvalidOperationException($"Live CS2 protocol changed before snapshot linking ({sourceProtocol.Value} != {liveProtocol}).");
        ThrowIfSteamUpdateInProgress(liveCsgoDir, liveProtocol, "before");

        var (_, _, freeBytes, totalBytes) = GetDiskUsageSummary();
        if (totalBytes > 0 && ((double)freeBytes / totalBytes < minFreeFraction || freeBytes < 16L * 1024 * 1024))
        {
            Diagnostics.AppLog.Warn(string.Create(CultureInfo.InvariantCulture,
                $"Skipped live CS2 auto-snapshot: free space below {minFreeFraction:P0} or 16 MB."));
            return false;
        }

        // An existing directory without a marker is an incomplete (interrupted) snapshot:
        // clean or quarantine it before re-snapshotting.
        if (Directory.Exists(snapDir) && !TryCleanIncompleteSnapshot(snapDir, Path.GetFileName(snapDir)))
        {
            var message = $"Snapshot was not started because the incomplete tree at {snapDir} could not be cleaned safely.";
            Diagnostics.AppLog.Warn(message);
            throw new InvalidOperationException(message);
        }

        HashSet<string>? mapKeep = onlyMaps is { Count: > 0 }
            ? new HashSet<string>(onlyMaps.Where(m => !string.IsNullOrWhiteSpace(m)).Select(m => m.Trim()), StringComparer.OrdinalIgnoreCase)
            : null;

        var inProgressPath = Path.Combine(snapDir, SnapshotInProgressFileName);
        try
        {
            Directory.CreateDirectory(snapDir);
            File.WriteAllText(inProgressPath, DateTime.UtcNow.ToString("O", CultureInfo.InvariantCulture));

            // Manifest payload also lives outside game/ (content/, addon data, redist metadata).
            // Enumerate the whole dedicated CS2 root without following reparse points.
            foreach (var fp in EnumerateFilesNoReparse(liveRoot))
            {
                ct.ThrowIfCancellationRequested();
                var rel = Path.GetRelativePath(liveRoot, fp).Replace('\\', '/');
                if (IsNonRuntimeBloatPath(rel))
                    continue;
                if (mapKeep != null &&
                    rel.StartsWith("game/csgo/maps/", StringComparison.OrdinalIgnoreCase) &&
                    rel.EndsWith(".vpk", StringComparison.OrdinalIgnoreCase) &&
                    rel.LastIndexOf('/') == "game/csgo/maps".Length)
                {
                    var stem = Path.GetFileNameWithoutExtension(rel);
                    if (!stem.EndsWith("_vanity", StringComparison.OrdinalIgnoreCase) && !mapKeep.Contains(stem))
                        continue;
                }
                if (IsSteamInfPath(rel))
                {
                    CopyIntoTree(snapDir, rel, fp);
                    continue;
                }
                if (IsMutableRuntimePath(rel))
                {
                    // CS2 needs its game/default configs and gameinfo.gi at boot. Copy mutable
                    // runtime files instead of hardlinking so overlay/config edits stay isolated.
                    if (IsCsgoConfigPath(rel) || IsRuntimeSignaturePath(rel) || IsGameInfoPath(rel))
                        CopyIntoTree(snapDir, rel, fp);
                    continue;
                }

                LinkIntoTree(snapDir, rel, fp);
            }

            EnsureMutableRuntimeDirs(snapDir);

            // Steam may have started an update while the link pass was running. Re-read both
            // the app state and patch protocol before publishing the completion marker.
            ThrowIfSteamUpdateInProgress(liveCsgoDir, liveProtocol, "after");
            var currentPatch = SteamEnvironment.ReadPatchVersion(liveCsgoDir);
            if (!string.Equals(sourcePatch, currentPatch, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("Live CS2 patch version changed during snapshot linking; the partial snapshot was not marked complete.");
            if (!HasRequiredLaunchConfig(Path.Combine(snapDir, "game", "csgo")))
                throw new InvalidDataException("CS2 is missing required launch config 'game/csgo/cfg/user_keys_default.vcfg'; the snapshot was not marked complete.");

            // Completion marker: write atomically only after the full link pass and the second
            // update check succeeded. A crash leaves .snapshot.inprogress and no valid marker.
            WriteSnapshotMarker(snapDir, liveProtocol, currentPatch, legacyValidated: false);
            try { if (File.Exists(inProgressPath)) File.Delete(inProgressPath); } catch { }
            if (!IsCompleteSnapshot(snapDir, liveProtocol))
                throw new InvalidDataException("The guided CS2 snapshot failed completion validation.");
        }
        catch
        {
            // Leave no unmarked partial tree behind. If another process completed a valid
            // marker concurrently, preserve that complete snapshot rather than quarantining it.
            if (!IsCompleteSnapshot(snapDir, liveProtocol))
                TryCleanIncompleteSnapshot(snapDir, Path.GetFileName(snapDir));
            throw;
        }

        Diagnostics.AppLog.Info(string.Create(CultureInfo.InvariantCulture,
            $"Created 0-byte NTFS hardlink snapshot of live CS2 protocol {liveProtocol} at {snapDir}."));
        return true;
    }

    private static void ThrowIfSteamUpdateInProgress(string liveCsgoDir, int expectedProtocol, string phase)
    {
        SteamAppState appState;
        try
        {
            appState = SteamEnvironment.ReadSteamAppState(liveCsgoDir, SteamEnvironment.FindSteamPath());
        }
        catch (Exception ex)
        {
            var message = $"Skipped live CS2 snapshot {phase} linking: could not verify Steam update state ({ex.Message}).";
            Diagnostics.AppLog.Warn(message);
            throw new InvalidOperationException(message, ex);
        }

        if (!appState.IsKnown)
        {
            var message = string.Create(CultureInfo.InvariantCulture,
                $"Skipped live CS2 snapshot {phase} linking: Steam update state could not be verified from appmanifest_730.acf.");
            Diagnostics.AppLog.Warn(message);
            throw new InvalidOperationException(message);
        }

        if (appState.Updating)
        {
            var message = string.Create(CultureInfo.InvariantCulture,
                $"Skipped live CS2 snapshot {phase} linking: Steam is mid-update (state flags {appState.StateFlags}, {appState.ProgressPct:0.0}%).");
            Diagnostics.AppLog.Warn(message);
            throw new InvalidOperationException(message);
        }

        if (string.Equals(phase, "after", StringComparison.OrdinalIgnoreCase) &&
            appState.Protocol.HasValue && appState.Protocol.Value != expectedProtocol)
        {
            var message = $"Skipped live CS2 snapshot after linking: CS2 protocol changed from {expectedProtocol} to {appState.Protocol.Value}.";
            Diagnostics.AppLog.Warn(message);
            throw new InvalidOperationException(message);
        }
    }

    /// <summary>
    /// Quarantines an unmarked (incomplete) snapshot directory. An unmarked tree is not proven
    /// to be a disposable hardlink farm—even without cs2.exe it may contain unique/user files—so
    /// cleanup never recursively deletes it. Failures are returned to the caller, which aborts
    /// the snapshot rather than marking a partial tree complete.
    /// </summary>
    private bool TryCleanIncompleteSnapshot(string snapDir, string folder)
    {
        try
        {
            if (!Directory.Exists(snapDir)) return true;
            Diagnostics.AppLog.Warn($"Quarantining incomplete CS2 snapshot at {snapDir} (no valid completion marker).");

            var quarantine = Path.Combine(StagingDir,
                $"{folder}.incomplete-{DateTime.UtcNow.ToString("yyyyMMdd-HHmmss-fff", CultureInfo.InvariantCulture)}-{Guid.NewGuid():N}");
            Directory.Move(snapDir, quarantine);
            Diagnostics.AppLog.Warn($"Quarantined unmarked snapshot to {quarantine}.");
            return !Directory.Exists(snapDir);
        }
        catch (Exception ex)
        {
            Diagnostics.AppLog.Warn($"Could not quarantine incomplete snapshot at {snapDir}: {ex.Message}");
            return false;
        }
    }

    private static IEnumerable<string> EnumerateFilesNoReparse(string root)
    {
        var pending = new Stack<string>();
        pending.Push(Path.GetFullPath(root));
        while (pending.Count > 0)
        {
            var current = pending.Pop();
            try
            {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    continue;
            }
            catch { continue; }

            IEnumerable<string> files;
            try { files = Directory.EnumerateFiles(current, "*", SearchOption.TopDirectoryOnly).ToList(); }
            catch { continue; }
            foreach (var fp in files)
            {
                try
                {
                    if ((File.GetAttributes(fp) & FileAttributes.ReparsePoint) != 0)
                        continue;
                }
                catch { continue; }
                yield return fp;
            }

            IEnumerable<string> dirs;
            try { dirs = Directory.EnumerateDirectories(current, "*", SearchOption.TopDirectoryOnly).ToList(); }
            catch { continue; }
            foreach (var sub in dirs)
                pending.Push(sub);
        }
    }

    private static (int DeletedFiles, long ReclaimedBytes) DeleteTreeSafe(string dir)
    {
        if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(dir, recursive: false);
            return (0, 0);
        }

        int deletedFiles = 0;
        long reclaimedBytes = 0;

        foreach (var fp in Directory.EnumerateFiles(dir, "*", SearchOption.TopDirectoryOnly).ToList())
        {
            var attrs = File.GetAttributes(fp);
            bool isReparse = (attrs & FileAttributes.ReparsePoint) != 0;
            uint links = 2;
            long len = 0;
            if (!isReparse)
                NativeMethods.TryGetFileInfo(fp, out _, out links, out len);
            NativeMethods.DeleteFilePreservingSharedReadOnly(fp);
            deletedFiles++;
            if (!isReparse && links <= 1)
                reclaimedBytes += len;
        }

        foreach (var sub in Directory.EnumerateDirectories(dir, "*", SearchOption.TopDirectoryOnly).ToList())
        {
            var (cf, cb) = DeleteTreeSafe(sub);
            deletedFiles += cf;
            reclaimedBytes += cb;
        }

        Directory.Delete(dir, recursive: false);
        return (deletedFiles, reclaimedBytes);
    }
}
