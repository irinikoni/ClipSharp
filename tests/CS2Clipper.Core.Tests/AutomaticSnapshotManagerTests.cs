using CS2Clipper.Core.Archive;
using CS2Clipper.Core.Data;
using CS2Clipper.Core.Win32;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class AutomaticSnapshotManagerTests
{
    [Fact]
    public async Task AutomaticDelta_ReusesNearestBaseWithoutMutatingIt_AndPublishesVerifiedTarget()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            var baseRoot = Path.Combine(pool.AnchorsDir, "14163");
            var target = TargetContents();
            WriteBase(baseRoot, "game/bin/win64/cs2.exe", target["game/bin/win64/cs2.exe"]);
            WriteBase(baseRoot, "game/csgo/steam.inf", DeltaAcquisitionPlannerTests.Bytes("PatchVersion=1.41.6.3\n"));
            WriteBase(baseRoot, "game/csgo/same.vpk", target["game/csgo/same.vpk"]);
            WriteBase(baseRoot, "game/csgo/change.vpk", DeltaAcquisitionPlannerTests.Bytes("old-content"));
            WriteBase(baseRoot, "game/csgo/cfg/config.cfg", DeltaAcquisitionPlannerTests.Bytes("base-config"));

            var backend = new FakeDepotBackend(DeltaAcquisitionPlannerTests.ManifestSet(target), target);
            var manager = new GuidedSnapshotManager(pool, backend, _ => true, _ => null);
            manager.StartAutomatic("1.41.6.7", 14167);
            var completion = manager.Completion;
            var waiting = await WaitForStatus(manager, s => s.AwaitingConfirmation);

            Assert.Equal("14163", waiting.BasePackId);
            Assert.Equal(0, backend.DownloadCalls); // Manifest comparison is not file-data download.
            Assert.True(waiting.ReusedBytes > 0);
            Assert.True(waiting.ChangedDataBytes > 0);

            manager.ConfirmAutomatic();
            await completion.WaitAsync(TimeSpan.FromSeconds(15));
            var done = manager.CurrentStatus;

            Assert.False(done.Running);
            Assert.Equal("done", done.Phase);
            Assert.Null(done.Error);
            Assert.Equal(1, backend.DownloadCalls);
            var finalRoot = Path.Combine(pool.AnchorsDir, "branch_1.41.6.7");
            Assert.True(CasPoolManager.IsCompleteSnapshot(finalRoot, 14167));
            Assert.Equal("old-content", ReadText(baseRoot, "game/csgo/change.vpk"));
            Assert.Equal("new-content", ReadText(finalRoot, "game/csgo/change.vpk"));
            Assert.Equal("new-file", ReadText(finalRoot, "game/csgo/new.vpk"));
            Assert.False(File.Exists(Path.Combine(finalRoot, "game", "csgo", "cfg", "config.cfg")));
            Assert.Equal("base-config", ReadText(baseRoot, "game/csgo/cfg/config.cfg"));
            Assert.True(Directory.Exists(Path.Combine(finalRoot, "game", "csgo", "cfg")));

            var baseSame = Path.Combine(baseRoot, "game", "csgo", "same.vpk");
            var finalSame = Path.Combine(finalRoot, "game", "csgo", "same.vpk");
            Assert.Equal(2u, NativeMethods.GetHardLinkCount(baseSame));
            Assert.Equal(2u, NativeMethods.GetHardLinkCount(finalSame));
            var baseChanged = Path.Combine(baseRoot, "game", "csgo", "change.vpk");
            var finalChanged = Path.Combine(finalRoot, "game", "csgo", "change.vpk");
            Assert.Equal(1u, NativeMethods.GetHardLinkCount(baseChanged));
            Assert.Equal(1u, NativeMethods.GetHardLinkCount(finalChanged));
            Assert.Contains("acquisition_mode=automatic_delta", File.ReadLines(Path.Combine(finalRoot, "snapshot.complete")));
            Assert.Contains("base_pack_id=14163", File.ReadLines(Path.Combine(finalRoot, "snapshot.complete")));
            Assert.Empty(Directory.EnumerateDirectories(pool.StagingDir, "auto_*"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public async Task AutomaticDelta_RepairsIncompletePriorSnapshotAndPreservesQuarantine()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            var target = TargetContents();
            var snapshotRoot = Path.Combine(pool.AnchorsDir, "branch_1.41.6.7");
            WriteBase(snapshotRoot, "game/bin/win64/cs2.exe", target["game/bin/win64/cs2.exe"]);
            WriteBase(snapshotRoot, "game/csgo/steam.inf", target["game/csgo/steam.inf"]);
            WriteBase(snapshotRoot, "game/csgo/same.vpk", target["game/csgo/same.vpk"]);
            WriteBase(snapshotRoot, "game/csgo/change.vpk", DeltaAcquisitionPlannerTests.Bytes("old-content"));
            var fallbackRoot = Path.Combine(tmp, "live-fallback");
            WriteBase(fallbackRoot, "game/csgo/new.vpk", target["game/csgo/new.vpk"]);
            WriteBase(fallbackRoot, "game/csgo/cfg/user_keys_default.vcfg", target["game/csgo/cfg/user_keys_default.vcfg"]);
            WriteBase(fallbackRoot, "game/csgo/change.vpk", DeltaAcquisitionPlannerTests.Bytes("wrong-live-content"));
            var expectedFallbackBytes = target["game/csgo/new.vpk"].Length +
                                        target["game/csgo/cfg/user_keys_default.vcfg"].Length;

            Assert.DoesNotContain(pool.DiscoverArchivedBuilds(), b => b.Id == "branch_1.41.6.7");
            Assert.Contains(pool.DiscoverArchivedBuilds(includeIncompleteSnapshots: true),
                b => b.Id == "branch_1.41.6.7" && b.Protocol == 14167 && !b.IsComplete);

            var backend = new FakeDepotBackend(DeltaAcquisitionPlannerTests.ManifestSet(target), target);
            var manager = new GuidedSnapshotManager(pool, backend, _ => true, _ => fallbackRoot);
            manager.StartAutomatic("1.41.6.7", 14167);
            var completion = manager.Completion;
            var waiting = await WaitForStatus(manager, s => s.AwaitingConfirmation);

            Assert.Equal("branch_1.41.6.7", waiting.BasePackId);
            Assert.Equal((long)expectedFallbackBytes, waiting.FallbackReusedBytes);
            Assert.True(waiting.ReusedBytes > waiting.FallbackReusedBytes);
            Assert.Equal(0L, waiting.HardlinkBytes);
            Assert.Equal((long)target["game/csgo/change.vpk"].Length, waiting.ChangedDataBytes);
            // This scenario has no hardlinks or missing files, so every reused/changed byte is copied.
            Assert.Equal(waiting.ReusedBytes + waiting.ChangedDataBytes, waiting.AdditionalDiskBytes);
            Assert.Contains("current local CS2", waiting.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, backend.DownloadCalls);
            manager.ConfirmAutomatic();
            await completion.WaitAsync(TimeSpan.FromSeconds(15));

            var done = manager.CurrentStatus;
            Assert.Equal("done", done.Phase);
            Assert.Null(done.Error);
            Assert.Equal(1, backend.DownloadCalls);
            Assert.Equal((long)expectedFallbackBytes, done.FallbackReusedBytes);
            Assert.Equal((long)target["game/csgo/change.vpk"].Length, done.DownloadedBytes);
            Assert.Contains("current local CS2", done.Message, StringComparison.OrdinalIgnoreCase);
            Assert.True(CasPoolManager.IsCompleteSnapshot(snapshotRoot, 14167));
            Assert.Equal("new-content", ReadText(snapshotRoot, "game/csgo/change.vpk"));
            Assert.Equal("new-file", ReadText(snapshotRoot, "game/csgo/new.vpk"));
            Assert.Equal("default-keys", ReadText(snapshotRoot, "game/csgo/cfg/user_keys_default.vcfg"));
            Assert.Contains($"fallback_reused_bytes={expectedFallbackBytes}",
                File.ReadLines(Path.Combine(snapshotRoot, "snapshot.complete")));

            var quarantine = Assert.Single(Directory.EnumerateDirectories(
                pool.StagingDir, "branch_1.41.6.7.incomplete-*"));
            Assert.Equal("old-content", ReadText(quarantine, "game/csgo/change.vpk"));
            var finalSame = Path.Combine(snapshotRoot, "game", "csgo", "same.vpk");
            var quarantinedSame = Path.Combine(quarantine, "game", "csgo", "same.vpk");
            Assert.Equal(1u, NativeMethods.GetHardLinkCount(finalSame));
            Assert.Equal(1u, NativeMethods.GetHardLinkCount(quarantinedSame));
            Assert.Equal(1u, NativeMethods.GetHardLinkCount(Path.Combine(snapshotRoot, "game", "csgo", "new.vpk")));
            Assert.Equal(1u, NativeMethods.GetHardLinkCount(Path.Combine(snapshotRoot, "game", "csgo", "cfg", "user_keys_default.vcfg")));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public async Task AutomaticDelta_ExistingVerifiedSnapshot_SkipsManifestAndFileDownloads()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            var snapshotRoot = Path.Combine(pool.AnchorsDir, "branch_1.41.6.7");
            WriteBase(snapshotRoot, "game/bin/win64/cs2.exe", DeltaAcquisitionPlannerTests.Bytes("cs2-exe"));
            WriteBase(snapshotRoot, "game/csgo/steam.inf", DeltaAcquisitionPlannerTests.Bytes("PatchVersion=1.41.6.7\n"));
            WriteBase(snapshotRoot, "game/csgo/cfg/user_keys_default.vcfg", DeltaAcquisitionPlannerTests.Bytes("default-keys"));
            File.WriteAllText(Path.Combine(snapshotRoot, "snapshot.complete"),
                "version=2\nprotocol=14167\ncomplete=true\n");

            var backend = new FakeDepotBackend(DeltaAcquisitionPlannerTests.ManifestSet(TargetContents()), TargetContents());
            var manager = new GuidedSnapshotManager(pool, backend, _ => true, _ => null);
            manager.StartAutomatic("1.41.6.7", 14167);
            await manager.Completion.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal("done", manager.CurrentStatus.Phase);
            Assert.Contains("already archived", manager.CurrentStatus.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, backend.FetchCalls);
            Assert.Equal(0, backend.DownloadCalls);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public async Task AutomaticDelta_CancelWhileAwaitingConfirmation_DownloadsNothingAndCleansStaging()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            var baseRoot = Path.Combine(pool.AnchorsDir, "14163");
            var target = TargetContents();
            WriteBase(baseRoot, "game/bin/win64/cs2.exe", target["game/bin/win64/cs2.exe"]);
            WriteBase(baseRoot, "game/csgo/steam.inf", DeltaAcquisitionPlannerTests.Bytes("PatchVersion=1.41.6.3\n"));
            WriteBase(baseRoot, "game/csgo/change.vpk", DeltaAcquisitionPlannerTests.Bytes("old-content"));
            var backend = new FakeDepotBackend(DeltaAcquisitionPlannerTests.ManifestSet(target), target);
            var manager = new GuidedSnapshotManager(pool, backend, _ => true, _ => null);
            manager.StartAutomatic("1.41.6.7", 14167);
            await WaitForStatus(manager, s => s.AwaitingConfirmation);

            await manager.CancelAsync().WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal("cancelled", manager.CurrentStatus.Phase);
            Assert.Equal(0, backend.DownloadCalls);
            Assert.False(Directory.Exists(Path.Combine(pool.AnchorsDir, "branch_1.41.6.7")));
            Assert.Equal("old-content", ReadText(baseRoot, "game/csgo/change.vpk"));
            Assert.Empty(Directory.EnumerateDirectories(pool.StagingDir, "auto_*"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public async Task AutomaticDelta_CorruptDownload_FailsVerificationAndNeverPublishes()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            var baseRoot = Path.Combine(pool.AnchorsDir, "14163");
            var target = TargetContents();
            WriteBase(baseRoot, "game/bin/win64/cs2.exe", target["game/bin/win64/cs2.exe"]);
            WriteBase(baseRoot, "game/csgo/steam.inf", DeltaAcquisitionPlannerTests.Bytes("PatchVersion=1.41.6.3\n"));
            WriteBase(baseRoot, "game/csgo/change.vpk", DeltaAcquisitionPlannerTests.Bytes("old-content"));
            var backend = new FakeDepotBackend(DeltaAcquisitionPlannerTests.ManifestSet(target), target)
            {
                CorruptPath = "game/csgo/change.vpk",
            };
            var manager = new GuidedSnapshotManager(pool, backend, _ => true, _ => null);
            manager.StartAutomatic("1.41.6.7", 14167);
            var completion = manager.Completion;
            await WaitForStatus(manager, s => s.AwaitingConfirmation);
            manager.ConfirmAutomatic();
            await completion.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal("error", manager.CurrentStatus.Phase);
            Assert.Contains("SHA-1", manager.CurrentStatus.Error);
            Assert.False(Directory.Exists(Path.Combine(pool.AnchorsDir, "branch_1.41.6.7")));
            Assert.Equal("old-content", ReadText(baseRoot, "game/csgo/change.vpk"));
            Assert.Empty(Directory.EnumerateDirectories(pool.StagingDir, "auto_*"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public async Task AutomaticDelta_NoBase_RequiresHonestFullDownloadConfirmation()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            var target = TargetContents();
            var backend = new FakeDepotBackend(DeltaAcquisitionPlannerTests.ManifestSet(target), target);
            var manager = new GuidedSnapshotManager(pool, backend, _ => true, _ => null);
            manager.StartAutomatic("1.41.6.7", 14167);
            var completion = manager.Completion;
            var waiting = await WaitForStatus(manager, s => s.AwaitingConfirmation);

            Assert.Null(waiting.BasePackId);
            Assert.Contains("full", waiting.Message, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, backend.DownloadCalls);
            manager.ConfirmAutomatic();
            await completion.WaitAsync(TimeSpan.FromSeconds(15));

            Assert.Equal("done", manager.CurrentStatus.Phase);
            Assert.True(CasPoolManager.IsCompleteSnapshot(Path.Combine(pool.AnchorsDir, "branch_1.41.6.7"), 14167));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public async Task AutomaticDelta_AuthenticationFailure_OffersGuidedFallbackWithoutDownloading()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            var target = TargetContents();
            var backend = new FakeDepotBackend(DeltaAcquisitionPlannerTests.ManifestSet(target), target)
            {
                FetchError = new DepotAuthenticationException("Steam login required."),
            };
            var manager = new GuidedSnapshotManager(pool, backend, _ => true, _ => null);
            manager.StartAutomatic("1.41.6.7", 14167);
            var completion = manager.Completion;
            await completion.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal("error", manager.CurrentStatus.Phase);
            Assert.True(manager.CurrentStatus.CanFallbackGuided);
            Assert.Equal(0, backend.DownloadCalls);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public async Task AutomaticDelta_DepotAccessFailure_OffersGuidedFallbackWithoutDownloading()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            var target = TargetContents();
            var backend = new FakeDepotBackend(DeltaAcquisitionPlannerTests.ManifestSet(target), target)
            {
                FetchError = new DepotAccessException("Steam account 'player' logged in, but depot 2347777 is unavailable."),
            };
            var manager = new GuidedSnapshotManager(pool, backend, _ => true, _ => null);
            manager.StartAutomatic("1.41.6.7", 14167);
            var completion = manager.Completion;
            await completion.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal("error", manager.CurrentStatus.Phase);
            Assert.True(manager.CurrentStatus.CanFallbackGuided);
            Assert.Contains("2347777", manager.CurrentStatus.Error);
            Assert.Equal(0, backend.DownloadCalls);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public async Task AutomaticDelta_SteamStateUnknown_StopsBeforeManifestOrFileDownloads()
    {
        var tmp = DeltaAcquisitionPlannerTests.NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            var target = TargetContents();
            var backend = new FakeDepotBackend(DeltaAcquisitionPlannerTests.ManifestSet(target), target);
            var manager = new GuidedSnapshotManager(pool, backend, _ => false, _ => null);
            manager.StartAutomatic("1.41.6.7", 14167);
            var completion = manager.Completion;
            await completion.WaitAsync(TimeSpan.FromSeconds(10));

            Assert.Equal("error", manager.CurrentStatus.Phase);
            Assert.Contains("Steam is updating", manager.CurrentStatus.Error);
            Assert.Equal(0, backend.FetchCalls);
            Assert.Equal(0, backend.DownloadCalls);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeltaAcquisitionPlannerTests.DeleteTempDirectory(tmp);
        }
    }

    private static Dictionary<string, byte[]> TargetContents() => new()
    {
        ["game/bin/win64/cs2.exe"] = DeltaAcquisitionPlannerTests.Bytes("cs2-exe"),
        ["game/csgo/steam.inf"] = DeltaAcquisitionPlannerTests.Bytes("PatchVersion=1.41.6.7\n"),
        ["game/csgo/same.vpk"] = DeltaAcquisitionPlannerTests.Bytes("shared"),
        ["game/csgo/change.vpk"] = DeltaAcquisitionPlannerTests.Bytes("new-content"),
        ["game/csgo/new.vpk"] = DeltaAcquisitionPlannerTests.Bytes("new-file"),
        ["game/csgo/cfg/user_keys_default.vcfg"] = DeltaAcquisitionPlannerTests.Bytes("default-keys"),
        ["game/csgo/cfg/config.cfg"] = DeltaAcquisitionPlannerTests.Bytes("target-config"),
    };

    private static async Task<GuidedSnapshotStatus> WaitForStatus(
        GuidedSnapshotManager manager,
        Func<GuidedSnapshotStatus, bool> predicate)
    {
        for (var i = 0; i < 500; i++)
        {
            var status = manager.CurrentStatus;
            if (predicate(status)) return status;
            if (!status.Running && status.Phase is "error" or "cancelled") return status;
            await Task.Delay(20);
        }
        throw new TimeoutException($"Timed out waiting for automatic status. Last: {manager.CurrentStatus.Phase}: {manager.CurrentStatus.Message}");
    }

    private static void WriteBase(string root, string relative, byte[] content)
    {
        var path = Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar));
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, content);
    }

    private static string ReadText(string root, string relative) =>
        System.Text.Encoding.UTF8.GetString(File.ReadAllBytes(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar))));

    private sealed class FakeDepotBackend(
        DepotManifestSet manifests,
        IReadOnlyDictionary<string, byte[]> contents) : IDepotDeltaBackend
    {
        public int DownloadCalls { get; private set; }
        public int FetchCalls { get; private set; }
        public string? CorruptPath { get; init; }
        public Exception? FetchError { get; init; }

        public Task<DepotManifestSet> FetchManifestsAsync(
            string branchName,
            string manifestDirectory,
            IProgress<DepotBackendProgress> progress,
            CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            FetchCalls++;
            if (FetchError != null) throw FetchError;
            Directory.CreateDirectory(manifestDirectory);
            var configDir = Path.Combine(manifestDirectory, ".DepotDownloader");
            Directory.CreateDirectory(configDir);
            foreach (var depot in manifests.Depots)
            {
                var lines = new List<string> { $"Content Manifest for Depot {depot.DepotId}", "" };
                lines.AddRange(manifests.Files.Where(f => f.DepotId == depot.DepotId)
                    .Select(f => $"{f.Size,14:d} {1,6:d} {f.Sha1Hex} {f.Flags,5:x} {f.RelativePath}"));
                File.WriteAllLines(Path.Combine(manifestDirectory, $"manifest_{depot.DepotId}_{depot.ManifestId}.txt"), lines);
                var binary = Path.Combine(configDir, $"{depot.DepotId}_{depot.ManifestId}.manifest");
                File.WriteAllText(binary, "mock manifest");
                File.WriteAllText(binary + ".sha", "mock sha");
            }
            return Task.FromResult(manifests);
        }

        public Task<DepotDownloadResult> DownloadAsync(
            DepotManifestSet downloadManifests,
            string branchName,
            string installDirectory,
            string fileListPath,
            IProgress<DepotBackendProgress> progress,
            CancellationToken ct)
        {
            DownloadCalls++;
            var included = File.ReadAllLines(fileListPath).ToHashSet(StringComparer.OrdinalIgnoreCase);
            long downloaded = 0;
            foreach (var file in downloadManifests.Files.Where(f => included.Contains(f.RelativePath)))
            {
                ct.ThrowIfCancellationRequested();
                var destination = Path.Combine(installDirectory, file.RelativePath.Replace('/', Path.DirectorySeparatorChar));
                if (File.Exists(destination) && new FileInfo(destination).Length == file.Size &&
                    DeltaAcquisitionPlanner.ComputeSha1(destination).Equals(file.Sha1Hex, StringComparison.OrdinalIgnoreCase))
                    continue; // DepotDownloader validates and reuses a matching existing file.

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                var data = contents[file.RelativePath];
                if (string.Equals(CorruptPath, file.RelativePath, StringComparison.OrdinalIgnoreCase))
                    data = new byte[data.Length]; // Same length, wrong hash.
                // Deliberately write in place. This is safe only because changed base files
                // were copied, never hardlinked, by the planner.
                using var stream = new FileStream(destination, FileMode.OpenOrCreate, FileAccess.Write, FileShare.None);
                stream.SetLength(0);
                stream.Write(data);
                downloaded += data.Length;
            }
            IReadOnlyList<string> output = [$"Total downloaded: {downloaded} bytes ({downloaded} bytes uncompressed) from {downloadManifests.Depots.Count} depots"];
            return Task.FromResult(new DepotDownloadResult(downloaded, downloaded, output));
        }
    }
}
