using System.Reflection;
using CS2Clipper.Core.Archive;
using CS2Clipper.Core.Config;
using CS2Clipper.Core.Data;
using CS2Clipper.Core.Demos;
using CS2Clipper.Core.Deps;
using CS2Clipper.Core.Recording;
using CS2Clipper.Core.Steam;
using CS2Clipper.Core.Win32;
using Xunit;
using GcMatchList = CS2Clipper.Core.Steam.CMsgGCCStrike15_v2_MatchList;
using GcMatchInfo = CS2Clipper.Core.Steam.CDataGCCStrike15_v2_MatchInfo;
using GcRoundStats = CS2Clipper.Core.Steam.CMsgGCCStrike15_v2_MatchmakingServerRoundStats;

namespace CS2Clipper.Core.Tests;

public class SafetyRegressionTests
{
    [Fact]
    public void PathSafety_ContainsDriveRoot_AndRejectsTraversalAndSiblingPrefixes()
    {
        var root = Path.GetPathRoot(Path.GetTempPath())!;
        var inside = Path.Combine(root, "cs2clipper-path-test", "file.bin");
        var sibling = Path.Combine(root, "cs2clipper-path-test-evil", "file.bin");
        Assert.True(PathSafety.IsWithin(Path.Combine(root, "cs2clipper-path-test"), inside));
        Assert.False(PathSafety.IsWithin(Path.Combine(root, "cs2clipper-path-test"), sibling));
        Assert.Throws<InvalidOperationException>(() => PathSafety.EnsureSafeRelativePath("../outside.bin"));
        Assert.Throws<InvalidOperationException>(() => PathSafety.EnsureSafeRelativePath("C:drive-relative.bin"));

        var sanitized = PathSafety.SanitizeComponent("../../branch name");
        Assert.DoesNotContain("/", sanitized);
        Assert.DoesNotContain("\\", sanitized);
        Assert.DoesNotContain("..", sanitized);
    }

    [Fact]
    public void CsgoFolderCanonicalization_AcceptsRootGameAndCsgoPicks()
    {
        var tmp = NewTempDirectory();
        try
        {
            var root = Path.Combine(tmp, "CS2");
            var game = Path.Combine(root, "game");
            var csgo = Path.Combine(game, "csgo");
            Directory.CreateDirectory(csgo);
            Directory.CreateDirectory(Path.Combine(game, "bin", "win64"));
            File.WriteAllText(Path.Combine(game, "bin", "win64", "cs2.exe"), "stub");

            Assert.Equal(PathSafety.FullPath(csgo), SteamEnvironment.FindCsgoDir(null, root));
            Assert.Equal(PathSafety.FullPath(csgo), SteamEnvironment.FindCsgoDir(null, game));
            Assert.Equal(PathSafety.FullPath(csgo), SteamEnvironment.FindCsgoDir(null, csgo));
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void PendingConfigBackup_IsNotOverwritten_WhenRecoveryFails()
    {
        var tmp = NewTempDirectory();
        var cfg = Path.Combine(tmp, "cfg");
        var backup = Path.Combine(tmp, "backup");
        Directory.CreateDirectory(cfg);
        try
        {
            var video = Path.Combine(cfg, "cs2_video.txt");
            File.WriteAllText(video, "original-config");
            var first = new SafeConfigGuard(cfg, backup);
            first.Backup();
            var backedUp = Path.Combine(backup, "cs2_video.txt");
            var originalBytes = File.ReadAllBytes(backedUp);

            // Simulate an unreadable pending manifest, so automatic recovery cannot succeed.
            File.WriteAllText(Path.Combine(backup, "meta.json"), "not-json");
            var second = new SafeConfigGuard(cfg, backup);
            Assert.Throws<InvalidOperationException>(() => second.Backup());
            Assert.Equal(originalBytes, File.ReadAllBytes(backedUp));
            Assert.True(File.Exists(Path.Combine(backup, "meta.json")));
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void FailedConfigRestore_RetainsBackupAndThrowsWhenSuccessIsRequired()
    {
        var tmp = NewTempDirectory();
        var cfg = Path.Combine(tmp, "cfg");
        var backup = Path.Combine(tmp, "backup");
        Directory.CreateDirectory(cfg);
        try
        {
            File.WriteAllText(Path.Combine(cfg, "cs2_video.txt"), "original-config");
            var guard = new SafeConfigGuard(cfg, backup);
            guard.Backup();
            File.Delete(Path.Combine(backup, "cs2_video.txt"));

            Assert.False(guard.TryRestore());
            Assert.True(Directory.Exists(backup));
            Assert.Throws<InvalidOperationException>(() => guard.RestoreOrThrow());
            Assert.True(Directory.Exists(backup));
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void ValueGate_ReturnsTheHighlightThatActuallyQualified()
    {
        var policy = new ValueGatePolicy { KeepMinKills = 3, KeepClutch1vX = 2, KeepMinScore = 60 };
        var qualifier = new HighlightItem { Id = "qualifier", KillsCount = 4, Score = 80, Tags = ["four"] };
        var unrelatedBest = new HighlightItem { Id = "unrelated", KillsCount = 1, Score = 999, Tags = ["one"] };

        var result = policy.Evaluate([unrelatedBest, qualifier]);

        Assert.True(result.Keep);
        Assert.Equal("multikill_4k", result.Reason);
        Assert.Equal(4, result.BestKills);
        Assert.Equal(80, result.BestScore);
        Assert.Same(qualifier, result.BestHighlight);
        Assert.Equal(["four"], result.BestTags);
    }

    [Fact]
    public void SmartFileName_SanitizesEveryUntrustedComponent()
    {
        var highlight = new HighlightItem
        {
            MapDisplay = "../../map",
            Label = "../outside\\label",
            PlayerName = "player",
            Weapons = ["../../weapon"],
            MatchId = "match",
        };
        var name = ClipRecorderService.BuildSmartFileName(highlight, "live");
        Assert.Equal(name, Path.GetFileName(name));
        Assert.DoesNotContain("/", name);
        Assert.DoesNotContain("\\", name);
        Assert.DoesNotContain("..", name);
    }

    [Fact]
    public void LegacySnapshotMigration_RequiresACompleteMutableTreeAndWritesVersionedMarker()
    {
        var tmp = NewTempDirectory();
        try
        {
            var valid = CreateSnapshotTree(tmp, "live_14202", includeMutableDirs: true);
            Assert.True(CasPoolManager.TryMigrateLegacySnapshot(valid, 14202));
            var marker = File.ReadAllText(Path.Combine(valid, "snapshot.complete"));
            Assert.Contains("version=2", marker);
            Assert.Contains("protocol=14202", marker);
            Assert.True(CasPoolManager.IsCompleteSnapshot(valid, 14202));

            var incomplete = CreateSnapshotTree(tmp, "branch_incomplete", includeMutableDirs: false);
            Assert.False(CasPoolManager.TryMigrateLegacySnapshot(incomplete));
            Assert.False(File.Exists(Path.Combine(incomplete, "snapshot.complete")));
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void SnapshotUpdateGuard_RejectsMidUpdateBeforeWritingCompletionMarker()
    {
        var tmp = NewTempDirectory();
        try
        {
            var steamApps = Path.Combine(tmp, "steamapps");
            var liveRoot = Path.Combine(steamApps, "common", "Counter-Strike Global Offensive");
            var liveCsgo = Path.Combine(liveRoot, "game", "csgo");
            Directory.CreateDirectory(liveCsgo);
            Directory.CreateDirectory(Path.Combine(liveRoot, "game", "bin", "win64"));
            File.WriteAllText(Path.Combine(liveRoot, "game", "bin", "win64", "cs2.exe"), "stub");
            File.WriteAllText(Path.Combine(liveCsgo, "steam.inf"), "PatchVersion=1.42.0.2\n");
            File.WriteAllText(Path.Combine(steamApps, "appmanifest_730.acf"),
                "\"AppState\" { \"StateFlags\" \"1026\" \"BytesDownloaded\" \"1\" \"BytesToDownload\" \"2\" }");

            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            Assert.Throws<InvalidOperationException>(() =>
                pool.TrySnapshotLiveCs2(liveCsgo, 14202, customFolderName: "live_test"));
            Assert.False(File.Exists(Path.Combine(pool.AnchorsDir, "live_test", "snapshot.complete")));

            File.Delete(Path.Combine(steamApps, "appmanifest_730.acf"));
            Assert.Throws<InvalidOperationException>(() =>
                pool.TrySnapshotLiveCs2(liveCsgo, 14202, customFolderName: "live_unknown"));
            Assert.False(File.Exists(Path.Combine(pool.AnchorsDir, "live_unknown", "snapshot.complete")));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public void LiveSnapshot_CopiesConfigsIndependentlyAndKeepsGameHardlinks()
    {
        var tmp = NewTempDirectory();
        try
        {
            var steamApps = Path.Combine(tmp, "steamapps");
            var liveRoot = Path.Combine(steamApps, "common", "Counter-Strike Global Offensive");
            var liveCsgo = Path.Combine(liveRoot, "game", "csgo");
            var liveBin = Path.Combine(liveRoot, "game", "bin", "win64");
            var liveCfg = Path.Combine(liveCsgo, "cfg");
            var contentDir = Path.Combine(liveRoot, "content", "csgo");
            var lowViolenceDir = Path.Combine(liveRoot, "game", "csgo_lv");
            Directory.CreateDirectory(liveBin);
            Directory.CreateDirectory(liveCfg);
            Directory.CreateDirectory(contentDir);
            Directory.CreateDirectory(lowViolenceDir);
            Directory.CreateDirectory(Path.Combine(liveCsgo, "replays"));
            var sourceExe = Path.Combine(liveBin, "cs2.exe");
            var sourceDefault = Path.Combine(liveCfg, "user_keys_default.vcfg");
            var sourceSignature = Path.Combine(liveBin, "csgo.signatures");
            File.WriteAllText(sourceExe, "stub");
            File.WriteAllText(Path.Combine(liveCsgo, "steam.inf"), "PatchVersion=1.42.0.2\n");
            File.WriteAllText(sourceDefault, "default-keys");
            File.WriteAllText(sourceSignature, "runtime-signatures");
            File.WriteAllText(Path.Combine(liveCfg, "boot.vcfg"), "boot");
            File.WriteAllText(Path.Combine(liveCfg, "config.cfg"), "user-config");
            File.WriteAllText(Path.Combine(contentDir, "addon.txt"), "top-level-content");
            File.WriteAllText(Path.Combine(lowViolenceDir, "gameinfo.gi"), "low-violence");
            File.WriteAllText(Path.Combine(liveBin, "crash.mdmp"), "dump");
            File.WriteAllText(Path.Combine(liveCsgo, "replays", "ignore.dem"), "replay");
            File.WriteAllText(Path.Combine(steamApps, "appmanifest_730.acf"),
                "\"AppState\" { \"StateFlags\" \"4\" \"BetaKey\" \"public\" }");

            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            Assert.True(pool.TrySnapshotLiveCs2(liveCsgo, 14202, minFreeFraction: 0, customFolderName: "live_config"));

            var snapshot = Path.Combine(pool.AnchorsDir, "live_config");
            var snapshotDefault = Path.Combine(snapshot, "game", "csgo", "cfg", "user_keys_default.vcfg");
            var snapshotExe = Path.Combine(snapshot, "game", "bin", "win64", "cs2.exe");
            var snapshotSignature = Path.Combine(snapshot, "game", "bin", "win64", "csgo.signatures");
            Assert.True(File.Exists(snapshotDefault));
            Assert.True(File.Exists(snapshotSignature));
            Assert.True(File.Exists(Path.Combine(snapshot, "game", "csgo", "cfg", "boot.vcfg")));
            Assert.True(File.Exists(Path.Combine(snapshot, "game", "csgo", "cfg", "config.cfg")));
            Assert.True(File.Exists(Path.Combine(snapshot, "content", "csgo", "addon.txt")));
            Assert.True(File.Exists(Path.Combine(snapshot, "game", "csgo_lv", "gameinfo.gi")));
            Assert.False(File.Exists(Path.Combine(snapshot, "game", "bin", "win64", "crash.mdmp")));
            Assert.False(File.Exists(Path.Combine(snapshot, "game", "csgo", "replays", "ignore.dem")));
            Assert.Equal(1u, NativeMethods.GetHardLinkCount(sourceDefault));
            Assert.Equal(1u, NativeMethods.GetHardLinkCount(snapshotDefault));
            Assert.Equal(1u, NativeMethods.GetHardLinkCount(sourceSignature));
            Assert.Equal(1u, NativeMethods.GetHardLinkCount(snapshotSignature));
            Assert.Equal(2u, NativeMethods.GetHardLinkCount(sourceExe));
            Assert.Equal(2u, NativeMethods.GetHardLinkCount(snapshotExe));
            Assert.True(CasPoolManager.IsCompleteSnapshot(snapshot, 14202));

            File.WriteAllText(sourceDefault, "changed-live-config");
            Assert.Equal("default-keys", File.ReadAllText(snapshotDefault));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public void ArchiveHardlink_RejectsRelativePathEscapeBeforeNativeCall()
    {
        var tmp = NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            var source = Path.Combine(tmp, "source.bin");
            File.WriteAllText(source, "source");
            Assert.Throws<InvalidOperationException>(() =>
                pool.LinkIntoTree(Path.Combine(pool.AnchorsDir, "pack"), "../outside.bin", source));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public void DemoFinalization_UsesCustomArchiveRoot_AndRetainsOutsidePaths()
    {
        var tmp = NewTempDirectory();
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var demos = Path.Combine(tmp, "custom-archive", "demos");
            Directory.CreateDirectory(demos);
            var inside = Path.Combine(demos, "inside.dem");
            var outside = Path.Combine(tmp, "outside.dem");
            File.WriteAllText(inside, "inside");
            File.WriteAllText(outside, "outside");
            ledger.UpsertMatch(NewMatch("inside-match", inside));
            ledger.UpsertMatch(NewMatch("outside-match", outside));
            var recorder = new ClipRecorderService(new DependencyService(), ledger, archiveDemosDir: demos);
            var method = typeof(ClipRecorderService).GetMethod("FinalizeMatchRender", BindingFlags.NonPublic | BindingFlags.Instance)!;

            method.Invoke(recorder, new object?[] { new HighlightItem { MatchId = "inside-match", DemoPath = inside }, true, null });
            method.Invoke(recorder, new object?[] { new HighlightItem { MatchId = "outside-match", DemoPath = outside }, true, null });

            Assert.False(File.Exists(inside));
            Assert.True(File.Exists(outside));
            Assert.Null(ledger.ListMatches(10).Single(m => m.MatchId == "inside-match").DemPath);
            Assert.Equal(outside, ledger.ListMatches(10).Single(m => m.MatchId == "outside-match").DemPath);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public void RetryBookkeeping_IncludesPendingJobsAfterFatalFailure()
    {
        var queue = new RenderQueueService(null!);
        var items = new List<RenderRequestItem>
        {
            new() { Highlight = new HighlightItem { Id = "one" }, Variants = ["live", "slowmo"], DisableAutoCut = true },
            new() { Highlight = new HighlightItem { Id = "two" }, Variants = ["live", "xray"] },
        };
        var indexes = new List<List<(string Variant, int Index)>>
        {
            new() { ("live", 0), ("slowmo", 1) },
            new() { ("live", 2), ("xray", 3) },
        };
        var method = typeof(RenderQueueService).GetMethod("RecordRetryItems", BindingFlags.NonPublic | BindingFlags.Instance)!;
        method.Invoke(queue, new object?[]
        {
            items, indexes, new HashSet<int> { 0 }, new HashSet<int> { 1 }, true,
        });

        var retry = queue.GetLastFailedItems();
        Assert.Equal(2, retry.Count);
        Assert.Equal(["slowmo"], retry[0].Variants);
        Assert.True(retry[0].DisableAutoCut);
        Assert.Equal(["live", "xray"], retry[1].Variants);
        Assert.False(retry[1].DisableAutoCut);
    }

    [Fact]
    public void AbandonedBuildingDirectories_AreSweptWithoutDeletingPendingOrRecentBackups()
    {
        var tmp = NewTempDirectory();
        var root = Path.Combine(tmp, "backups");
        Directory.CreateDirectory(root);
        try
        {
            var stale = Path.Combine(root, "old.building-1");
            var pending = Path.Combine(root, "pending.building-2");
            var recent = Path.Combine(root, "recent.building-3");
            foreach (var dir in new[] { stale, pending, recent }) Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(pending, "meta.json"), "not-json");
            Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddMinutes(-30));
            Directory.SetLastWriteTimeUtc(pending, DateTime.UtcNow.AddMinutes(-30));

            Assert.False(SafeConfigGuard.RecoverIfStale(root));
            Assert.False(Directory.Exists(stale));
            Assert.True(Directory.Exists(pending));
            Assert.True(Directory.Exists(recent));
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void ValidSecrets_RoundTripAndClearOnlySteamSessionFields()
    {
        var tmp = NewTempDirectory();
        var path = Path.Combine(tmp, "secrets.dat");
        try
        {
            var store = new SecretStore(path);
            store.Save(new SecretPayload
            {
                SteamUsername = "user",
                SteamRefreshToken = "refresh",
                MatchAuthCode = "match",
                SteamWebApiKey = "web",
            });
            var loaded = store.Load();
            Assert.Equal("user", loaded.SteamUsername);
            Assert.Equal("refresh", loaded.SteamRefreshToken);
            Assert.Equal("match", loaded.MatchAuthCode);
            Assert.Equal("web", loaded.SteamWebApiKey);

            store.ClearSteamSession();
            var cleared = store.Load();
            Assert.Null(cleared.SteamUsername);
            Assert.Null(cleared.SteamRefreshToken);
            Assert.Equal("match", cleared.MatchAuthCode);
            Assert.Equal("web", cleared.SteamWebApiKey);
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void CorruptSecrets_AreNotTreatedAsEmptyOrOverwritten()
    {
        var tmp = NewTempDirectory();
        var path = Path.Combine(tmp, "secrets.dat");
        try
        {
            var original = new byte[] { 1, 2, 3, 4, 5 };
            File.WriteAllBytes(path, original);
            var store = new SecretStore(path);
            Assert.Throws<InvalidDataException>(() => store.Load());
            Assert.Throws<InvalidDataException>(() => store.Save(new SecretPayload { SteamUsername = "replacement" }));
            Assert.Equal(original, File.ReadAllBytes(path));
        }
        finally { DeleteTempDirectory(tmp); }
    }

    [Fact]
    public void SnapshotDiscovery_DoesNotWaitForInProgressSnapshotGate()
    {
        var tmp = NewTempDirectory();
        Thread? holder = null;
        ManualResetEventSlim? entered = null;
        ManualResetEventSlim? release = null;
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
            pool.EnsureDirectories();
            var snapshot = CreateSnapshotTree(tmp, "live_14202", includeMutableDirs: true);
            var gate = typeof(CasPoolManager)
                .GetField("SnapshotGate", BindingFlags.Static | BindingFlags.NonPublic)!
                .GetValue(null)!;

            entered = new ManualResetEventSlim(false);
            release = new ManualResetEventSlim(false);
            holder = new Thread(() =>
            {
                Monitor.Enter(gate);
                try
                {
                    entered.Set();
                    release.Wait();
                }
                finally { Monitor.Exit(gate); }
            })
            { IsBackground = true, Name = "SnapshotGateTestHolder" };
            holder.Start();
            Assert.True(entered.Wait(TimeSpan.FromSeconds(5)));

            var started = DateTime.UtcNow;
            var during = pool.DiscoverArchivedBuilds();
            var elapsed = DateTime.UtcNow - started;

            Assert.True(elapsed < TimeSpan.FromSeconds(2), $"Discovery blocked for {elapsed}.");
            Assert.DoesNotContain(during, b => b.Id == "live_14202");
            Assert.False(File.Exists(Path.Combine(snapshot, "snapshot.complete")));

            release.Set();
            Assert.True(holder.Join(TimeSpan.FromSeconds(5)));
            holder = null;

            var after = pool.DiscoverArchivedBuilds();
            Assert.Contains(after, b => b.Id == "live_14202");
            Assert.True(File.Exists(Path.Combine(snapshot, "snapshot.complete")));
        }
        finally
        {
            release?.Set();
            holder?.Join(TimeSpan.FromSeconds(5));
            entered?.Dispose();
            release?.Dispose();
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            DeleteTempDirectory(tmp);
        }
    }

    [Fact]
    public void GcReplyCorrelation_RequiresMatchAndAvailableOutcomeIdentity()
    {
        var pendingType = typeof(SteamSessionManager).GetNestedType("PendingMatchRequest", BindingFlags.NonPublic)!;
        var completion = new TaskCompletionSource<GcMatchList?>();
        var pending = Activator.CreateInstance(
            pendingType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [123UL, 456UL, 789u, 77854445u, completion],
            culture: null)!;
        var method = typeof(SteamSessionManager).GetMethod("ReplyMatchesRequest", BindingFlags.NonPublic | BindingFlags.Static)!;

        var matching = MakeMatchList(123, 456);
        var wrongOutcome = MakeMatchList(123, 999);
        var wrongMatch = MakeMatchList(999, 456);
        var noReservation = MakeMatchList(123, 0);
        var wrongAccount = MakeMatchList(123, 456);
        wrongAccount.AccountId = 999;
        var matchingAccount = MakeMatchList(123, 456);
        matchingAccount.AccountId = 77854445;

        Assert.True((bool)method.Invoke(null, [matching, pending])!);
        Assert.False((bool)method.Invoke(null, [wrongOutcome, pending])!);
        Assert.False((bool)method.Invoke(null, [wrongMatch, pending])!);
        Assert.True((bool)method.Invoke(null, [noReservation, pending])!);
        Assert.False((bool)method.Invoke(null, [wrongAccount, pending])!);
        Assert.True((bool)method.Invoke(null, [matchingAccount, pending])!);

        var unknownAccountPending = Activator.CreateInstance(
            pendingType,
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic,
            binder: null,
            args: [123UL, 456UL, 789u, 0u, completion],
            culture: null)!;
        Assert.False((bool)method.Invoke(null, [wrongAccount, unknownAccountPending])!);
    }

    private static GcMatchList MakeMatchList(ulong matchId, ulong reservationId) =>
        new()
        {
            Matches =
            [
                new GcMatchInfo
                {
                    MatchId = matchId,
                    RoundStatsAll =
                    [
                        new GcRoundStats { ReservationId = reservationId },
                    ],
                },
            ],
        };

    private static MatchRecord NewMatch(string id, string demoPath) =>
        new(id, null, null, "test", null, "de_test", 14202, "captured", 0, 0, "[]", demoPath, null);

    private static string CreateSnapshotTree(string tmp, string id, bool includeMutableDirs)
    {
        var root = Path.Combine(tmp, "archive", "anchors", id);
        var csgo = Path.Combine(root, "game", "csgo");
        Directory.CreateDirectory(csgo);
        Directory.CreateDirectory(Path.Combine(root, "game", "bin", "win64"));
        File.WriteAllText(Path.Combine(root, "game", "bin", "win64", "cs2.exe"), "stub");
        File.WriteAllText(Path.Combine(csgo, "steam.inf"), "PatchVersion=1.42.0.2\nVersionDate=Jan 01 2026\n");
        if (includeMutableDirs)
        {
            Directory.CreateDirectory(Path.Combine(csgo, "cfg"));
            File.WriteAllText(Path.Combine(csgo, "cfg", "user_keys_default.vcfg"), "default-keys");
            Directory.CreateDirectory(Path.Combine(csgo, "replays"));
            Directory.CreateDirectory(Path.Combine(csgo, "movie_ace_tmp"));
        }
        return root;
    }

    private static string NewTempDirectory()
    {
        var path = Path.Combine(Path.GetTempPath(), $"cs2safety_{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void DeleteTempDirectory(string path)
    {
        try
        {
            if (!Directory.Exists(path)) return;
            foreach (var file in Directory.EnumerateFiles(path, "*", SearchOption.AllDirectories))
                SafeConfigGuard.ClearReadOnly(file);
            Directory.Delete(path, recursive: true);
        }
        catch { }
    }
}
