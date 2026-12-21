using ClipSharp.Core.Archive;
using ClipSharp.Core.Data;
using ClipSharp.Core.Win32;
using Xunit;

namespace ClipSharp.Core.Tests;

public class ArchiveHealthTests
{
    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"clipsharp-health-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        if (!Directory.Exists(path)) return;
        foreach (var fp in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
        {
            try
            {
                var attrs = File.GetAttributes(fp);
                if ((attrs & FileAttributes.ReadOnly) != 0)
                    File.SetAttributes(fp, attrs & ~FileAttributes.ReadOnly);
            }
            catch { }
        }
        try { Directory.Delete(path, recursive: true); } catch { }
    }

    private static string WriteFile(string path, byte[] data)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, data);
        return path;
    }

    private static (uint Volume, uint IdHigh, uint IdLow) GetFileId(string path)
    {
        Assert.True(NativeMethods.TryGetFileInfo(path, out var id, out _, out _), $"TryGetFileInfo failed for {path}");
        return id;
    }

    [Fact]
    public async Task ScanAndRepair_IdenticalNonMutableFiles_CollapsesInodesAndReportsSavedBytes()
    {
        var root = NewTempDirectory();
        try
        {
            var payload = new byte[4096];
            Random.Shared.NextBytes(payload);
            var overlayOnly = new byte[1024];
            Random.Shared.NextBytes(overlayOnly);

            var anchorA = WriteFile(Path.Combine(root, "anchors", "build_a", "game", "csgo", "pak01.vpk"), payload);
            var anchorB = WriteFile(Path.Combine(root, "anchors", "build_b", "game", "csgo", "pak01.vpk"), payload);
            var poolFile = WriteFile(Path.Combine(root, "pool", "shared_pak01.bin"), payload);
            var overlayDup = WriteFile(Path.Combine(root, "overlays", "ov1", "game", "csgo", "pak01.vpk"), payload);
            WriteFile(Path.Combine(root, "overlays", "ov1", "game", "csgo", "overlay_only.bin"), overlayOnly);

            var before = await ArchiveHealthService.ScanAsync(root, CancellationToken.None);
            Assert.Equal(4L * payload.Length + overlayOnly.Length, before.LogicalBytes);
            Assert.Equal(4L * payload.Length + overlayOnly.Length, before.UniqueBytes);
            Assert.Equal(0L, before.HardlinkSavingsBytes);
            Assert.Equal(payload.Length + overlayOnly.Length, before.OverlayLogicalBytes);
            Assert.Equal(payload.Length + overlayOnly.Length, before.OverlayUniqueBytes);
            Assert.Equal(2L * payload.Length, before.ReclaimableDuplicateBytes);
            Assert.Equal(1, before.DuplicateGroupCount);
            Assert.Equal(2, before.DuplicateFileCount);
            Assert.Equal(0, before.SkippedErrors);

            var overlayIdBefore = GetFileId(overlayDup);
            var poolIdBefore = GetFileId(poolFile);

            var repair = await ArchiveHealthService.RepairAsync(root, CancellationToken.None);
            Assert.Equal(2, repair.RepairedFiles);
            Assert.Equal(2L * payload.Length, repair.ReclaimedBytes);
            Assert.Equal(1, repair.DuplicateGroupsRepaired);
            Assert.Equal(0, repair.SkippedErrors);
            Assert.Empty(repair.Errors);

            // Anchors and pool share the pool canonical inode.
            Assert.Equal(poolIdBefore, GetFileId(anchorA));
            Assert.Equal(poolIdBefore, GetFileId(anchorB));
            Assert.True(NativeMethods.GetHardLinkCount(poolFile) >= 3);
            // Overlays are read-only for totals and never re-hardlinked.
            Assert.Equal(overlayIdBefore, GetFileId(overlayDup));
            Assert.NotEqual(poolIdBefore, GetFileId(overlayDup));

            var after = await ArchiveHealthService.ScanAsync(root, CancellationToken.None);
            Assert.Equal(0L, after.ReclaimableDuplicateBytes);
            Assert.Equal(0, after.DuplicateGroupCount);
            Assert.Equal(0, after.DuplicateFileCount);
            Assert.Equal(2L * payload.Length, after.HardlinkSavingsBytes);
            Assert.Equal(after.LogicalBytes - after.UniqueBytes, after.HardlinkSavingsBytes);
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public async Task Repair_SameSizeDifferentSha256_LeavesFilesSeparate()
    {
        var root = NewTempDirectory();
        try
        {
            var dataA = new byte[4096];
            var dataB = new byte[4096];
            Random.Shared.NextBytes(dataA);
            Buffer.BlockCopy(dataA, 0, dataB, 0, dataA.Length);
            dataB[^1] ^= 0xFF;

            var fileA = WriteFile(Path.Combine(root, "anchors", "build_a", "game", "csgo", "pak01.vpk"), dataA);
            var fileB = WriteFile(Path.Combine(root, "anchors", "build_b", "game", "csgo", "pak01.vpk"), dataB);
            var idABefore = GetFileId(fileA);
            var idBBefore = GetFileId(fileB);

            var scan = await ArchiveHealthService.ScanAsync(root, CancellationToken.None);
            Assert.Equal(0L, scan.ReclaimableDuplicateBytes);
            Assert.Equal(0, scan.DuplicateGroupCount);

            var repair = await ArchiveHealthService.RepairAsync(root, CancellationToken.None);
            Assert.Equal(0, repair.RepairedFiles);
            Assert.Equal(0L, repair.ReclaimedBytes);
            Assert.Equal(0, repair.SkippedErrors);

            Assert.Equal(idABefore, GetFileId(fileA));
            Assert.Equal(idBBefore, GetFileId(fileB));
            Assert.NotEqual(idABefore, idBBefore);
            Assert.Equal(dataA, File.ReadAllBytes(fileA));
            Assert.Equal(dataB, File.ReadAllBytes(fileB));
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public async Task Repair_MutableRuntimeFile_IsSkipped()
    {
        var root = NewTempDirectory();
        try
        {
            var data = "same-runtime-payload-bytes-0123456789"u8.ToArray();
            string[] relPaths =
            [
                Path.Combine("game", "csgo", "cfg", "autoexec.cfg"),
                Path.Combine("game", "csgo", "replays", "match.dem"),
                Path.Combine("game", "csgo", "gameinfo.gi"),
                Path.Combine("game", "csgo", "console.log"),
                Path.Combine("game", "bin", "win64", "cs2.signatures"),
                "crash.mdmp",
            ];

            var pairs = relPaths.Select(rel => (
                A: WriteFile(Path.Combine(root, "anchors", "build_a", rel), data),
                B: WriteFile(Path.Combine(root, "anchors", "build_b", rel), data)
            )).ToList();

            var scan = await ArchiveHealthService.ScanAsync(root, CancellationToken.None);
            Assert.Equal(0L, scan.ReclaimableDuplicateBytes);
            Assert.Equal(0, scan.DuplicateGroupCount);
            Assert.Equal(relPaths.Length * 2, scan.MutableSkippedFiles);

            var repair = await ArchiveHealthService.RepairAsync(root, CancellationToken.None);
            Assert.Equal(0, repair.RepairedFiles);
            Assert.Equal(0L, repair.ReclaimedBytes);
            Assert.Equal(relPaths.Length * 2, repair.MutableSkippedFiles);

            foreach (var (a, b) in pairs)
                Assert.NotEqual(GetFileId(a), GetFileId(b));
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public void MoveSameVolume_RejectsCrossVolumeOrMissingParent()
    {
        var root = NewTempDirectory();
        try
        {
            var src = Path.Combine(root, "archive_src");
            Directory.CreateDirectory(src);
            var marker = WriteFile(Path.Combine(src, "pool", "item.bin"), [1, 2, 3, 4]);

            // Cross-volume destination must be refused with a command hint.
            var srcDrive = Path.GetPathRoot(src)!;
            var otherDrive = string.Equals(srcDrive, @"Z:\", StringComparison.OrdinalIgnoreCase) ? @"Y:\" : @"Z:\";
            var crossDst = Path.Combine(otherDrive, "ClipSharp_Archive_Moved");
            var cross = ArchiveHealthService.MoveArchiveSameVolume(src, crossDst, isCs2Running: () => false);
            Assert.False(cross.Ok);
            Assert.True(cross.CrossVolume);
            Assert.False(string.IsNullOrWhiteSpace(cross.CommandHint));
            Assert.Contains("robocopy", cross.CommandHint, StringComparison.OrdinalIgnoreCase);

            // Missing destination parent on the same volume.
            var missingParentDst = Path.Combine(root, "does_not_exist", "archive_dst");
            var missingParent = ArchiveHealthService.MoveArchiveSameVolume(src, missingParentDst, isCs2Running: () => false);
            Assert.False(missingParent.Ok);
            Assert.False(missingParent.CrossVolume);

            // Destination nested inside source.
            var nested = ArchiveHealthService.MoveArchiveSameVolume(src, Path.Combine(src, "child"), isCs2Running: () => false);
            Assert.False(nested.Ok);

            // Identical source and destination.
            var same = ArchiveHealthService.MoveArchiveSameVolume(src, src, isCs2Running: () => false);
            Assert.False(same.Ok);

            // Existing destination.
            var existingDst = Path.Combine(root, "already_exists");
            Directory.CreateDirectory(existingDst);
            var exists = ArchiveHealthService.MoveArchiveSameVolume(src, existingDst, isCs2Running: () => false);
            Assert.False(exists.Ok);

            // Refuses when CS2 or jobs are active.
            var validDst = Path.Combine(root, "archive_dst");
            Assert.False(ArchiveHealthService.MoveArchiveSameVolume(src, validDst, isCs2Running: () => true).Ok);
            Assert.False(ArchiveHealthService.MoveArchiveSameVolume(src, validDst, isCs2Running: () => false, hasActiveJobs: true).Ok);
            Assert.True(Directory.Exists(src));

            // Valid same-volume rename succeeds and preserves contents.
            var moved = ArchiveHealthService.MoveArchiveSameVolume(src, validDst, isCs2Running: () => false);
            Assert.True(moved.Ok);
            Assert.False(moved.CrossVolume);
            Assert.False(Directory.Exists(src));
            Assert.True(File.Exists(Path.Combine(validDst, "pool", "item.bin")));
            Assert.Equal(new byte[] { 1, 2, 3, 4 }, File.ReadAllBytes(Path.Combine(validDst, "pool", "item.bin")));
            _ = marker;
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public async Task ScanAndRepair_MissingRootOrSubfolders_ReturnsZerosWithoutThrowing()
    {
        var missing = Path.Combine(Path.GetTempPath(), $"clipsharp-missing-{Guid.NewGuid():N}");
        var scanMissing = await ArchiveHealthService.ScanAsync(missing, CancellationToken.None);
        Assert.Equal(0L, scanMissing.LogicalBytes);
        Assert.Equal(0L, scanMissing.UniqueBytes);
        Assert.Equal(0, scanMissing.ScannedFiles);

        var repairMissing = await ArchiveHealthService.RepairAsync(missing, CancellationToken.None);
        Assert.Equal(0, repairMissing.RepairedFiles);
        Assert.Equal(0, repairMissing.SkippedErrors);

        var emptyRoot = NewTempDirectory();
        try
        {
            var scanEmpty = await ArchiveHealthService.ScanAsync(emptyRoot, CancellationToken.None);
            Assert.Equal(0L, scanEmpty.LogicalBytes);
            Assert.Equal(0, scanEmpty.ScannedFiles);
        }
        finally { DeleteTempDirectory(emptyRoot); }
    }

    [Fact]
    public async Task Repair_ReadOnlyTargetFile_IsSkippedSafelyWithoutDataLoss()
    {
        var root = NewTempDirectory();
        try
        {
            var payload = new byte[2048];
            Random.Shared.NextBytes(payload);
            var fileA = WriteFile(Path.Combine(root, "anchors", "build_a", "game", "csgo", "ro.vpk"), payload);
            var fileB = WriteFile(Path.Combine(root, "anchors", "build_b", "game", "csgo", "ro.vpk"), payload);
            File.SetAttributes(fileB, File.GetAttributes(fileB) | FileAttributes.ReadOnly);

            var idA = GetFileId(fileA);
            var idB = GetFileId(fileB);

            var repair = await ArchiveHealthService.RepairAsync(root, CancellationToken.None);
            Assert.Equal(0, repair.RepairedFiles);
            Assert.Equal(1, repair.SkippedErrors);
            Assert.Equal(idA, GetFileId(fileA));
            Assert.Equal(idB, GetFileId(fileB));
            Assert.Equal(payload, File.ReadAllBytes(fileA));
            Assert.Equal(payload, File.ReadAllBytes(fileB));
            Assert.Empty(Directory.EnumerateFiles(root, ".clipsharp_hl_*.tmp", SearchOption.AllDirectories));
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public async Task Repair_LockedTargetFile_IsSkippedSafelyWithoutDataLoss()
    {
        var root = NewTempDirectory();
        try
        {
            var payload = new byte[2048];
            Random.Shared.NextBytes(payload);
            var fileA = WriteFile(Path.Combine(root, "anchors", "build_a", "game", "csgo", "locked.vpk"), payload);
            var fileB = WriteFile(Path.Combine(root, "anchors", "build_b", "game", "csgo", "locked.vpk"), payload);
            var idA = GetFileId(fileA);
            var idB = GetFileId(fileB);

            using (var lockStream = new FileStream(fileB, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                var repair = await ArchiveHealthService.RepairAsync(root, CancellationToken.None);
                Assert.Equal(0, repair.RepairedFiles);
                Assert.Equal(1, repair.SkippedErrors);
                _ = lockStream.Length;
            }

            Assert.Equal(idA, GetFileId(fileA));
            Assert.Equal(idB, GetFileId(fileB));
            Assert.Equal(payload, File.ReadAllBytes(fileA));
            Assert.Equal(payload, File.ReadAllBytes(fileB));
            Assert.Empty(Directory.EnumerateFiles(root, ".clipsharp_hl_*.tmp", SearchOption.AllDirectories));
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public async Task ScanAsync_HonorsCancellationToken()
    {
        var root = NewTempDirectory();
        try
        {
            WriteFile(Path.Combine(root, "pool", "a.bin"), [1, 2, 3]);
            using var cts = new CancellationTokenSource();
            cts.Cancel();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                ArchiveHealthService.ScanAsync(root, cts.Token));
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public async Task RepairAsync_RejectsLiveSteamPath()
    {
        var fakeSteam = Path.Combine(Path.GetTempPath(), "steamapps", "common", "Counter-Strike Global Offensive");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ArchiveHealthService.RepairAsync(fakeSteam, CancellationToken.None));
    }

    [Fact]
    public void MoveSameVolume_RejectsDestinationOverlappingLiveSteam()
    {
        var root = NewTempDirectory();
        try
        {
            var src = Path.Combine(root, "archive_src");
            Directory.CreateDirectory(src);

            var steamDst = Path.Combine(root, "steamapps", "common", "Counter-Strike Global Offensive", "ClipSharp_Archive");
            var steamRes = ArchiveHealthService.MoveArchiveSameVolume(src, steamDst, isCs2Running: () => false);
            Assert.False(steamRes.Ok);
            Assert.False(steamRes.CrossVolume);
            Assert.True(Directory.Exists(src));

            var customLiveRoot = Path.Combine(root, "custom_live_cs2");
            var customLiveCsgo = Path.Combine(customLiveRoot, "game", "csgo");
            Directory.CreateDirectory(customLiveCsgo);
            var customDst = Path.Combine(customLiveRoot, "archive_dst");
            var customRes = ArchiveHealthService.MoveArchiveSameVolume(
                src,
                customDst,
                isCs2Running: () => false,
                liveCsgoDir: customLiveCsgo);
            Assert.False(customRes.Ok);
            Assert.False(customRes.CrossVolume);
            Assert.True(Directory.Exists(src));
        }
        finally { DeleteTempDirectory(root); }
    }

    [Fact]
    public void RewritePathPrefix_RewritesMatchingRootAndIgnoresSiblingPrefix()
    {
        var root = NewTempDirectory();
        try
        {
            var dbPath = Path.Combine(root, "matches.db");
            var oldRoot = Path.Combine(root, "Archive");
            var newRoot = Path.Combine(root, "MovedArchive");
            var siblingRoot = oldRoot + "2";

            var matchDem = Path.Combine(oldRoot, "demos", "14200", "m1.dem");
            var matchVault = Path.Combine(oldRoot, "vault", "14200", "m1.dem.gz");
            var siblingDem = Path.Combine(siblingRoot, "demos", "14200", "m2.dem");
            var siblingVault = Path.Combine(siblingRoot, "vault", "14200", "m2.dem.gz");
            var nullDemVault = Path.Combine(oldRoot, "vault", "14200", "m3.dem.gz");
            var underscoreVault = Path.Combine(oldRoot, "vault", "_sub", "m4.dem.gz");

            using (var ledger = new MatchLedgerStore(dbPath))
            {
                ledger.UpsertMatch(new MatchRecord("m1", null, null, "local", 1, "de_mirage", 14200, "kept", 10, 4, "[]", matchDem.ToLowerInvariant(), null, matchVault, new string('a', 64), "m1.dem"));
                ledger.UpsertMatch(new MatchRecord("m2", null, null, "local", 2, "de_inferno", 14200, "kept", 10, 4, "[]", siblingDem, null, siblingVault, new string('b', 64), "m2.dem"));
                ledger.UpsertMatch(new MatchRecord("m3", null, null, "local", 3, "de_nuke", 14200, "kept", 10, 4, "[]", null, null, nullDemVault, new string('c', 64), "m3.dem"));
                ledger.UpsertMatch(new MatchRecord("m4", null, null, "local", 4, "de_ancient", 14200, "kept", 10, 4, "[]", null, null, underscoreVault, new string('d', 64), "m4.dem"));

                var updated = ledger.RewritePathPrefix(oldRoot, newRoot);
                Assert.Equal(3, updated);

                var m1 = ledger.GetMatch("m1")!;
                Assert.Equal(Path.Combine(newRoot, "demos", "14200", "m1.dem"), m1.DemPath, StringComparer.OrdinalIgnoreCase);
                Assert.Equal(Path.Combine(newRoot, "vault", "14200", "m1.dem.gz"), m1.VaultPath);

                var m2 = ledger.GetMatch("m2")!;
                Assert.Equal(siblingDem, m2.DemPath);
                Assert.Equal(siblingVault, m2.VaultPath);

                var m3 = ledger.GetMatch("m3")!;
                Assert.Null(m3.DemPath);
                Assert.Equal(Path.Combine(newRoot, "vault", "14200", "m3.dem.gz"), m3.VaultPath);

                var m4 = ledger.GetMatch("m4")!;
                Assert.Equal(Path.Combine(newRoot, "vault", "_sub", "m4.dem.gz"), m4.VaultPath);
            }
        }
        finally { DeleteTempDirectory(root); }
    }
}
