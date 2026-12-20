using System.Buffers.Binary;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using CS2Clipper.Core.Archive;
using CS2Clipper.Core.Data;
using CS2Clipper.Core.Steam;
using CS2Clipper.Core.Win32;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class CosmeticOverlayAndStorageTests
{
    [Fact]
    public async Task VpkArchive_And_CosmeticOverlayBuilder_RoundTrip_Option3_And_Fallback()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2vpk_port_{Guid.NewGuid():N}");
        var liveDir = Path.Combine(tmp, "live");
        var targetDir = Path.Combine(tmp, "target");
        var outDir = Path.Combine(tmp, "overlay");
        try
        {
            var skinA = Encoding.UTF8.GetBytes("PAINTKIT_A_SAME_BYTES_ACROSS_BUILDS");
            var skinBOld = Encoding.UTF8.GetBytes("PAINTKIT_B_OLD_VERSION");
            var skinBNew = Encoding.UTF8.GetBytes("PAINTKIT_B_NEW_VERSION");

            var liveVpkPath = VpkArchive.WriteOverrideVpk(liveDir, "pak01",
            [
                ("items/assets/paintkits/skin_a.vtex_c", skinA),
                ("items/assets/paintkits/skin_b.vtex_c", skinBNew),
            ]);
            var targetVpkPath = VpkArchive.WriteOverrideVpk(targetDir, "pak01",
            [
                ("items/assets/paintkits/skin_a.vtex_c", skinA),
                ("items/assets/paintkits/skin_b.vtex_c", skinBOld),
            ]);

            var liveVpk = VpkArchive.ReadDirectory(liveVpkPath);
            var targetVpk = VpkArchive.ReadDirectory(targetVpkPath);

            var est = CosmeticOverlayBuilder.EstimateCosmeticReuse(targetVpk, liveVpk);
            Assert.Equal(2, est.Total);
            Assert.Equal(1, est.ReusableFromLive);
            Assert.Equal(1, est.NeedFallback);

            var result = await CosmeticOverlayBuilder.BuildAsync(
                targetVpk, liveVpk,
                ["items/assets/paintkits/skin_a.vtex_c", "items/assets/paintkits/skin_b.vtex_c"],
                outDir,
                prefix: "pak02",
                chunkFallbackFetcher: (entry, _) => Task.FromResult<byte[]?>(entry.FullPath.EndsWith("skin_b.vtex_c") ? skinBOld : null));

            Assert.NotNull(result.OverrideDirVpkPath);
            Assert.Equal(1, result.SlicedFromLiveCount);
            Assert.Equal(1, result.FetchedFromCdnCount);
            Assert.Empty(result.UnresolvedEntries);

            var packed = VpkArchive.ReadDirectory(result.OverrideDirVpkPath!);
            Assert.Equal(skinA, VpkArchive.ReadEntryBytes(packed, packed.Entries["items/assets/paintkits/skin_a.vtex_c"]));
            Assert.Equal(skinBOld, VpkArchive.ReadEntryBytes(packed, packed.Entries["items/assets/paintkits/skin_b.vtex_c"]));
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public void SteamChunkRangeFetcher_Intersects_Decrypts_And_Rejects_Corrupt_VZip()
    {
        var chunks = new List<ManifestChunkData>
        {
            new(new byte[20], 0, 0, 1000, 500),
            new(new byte[20], 0, 1000, 1000, 500),
            new(new byte[20], 0, 2000, 1000, 500),
        };
        var slices = SteamChunkRangeFetcher.ComputeOverlappingChunks(chunks, 800, 1400);
        Assert.Equal(3, slices.Count);
        Assert.Equal((800, 200, 0), (slices[0].SkipInChunk, slices[0].TakeFromChunk, slices[0].DestOffset));
        Assert.Equal((0, 1000, 200), (slices[1].SkipInChunk, slices[1].TakeFromChunk, slices[1].DestOffset));
        Assert.Equal((0, 200, 1200), (slices[2].SkipInChunk, slices[2].TakeFromChunk, slices[2].DestOffset));

        var key = RandomNumberGenerator.GetBytes(32);
        var plain = Encoding.UTF8.GetBytes("Steam depot 1MB chunk payload verification!");
        var enc = SteamChunkRangeFetcher.EncryptSteamChunk(plain, key);
        Assert.Equal(plain, SteamChunkRangeFetcher.DecryptSteamChunk(enc, key));

        using var zms = new MemoryStream();
        using (var za = new ZipArchive(zms, ZipArchiveMode.Create, leaveOpen: true))
        {
            using var es = za.CreateEntry("chunk").Open();
            es.Write(plain);
        }
        Assert.Equal(plain, SteamChunkRangeFetcher.DecompressSteamChunk(zms.ToArray(), (uint)plain.Length));

        var badVzip = new byte[24];
        badVzip[0] = (byte)'V'; badVzip[1] = (byte)'Z'; badVzip[2] = (byte)'a';
        badVzip[^2] = (byte)'z'; badVzip[^1] = (byte)'v';
        BinaryPrimitives.WriteUInt32LittleEndian(badVzip.AsSpan(badVzip.Length - 6, 4), 1024u * 1024u * 1024u);
        Assert.Throws<InvalidDataException>(() => SteamChunkRangeFetcher.DecompressSteamChunk(badVzip, 1024));
    }

    [Fact]
    public void CasPoolManager_BloatExclusions_Preserve_CsgoLv_And_ImportScripts()
    {
        Assert.True(CasPoolManager.IsNonRuntimeBloatPath("game/csgo_community_addons/12345/map.vpk"));
        Assert.True(CasPoolManager.IsNonRuntimeBloatPath("game/csgo/maps/prefabs/de_inferno/foo.vpk"));
        Assert.True(CasPoolManager.IsNonRuntimeBloatPath("game/csgo/panorama/videos/intro.webm"));
        Assert.True(CasPoolManager.IsNonRuntimeBloatPath("game/csgo/_iconcache/icon.png"));
        Assert.False(CasPoolManager.IsNonRuntimeBloatPath("game/csgo_lv/pak01_dir.vpk"));
        Assert.False(CasPoolManager.IsNonRuntimeBloatPath("game/csgo/import_scripts/utils/__init__.py"));
    }

    [Fact]
    public void CasPoolManager_PruneUnusedMaps_Keeps_Needed_And_Vanity_Refuses_Live()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2map_port_{Guid.NewGuid():N}");
        var archRoot = Path.Combine(tmp, "archive");
        var archCsgo = Path.Combine(archRoot, "anchors", "live_14202", "game", "csgo");
        var mapsDir = Path.Combine(archCsgo, "maps");
        var liveCsgo = Path.Combine(tmp, "steamapps", "common", "Counter-Strike Global Offensive", "game", "csgo");
        Directory.CreateDirectory(mapsDir);
        Directory.CreateDirectory(Path.Combine(archRoot, "anchors", "live_14202", "game", "bin", "win64"));
        Directory.CreateDirectory(liveCsgo);
        try
        {
            File.WriteAllText(Path.Combine(mapsDir, "de_inferno.vpk"), "inferno");
            File.WriteAllText(Path.Combine(mapsDir, "de_train.vpk"), "train_unused");
            File.WriteAllText(Path.Combine(mapsDir, "de_mirage_vanity.vpk"), "vanity");

            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(archRoot, ledger);
            pool.EnsureDirectories();

            Assert.Throws<InvalidOperationException>(() => pool.PruneUnusedMaps(liveCsgo, ["de_inferno"], liveCsgo));
            var (deleted, reclaimed) = pool.PruneUnusedMaps(archCsgo, ["de_inferno"], liveCsgo);
            Assert.Equal(1, deleted);
            Assert.True(reclaimed > 0);
            Assert.True(File.Exists(Path.Combine(mapsDir, "de_inferno.vpk")));
            Assert.True(File.Exists(Path.Combine(mapsDir, "de_mirage_vanity.vpk")));
            Assert.False(File.Exists(Path.Combine(mapsDir, "de_train.vpk")));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public void GameInfoOverlayGuard_Hardlinks_Restores_And_Refuses_Live()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2ovl_port_{Guid.NewGuid():N}");
        var archCsgo = Path.Combine(tmp, "archive", "game", "csgo");
        var srcDir = Path.Combine(tmp, "src");
        var bakDir = Path.Combine(tmp, "bak");
        var liveCsgo = Path.Combine(tmp, "steamapps", "common", "Counter-Strike Global Offensive", "game", "csgo");
        Directory.CreateDirectory(archCsgo);
        Directory.CreateDirectory(liveCsgo);
        try
        {
            var original = "FileSystem\r\n{\r\n\tSearchPaths\r\n\t{\r\n\t\tGame\tcsgo\r\n\t}\r\n}\r\n";
            var giPath = Path.Combine(archCsgo, "gameinfo.gi");
            File.WriteAllText(giPath, original);
            var ovlVpk = VpkArchive.WriteOverrideVpk(srcDir, "pak02", [("items/assets/paintkits/t.vtex_c", [9, 8, 7])]);
            var srcShard = Path.Combine(srcDir, "pak02_000.vpk");

            using (var guard = new GameInfoOverlayGuard(archCsgo, bakDir))
            {
                Assert.True(guard.TryMountOverlay(ovlVpk));
                Assert.Equal(2u, NativeMethods.GetHardLinkCount(srcShard));
            }
            Assert.Equal(original, File.ReadAllText(giPath));
            Assert.Equal(1u, NativeMethods.GetHardLinkCount(srcShard));

            using var liveGuard = new GameInfoOverlayGuard(liveCsgo, bakDir);
            Assert.Throws<InvalidOperationException>(() => liveGuard.TryMountOverlay(ovlVpk));
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public void SteamManifestClient_Parses_Envelope_And_Live_Pak01_If_Present()
    {
        var innerPayload = new byte[] { 0x0A, 0x02, 0x08, 0x01 };
        using var ms = new MemoryStream();
        using var bw = new BinaryWriter(ms);
        bw.Write(SteamManifestClient.PayloadMagic);
        bw.Write((uint)innerPayload.Length);
        bw.Write(innerPayload);
        bw.Write(SteamManifestClient.EndOfManifestMagic);
        var (payload, _) = SteamManifestClient.ParseManifestEnvelope(ms.ToArray());
        Assert.Equal(innerPayload, payload);

        var csgo = SteamEnvironment.FindCsgoDir(SteamEnvironment.FindSteamPath());
        var vpkPath = string.IsNullOrEmpty(csgo) ? null : Path.Combine(csgo, "pak01_dir.vpk");
        if (vpkPath == null || !File.Exists(vpkPath)) return;
        var vpk = VpkArchive.ReadDirectory(vpkPath);
        var ig = ItemsGameIndex.LoadFromVpk(vpk);
        Assert.True(ig.PaintKits.Count > 500);
    }

    [Fact]
    public void DemoAnalyzer_Suggests_Variants_For_Clutch_Ace_AllHs_And_FastMultiKills()
    {
        const double tr = 64.0;
        const ulong sid = 76561198000000001UL;
        var kills = new List<Demos.KillInfo>
        {
            new(1000, 1000 / tr, 0, 0, sid, "eirini", 1, "b1", "ak47", true, false, false, false, 0, false, ["HS"]),
            new(1150, 1150 / tr, 2.3, 0, sid, "eirini", 2, "b2", "ak47", true, false, false, false, 0, false, ["HS"]),
            new(1450, 1450 / tr, 4.7, 0, sid, "eirini", 3, "b3", "ak47", true, false, false, false, 0, false, ["HS"]),
        }; // 3/3 HS, 7.0s span
        var match = new Demos.ParsedMatch(
            "test.dem", "m1", "de_inferno", "Inferno", tr, 5000, 78, 14202, 0, "2026-12-19 00:00",
            [new Demos.PlayerInfo(0, 1, "eirini", sid, 1, false)],
            [new Demos.ParsedRound(1, 0, 0, 4000, 2, kills, new() { [sid] = 3 }, new() { [sid] = true })]);

        var hl = Demos.DemoAnalyzer.ExtractHighlights(match, [sid], minKills: 3).Single();
        Assert.Contains("live", hl.SuggestedVariants);
        Assert.Contains("xray", hl.SuggestedVariants);      // 1v3 clutch win
        Assert.Contains("fragmovie", hl.SuggestedVariants); // 3/3 all-HS
        Assert.Contains("cinematic", hl.SuggestedVariants); // 1v3 clutch win
        Assert.Contains("slowmo", hl.SuggestedVariants);    // 3K within 8.5s
    }
}
