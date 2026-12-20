using CS2Clipper.Core.Archive;
using CS2Clipper.Core.Data;
using CS2Clipper.Core.Recording;
using CS2Clipper.Core.Win32;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class AuditRegressionTests
{
    [Fact]
    public void GameInfoPath_Isolates_Csgo_Only_Not_CsgoLv()
    {
        Assert.True(CasPoolManager.IsGameInfoPath("game/csgo/gameinfo.gi"));
        Assert.True(CasPoolManager.IsMutableRuntimePath("game/csgo/gameinfo.gi"));
        Assert.False(CasPoolManager.IsGameInfoPath("game/csgo_lv/gameinfo.gi"));
        Assert.False(CasPoolManager.IsMutableRuntimePath("game/csgo_lv/gameinfo.gi"));
    }

    [Fact]
    public void RankBaseCandidates_Prefers_Complete_Over_Incomplete_Closer_Or_Earlier_Id()
    {
        var builds = new[]
        {
            new CasPoolManager.ArchivedBuildInfo("branch_1.41.4.1", @"F:\a", "1.41.4.1", 14141, null, true, "branch", IsComplete: false),
            new CasPoolManager.ArchivedBuildInfo("live_14141", @"F:\b", "1.41.4.1", 14141, null, true, "snapshot", IsComplete: true),
            new CasPoolManager.ArchivedBuildInfo("branch_1.41.6.3", @"F:\c", "1.41.6.3", 14163, null, true, "branch", IsComplete: false),
        };

        var ranked = DeltaAcquisitionPlanner.RankBaseCandidates(builds, 14163);
        Assert.Equal("live_14141", ranked[0].Id);
        Assert.True(ranked[0].IsComplete);
    }

    [Fact]
    public void ReadSteamAppState_FailsClosed_On_Missing_Or_Zero_StateFlags()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2audit_acf_{Guid.NewGuid():N}");
        var csgo = Path.Combine(tmp, "steamapps", "common", "Counter-Strike Global Offensive", "game", "csgo");
        try
        {
            Directory.CreateDirectory(csgo);
            File.WriteAllText(Path.Combine(csgo, "steam.inf"), "PatchVersion=1.42.0.2\n");
            var acf = Path.Combine(tmp, "steamapps", "appmanifest_730.acf");

            File.WriteAllText(acf, "\"AppState\" { \"appid\" \"730\" }");
            var missing = SteamEnvironment.ReadSteamAppState(csgo, tmp);
            Assert.False(missing.IsKnown);
            Assert.True(missing.Updating);

            File.WriteAllText(acf, "\"AppState\" { \"appid\" \"730\" \"StateFlags\" \"0\" }");
            var zero = SteamEnvironment.ReadSteamAppState(csgo, tmp);
            Assert.True(zero.IsKnown);
            Assert.True(zero.Updating);
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void PatchVersionToProtocol_Rejects_Colliding_Octets()
    {
        Assert.Equal(14202, SteamEnvironment.PatchVersionToProtocol("1.42.0.2"));
        Assert.Null(SteamEnvironment.PatchVersionToProtocol("1.41.10.0"));
        Assert.Null(SteamEnvironment.PatchVersionToProtocol("1.42.0.10"));
    }

    [Fact]
    public void DeleteArchivedBuildSafe_Reports_Exclusive_Bytes_And_Preserves_Shared_ReadOnly()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2audit_del_{Guid.NewGuid():N}");
        var archRoot = Path.Combine(tmp, "archive");
        var dbPath = Path.Combine(tmp, "ledger.db");
        try
        {
            using var ledger = new MatchLedgerStore(dbPath);
            var pool = new CasPoolManager(archRoot, ledger);
            pool.EnsureDirectories();

            var anchorA = Path.Combine(pool.AnchorsDir, "build_a");
            var anchorB = Path.Combine(pool.AnchorsDir, "build_b");
            var exclPath = Path.Combine(anchorA, "game", "csgo", "exclusive.bin");
            var sharedA = Path.Combine(anchorA, "game", "csgo", "shared.bin");
            var sharedB = Path.Combine(anchorB, "game", "csgo", "shared.bin");
            Directory.CreateDirectory(Path.GetDirectoryName(exclPath)!);
            Directory.CreateDirectory(Path.GetDirectoryName(sharedB)!);

            File.WriteAllBytes(exclPath, new byte[4096]);
            File.WriteAllBytes(sharedA, new byte[8192]);
            File.SetAttributes(sharedA, FileAttributes.ReadOnly);
            NativeMethods.CreateHardLinkOrThrow(sharedB, sharedA);

            var (deletedFiles, reclaimedBytes) = pool.DeleteArchivedBuildSafe(anchorA, liveCsgoDir: null);
            Assert.Equal(2, deletedFiles);
            Assert.Equal(4096, reclaimedBytes);
            Assert.True(File.Exists(sharedB));
            Assert.True((File.GetAttributes(sharedB) & FileAttributes.ReadOnly) != 0);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                var sharedB = Path.Combine(tmp, "archive", "anchors", "build_b", "game", "csgo", "shared.bin");
                if (File.Exists(sharedB))
                    File.SetAttributes(sharedB, FileAttributes.Normal);
            }
            catch { }
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void TryMigrateLegacySnapshot_Skips_InProgress_Snapshot()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2audit_mig_{Guid.NewGuid():N}");
        var csgo = Path.Combine(tmp, "game", "csgo");
        try
        {
            Directory.CreateDirectory(Path.Combine(tmp, "game", "bin", "win64"));
            Directory.CreateDirectory(Path.Combine(csgo, "cfg"));
            Directory.CreateDirectory(Path.Combine(csgo, "replays"));
            Directory.CreateDirectory(Path.Combine(csgo, "movie_ace_tmp"));
            File.WriteAllText(Path.Combine(tmp, "game", "bin", "win64", "cs2.exe"), "bin");
            File.WriteAllText(Path.Combine(csgo, "steam.inf"), "PatchVersion=1.42.0.2\n");
            File.WriteAllText(Path.Combine(csgo, "cfg", "user_keys_default.vcfg"), "keys");
            File.WriteAllText(Path.Combine(tmp, ".snapshot.inprogress"), DateTime.UtcNow.ToString("O"));

            Assert.False(CasPoolManager.TryMigrateLegacySnapshot(tmp, 14202));
            Assert.False(CasPoolManager.IsCompleteSnapshot(tmp, 14202));
        }
        finally
        {
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void TrySnapshotLiveCs2_Refuses_To_Quarantine_Different_Complete_Protocol()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2audit_proto_{Guid.NewGuid():N}");
        var steam = Path.Combine(tmp, "steam");
        var live = Path.Combine(steam, "steamapps", "common", "Counter-Strike Global Offensive", "game", "csgo");
        var arch = Path.Combine(tmp, "archive");
        try
        {
            Directory.CreateDirectory(Path.Combine(steam, "steamapps"));
            Directory.CreateDirectory(Path.Combine(live, "..", "bin", "win64"));
            Directory.CreateDirectory(Path.Combine(live, "cfg"));
            File.WriteAllText(Path.Combine(steam, "steamapps", "appmanifest_730.acf"), "\"AppState\" { \"StateFlags\" \"4\" }");
            File.WriteAllText(Path.Combine(live, "steam.inf"), "PatchVersion=1.41.4.1\n");
            File.WriteAllText(Path.Combine(live, "cfg", "user_keys_default.vcfg"), "keys");
            File.WriteAllText(Path.Combine(live, "..", "bin", "win64", "cs2.exe"), "bin");

            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "ledger.db"));
            var pool = new CasPoolManager(arch, ledger);
            Assert.True(pool.TrySnapshotLiveCs2(live, 14141, minFreeFraction: 0.01, customFolderName: "branch_rolling"));

            File.WriteAllText(Path.Combine(live, "steam.inf"), "PatchVersion=1.41.6.3\n");
            Assert.Throws<InvalidOperationException>(() =>
                pool.TrySnapshotLiveCs2(live, 14163, minFreeFraction: 0.01, customFolderName: "branch_rolling"));
            Assert.True(pool.HasCompleteSnapshot(14141, "branch_rolling"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try
            {
                var sharedB = Path.Combine(tmp, "archive", "anchors", "build_b", "game", "csgo", "shared.bin");
                if (File.Exists(sharedB))
                    File.SetAttributes(sharedB, FileAttributes.Normal);
            }
            catch { }
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public async Task TrimLosslessAsync_Rejects_Invalid_Ranges()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => DiscordCompressor.TrimLosslessAsync("ffmpeg", "a.mp4", double.NaN, 10));
        await Assert.ThrowsAsync<ArgumentException>(() => DiscordCompressor.TrimLosslessAsync("ffmpeg", "a.mp4", -1, 10));
        await Assert.ThrowsAsync<ArgumentException>(() => DiscordCompressor.TrimLosslessAsync("ffmpeg", "a.mp4", 10, 10.1));
    }
}
