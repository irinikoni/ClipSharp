using CS2Clipper.Core.Archive;
using CS2Clipper.Core.Data;
using CS2Clipper.Core.Win32;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class GuidedAcquisitionPlannerTests
{
    [Fact]
    public void ClosestBranch_UsesExactOrNearestCompatibleCheckpoint()
    {
        var branches = TestBranches();
        Assert.Equal("1.41.4.1", GuidedAcquisitionPlanner.FindClosestCompatibleBranch(14138, branches)?.Name);
        Assert.Equal("1.41.4.1", GuidedAcquisitionPlanner.FindClosestCompatibleBranch(14141, branches)?.Name);
        Assert.Equal("1.41.6.7", GuidedAcquisitionPlanner.FindClosestCompatibleBranch(14163, branches)?.Name);
        Assert.Null(GuidedAcquisitionPlanner.FindClosestCompatibleBranch(14030, branches));
        Assert.Null(GuidedAcquisitionPlanner.FindClosestCompatibleBranch(14202, branches));
    }

    [Fact]
    public void CheckpointTargets_GroupLegacyProtocolsWithoutDuplicateDownloads()
    {
        var targets = GuidedAcquisitionPlanner.FindCheckpointTargets(
            [14137, 14138, 14141, 14163, 14141], TestBranches());
        Assert.Equal([14141, 14167], targets.Select(t => t.Protocol).ToArray());
        Assert.Equal(["1.41.4.1", "1.41.6.7"], targets.Select(t => t.Name).ToArray());
        Assert.Empty(GuidedAcquisitionPlanner.FindCheckpointTargets([14030], TestBranches()));
    }

    [Fact]
    public void ResolveCsgoDir_CompatibleOverrideWins_ButIncompatibleOverrideFallsBackToArchive()
    {
        var tmp = NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            var archivedCsgo = CreateBuild(
                Path.Combine(pool.AnchorsDir, "branch_1.41.4.1"), "1.41.4.1", 14141, marker: true);
            var overrideCsgo = CreateBuild(Path.Combine(tmp, "override"), "1.42.0.2", 14202, marker: false);
            var overrideRoot = Path.GetFullPath(Path.Combine(overrideCsgo, "..", ".."));
            var router = new ProtocolRouter(pool, new BlueprintService(Path.Combine(tmp, "no-blueprints")));
            var branches = TestBranches();

            Assert.Equal(archivedCsgo, router.ResolveCsgoDir(14141, null, branches, null, overrideRoot));
            Assert.Equal(overrideCsgo, router.ResolveCsgoDir(14202, null, branches, null, overrideRoot));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public void ClipRouting_UsesLiveThenVerifiedSnapshotAndReportsMissingCheckpoint()
    {
        var tmp = NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            var liveCsgo = CreateBuild(Path.Combine(tmp, "live"), "1.42.0.2", 14202, marker: false);
            var liveRoot = Path.GetFullPath(Path.Combine(liveCsgo, "..", ".."));
            CreateBuild(Path.Combine(pool.AnchorsDir, "live_14202"), "1.42.0.2", 14202, marker: true);
            var branchCsgo = CreateBuild(
                Path.Combine(pool.AnchorsDir, "branch_1.41.4.1"), "1.41.4.1", 14141, marker: true);
            var incompleteRoot = Path.Combine(pool.AnchorsDir, "branch_1.41.6.7");
            CreateBuild(incompleteRoot, "1.41.6.7", 14167, marker: false);
            File.WriteAllText(Path.Combine(incompleteRoot, "snapshot.complete"),
                "version=2\nprotocol=14167\ncomplete=true\n");

            var router = new ProtocolRouter(pool, new BlueprintService(Path.Combine(tmp, "no-blueprints")));
            var branches = TestBranches();

            // A compatible active build wins even when an exact snapshot also exists.
            Assert.Equal(liveCsgo, router.ResolveCsgoDir(14202, null, branches, null, liveRoot));
            Assert.Equal("live_ready", router.ClassifyStatus(14202, liveCsgo, branches));

            // An incompatible active build falls back to a complete compatible snapshot.
            Assert.Equal(branchCsgo, router.ResolveCsgoDir(14141, null, branches, null, liveRoot));
            Assert.Equal("anchor_ready", router.ClassifyStatus(14141, liveCsgo, branches));

            // An incomplete snapshot is not routable; report the checkpoint so render.start
            // can prepare confirmed acquisition instead of launching a broken build.
            Assert.Null(router.ResolveCsgoDir(14167, null, branches, null, liveRoot));
            Assert.Equal("needs_branch_1.41.6.7", router.ClassifyStatus(14167, liveCsgo, branches));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public void HasCompleteSnapshot_UsesExactCustomFolderAndProtocol()
    {
        var tmp = NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            const string folder = "branch_1.41.4.1";
            var csgo = CreateBuild(Path.Combine(pool.AnchorsDir, folder), "1.41.4.1", 14141, marker: false);
            Assert.False(pool.HasCompleteSnapshot(14141, folder));

            File.WriteAllText(Path.Combine(pool.AnchorsDir, folder, "snapshot.complete"),
                "version=2\nprotocol=14141\ncomplete=true\n");
            Assert.False(pool.HasCompleteSnapshot(14141, folder)); // Required launch config is missing.
            Directory.CreateDirectory(Path.Combine(csgo, "cfg"));
            File.WriteAllText(Path.Combine(csgo, "cfg", "user_keys_default.vcfg"), "default-keys");
            Assert.True(pool.HasCompleteSnapshot(14141, folder));
            Assert.False(pool.HasCompleteSnapshot(14167, folder));
            Assert.False(pool.HasCompleteSnapshot(14141, "branch_other"));

            File.WriteAllText(Path.Combine(pool.AnchorsDir, folder, "snapshot.complete"),
                "version=2\nprotocol=14167\ncomplete=true\n");
            Assert.False(pool.HasCompleteSnapshot(14167, folder)); // Marker disagrees with steam.inf.

            File.WriteAllText(Path.Combine(pool.AnchorsDir, folder, "snapshot.complete"),
                "version=2\nprotocol=14141\ncomplete=true\n");
            File.Delete(Path.Combine(csgo, "steam.inf"));
            Assert.False(pool.HasCompleteSnapshot(14141, folder)); // Marker alone is not routable.
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public void MissingOrLockedManifest_IsUnknownAndCannotFinishRestore()
    {
        var tmp = NewTempDirectory();
        var steamapps = Path.Combine(tmp, "steamapps");
        var manifest = Path.Combine(steamapps, "appmanifest_730.acf");
        var method = typeof(GuidedSnapshotManager).GetMethod(
            "ShouldFinishRestoreWait", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        bool CanFinish(SteamAppState state) => (bool)method.Invoke(null, [state, true])!;
        try
        {
            Directory.CreateDirectory(steamapps);
            var missing = SteamEnvironment.ReadSteamAppState(null, tmp);
            Assert.False(missing.IsKnown);
            Assert.True(missing.Updating);
            Assert.False(CanFinish(missing));

            File.WriteAllText(manifest, "\"AppState\" { \"StateFlags\" \"4\" \"BetaKey\" \"public\" }");
            using (var locked = new FileStream(manifest, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var unreadable = SteamEnvironment.ReadSteamAppState(null, tmp);
                Assert.False(unreadable.IsKnown);
                Assert.True(unreadable.Updating);
                Assert.False(CanFinish(unreadable));
            }

            var ready = SteamEnvironment.ReadSteamAppState(null, tmp);
            Assert.True(ready.IsKnown);
            Assert.False(ready.Updating);
            Assert.True(CanFinish(ready));
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void RestoreWait_SkipNeverFinishesWhileSteamIsUpdating()
    {
        var method = typeof(GuidedSnapshotManager).GetMethod(
            "ShouldFinishRestoreWait", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        bool Invoke(SteamAppState state, bool skip) => (bool)method.Invoke(null, [state, skip])!;
        var updating = new SteamAppState("", 4, true, 0, 0, 0, null, null);
        var publicReady = new SteamAppState("", 4, false, 0, 0, 0, null, null);
        var betaIdle = new SteamAppState("1.41.4.1", 4, false, 0, 0, 0, null, null);
        var notReady = new SteamAppState("", 0, false, 0, 0, 0, null, null);
        var unknown = publicReady with { IsKnown = false };

        Assert.False(Invoke(unknown, true));
        Assert.False(Invoke(updating, true));
        Assert.False(Invoke(notReady, true));
        Assert.True(Invoke(publicReady, false));
        Assert.True(Invoke(betaIdle, true));
        Assert.False(Invoke(betaIdle, false));
    }

    private static List<Cs2BetaBranch> TestBranches() =>
    [
        new("1.41.2.9", 14129, "19-Jan-2026"),
        new("1.41.4.1", 14141, "19-Apr-2026"),
        new("1.41.6.7", 14167, "06-Jul-2026"),
        new("1.41.8.1", 14181, "21-Sep-2026"),
        new("1.42.0.0", 14200, ""),
        new("1.42.0.1", 14201, ""),
    ];

    private static string CreateBuild(string root, string patch, int protocol, bool marker)
    {
        var csgo = Path.Combine(root, "game", "csgo");
        Directory.CreateDirectory(csgo);
        Directory.CreateDirectory(Path.Combine(root, "game", "bin", "win64"));
        File.WriteAllText(Path.Combine(root, "game", "bin", "win64", "cs2.exe"), "stub");
        File.WriteAllText(Path.Combine(csgo, "steam.inf"), $"PatchVersion={patch}\n");
        if (marker)
        {
            Directory.CreateDirectory(Path.Combine(csgo, "cfg"));
            File.WriteAllText(Path.Combine(csgo, "cfg", "user_keys_default.vcfg"), "default-keys");
            File.WriteAllText(Path.Combine(root, "snapshot.complete"), $"version=2\nprotocol={protocol}\ncomplete=true\n");
        }
        return Path.GetFullPath(csgo);
    }

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cs2guided_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch { }
    }
}
