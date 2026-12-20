using CS2Clipper.Core.Archive;
using CS2Clipper.Core.Config;
using CS2Clipper.Core.Data;
using CS2Clipper.Core.Demos;
using CS2Clipper.Core.Recording;
using CS2Clipper.Core.Steam;
using CS2Clipper.Core.Win32;
using System.Text.Json;
using Xunit;

namespace CS2Clipper.Core.Tests;

public class CoreUnitTests
{
    [Fact]
    public void ShareCodeCodec_RoundTrips_Correctly()
    {
        ulong matchId = 3682914059123456789UL;
        ulong outcomeId = 987654321012345678UL;
        uint token = 42123;

        var code = ShareCodeCodec.Encode(matchId, outcomeId, token);
        Assert.StartsWith("CSGO-", code);

        var decoded = ShareCodeCodec.Decode(code);
        Assert.Equal(matchId, decoded.MatchId);
        Assert.Equal(outcomeId, decoded.OutcomeId);
        Assert.Equal(token, decoded.Token);
    }

    [Theory]
    [InlineData("CSGO-GADqf-jjyJ8-cSP2r-smZRo-TO2xK", 3230642215713767580UL, 3230647599455273103UL, 55788u)]
    [InlineData("CSGO-L9spZ-ihuov-cyhtE-kxbqa-FkBAA", 3400360672356205056UL, 3400367402569957763UL, 9725u)]
    [InlineData("CSGO-bPQEz-PrYTq-u5w8E-ZbUy7-ZeQ3A", 3325408798641750542UL, 3325410334092558852UL, 240u)]
    public void ShareCodeCodec_Matches_Public_Reference_Vectors(string code, ulong matchId, ulong outcomeId, uint token)
    {
        var decoded = ShareCodeCodec.Decode(code);
        Assert.Equal(matchId, decoded.MatchId);
        Assert.Equal(outcomeId, decoded.OutcomeId);
        Assert.Equal(token, decoded.Token);
        Assert.Equal(code, ShareCodeCodec.Encode(matchId, outcomeId, token));
    }

    [Fact]
    public void DemoIdentity_Matches_Csdm_Truncated_Outcome_And_Padded_FileName()
    {
        const ulong matchId = 3230642215713767580UL;
        const ulong outcomeId = 3230647599455273103UL;
        const uint token = 55788;

        Assert.Equal("003230642215713767580_0000000143_55788", DemoAnalyzer.CreateMatchId(matchId, outcomeId, token));
        Assert.Equal("match730_003230642215713767580_0000000143_55788.dem", DemoAnalyzer.CreateDemoFileName(matchId, outcomeId, token));
        Assert.Equal("003230642215713767580_0000000143_55788",
            DemoAnalyzer.ExtractMatchId(DemoAnalyzer.CreateDemoFileName(matchId, outcomeId, token)));
    }

    [Fact]
    public void ValueGatePolicy_Leanest_Rules()
    {
        var policy = new ValueGatePolicy { KeepMinKills = 3, KeepClutch1vX = 2, KeepMinScore = 60 };

        // Plain 2K -> Discard
        var plain2k = new HighlightItem { KillsCount = 2, Score = 45 };
        Assert.False(policy.Evaluate([plain2k]).Keep);

        // 1v2 clutch win on 2K -> Keep
        var clutch2k = new HighlightItem { KillsCount = 2, Clutch1vX = 2, ClutchWon = true, Score = 70 };
        Assert.True(policy.Evaluate([clutch2k]).Keep);

        // Special smoke/wall 2K with score >= 60 -> Keep
        var special2k = new HighlightItem { KillsCount = 2, HasSmoke = true, Score = 62 };
        Assert.True(policy.Evaluate([special2k]).Keep);

        // 3K -> Keep
        var normal3k = new HighlightItem { KillsCount = 3, Score = 60 };
        Assert.True(policy.Evaluate([normal3k]).Keep);
    }

    [Fact]
    public void PatchVersionToProtocol_Parses_Standard_CS2_Format()
    {
        Assert.Equal(14202, SteamEnvironment.PatchVersionToProtocol("1.42.0.2"));
        Assert.Equal(14141, SteamEnvironment.PatchVersionToProtocol("1.41.4.1"));
        Assert.Null(SteamEnvironment.PatchVersionToProtocol("invalid"));
    }

    [Fact]
    public void DetectSteamAccounts_ReadsLoginNamesForDepotTokenReuse()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2accounts_{Guid.NewGuid():N}");
        var config = Path.Combine(tmp, "config");
        Directory.CreateDirectory(config);
        try
        {
            File.WriteAllText(Path.Combine(config, "loginusers.vdf"), """
                "users"
                {
                  "76561197960265729"
                  {
                    "AccountName" "first"
                    "PersonaName" "First"
                    "MostRecent" "0"
                    "Timestamp" "20"
                  }
                  "76561197960265730"
                  {
                    "AccountName" "second"
                    "PersonaName" "Second"
                    "MostRecent" "1"
                    "Timestamp" "10"
                  }
                }
                """);

            var accounts = SteamEnvironment.DetectSteamAccounts(tmp);

            Assert.Equal(2, accounts.Count);
            Assert.Equal("second", accounts[0].AccountName);
            Assert.Equal("first", accounts[1].AccountName);
            Assert.Equal(["Second", "First"], accounts.Select(a => a.PersonaName).ToArray());
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, recursive: true);
        }
    }

    [Fact]
    public void SafeConfigGuard_Restores_Content_And_ReadOnly_Flag()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2cfg_test_{Guid.NewGuid():N}");
        var cfgDir = Path.Combine(tmp, "cfg");
        var bakDir = Path.Combine(tmp, "bak");
        Directory.CreateDirectory(cfgDir);

        try
        {
            var vid = Path.Combine(cfgDir, "cs2_video.txt");
            var original = "\"video.cfg\"\n{\n\t\"setting.defaultres\"\t\t\"1920\"\n\t\"setting.msaa_samples\"\t\t\"2\"\n}\n";
            File.WriteAllText(vid, original);
            File.SetAttributes(vid, File.GetAttributes(vid) | FileAttributes.ReadOnly);

            using (var guard = new SafeConfigGuard(cfgDir, bakDir))
            {
                guard.ApplyVideoOverrides(1280, 1024, "max-ultra");
                Assert.Contains("1280", File.ReadAllText(vid));
            }

            Assert.Equal(original, File.ReadAllText(vid));
            Assert.True((File.GetAttributes(vid) & FileAttributes.ReadOnly) != 0);
        }
        finally
        {
            foreach (var fp in Directory.EnumerateFiles(tmp, "*", SearchOption.AllDirectories))
                SafeConfigGuard.ClearReadOnly(fp);
            Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public void CasPoolManager_Hardlinks_And_GC_Reclaims_Orphans()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2cas_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        var dbPath = Path.Combine(tmp, "matches.db");

        try
        {
            using (var ledger = new MatchLedgerStore(dbPath))
            {
                var pool = new CasPoolManager(Path.Combine(tmp, "archive"), ledger);
                pool.EnsureDirectories();

                // Build the pool blob directly; the removed downloader's writer API is not
                // needed to verify the live hardlink + garbage-collection behavior.
                var poolFile = Path.Combine(pool.PoolDir, "aa", new string('a', 40));
                Directory.CreateDirectory(Path.GetDirectoryName(poolFile)!);
                File.WriteAllText(poolFile, "hello cs2 cas pool");
                File.SetAttributes(poolFile, File.GetAttributes(poolFile) | FileAttributes.ReadOnly);

                var tree = Path.Combine(pool.AnchorsDir, "2026");
                pool.LinkIntoTree(tree, "game/csgo/sample.bin", poolFile);
                Assert.Equal(2u, NativeMethods.GetHardLinkCount(poolFile));

                // Remove the hardlink tree -> nlink drops to 1 -> GC deletes the pool blob.
                foreach (var fp in Directory.EnumerateFiles(tree, "*", SearchOption.AllDirectories))
                    SafeConfigGuard.ClearReadOnly(fp);
                Directory.Delete(tree, recursive: true);
                var (deleted, _) = pool.GarbageCollectPool();
                Assert.Equal(1, deleted);
                Assert.False(File.Exists(poolFile));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var fp in Directory.EnumerateFiles(tmp, "*", SearchOption.AllDirectories))
                SafeConfigGuard.ClearReadOnly(fp);
            Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public async Task DemoAnalyzer_Reads_Real_Local_Demo_If_Present()
    {
        var steamPath = SteamEnvironment.FindSteamPath();
        var csgo = SteamEnvironment.FindCsgoDir(steamPath);
        var replays = SteamEnvironment.ListLocalReplays(csgo, 1);
        if (replays.Count == 0) return;

        var analyzer = new DemoAnalyzer();
        var match = await analyzer.ParseAsync(replays[0]);
        Assert.False(string.IsNullOrWhiteSpace(match.MapName));
        Assert.True(match.Players.Count > 0);
        Assert.True(match.Rounds.Count > 0);
        Assert.True(match.NetworkProtocol.HasValue);
    }

    [Fact]
    public void RenderRequestItem_Deserializes_From_Js_SnakeCase_Payload()
    {
        var json = """
        [
          {
            "highlight": { "id": "abc_r6_1", "demo_path": "F:\\test.dem", "map": "de_inferno", "round": 6, "start_tick": 100, "end_tick": 500 },
            "variants": ["live", "slowmo"]
          }
        ]
        """;
        var opts = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower };
        var items = JsonSerializer.Deserialize<List<RenderRequestItem>>(json, opts);
        Assert.NotNull(items);
        Assert.Single(items!);
        Assert.Equal("F:\\test.dem", items![0].Highlight.DemoPath);
        Assert.Equal(6, items[0].Highlight.Round);
        Assert.Equal(["live", "slowmo"], items[0].Variants);
    }

    [Fact]
    public void SettingsStore_MergeJson_Preserves_Omitted_Fields()
    {
        var current = new AppSettings
        {
            ShowBuildInfo = true,
            TeamHudColor = true,
            BlurOutputFps = 120,
            BlueprintRemoteBaseUrl = "https://example.com/bp",
            Fps = 120,
        };
        using var doc = JsonDocument.Parse("""{"fps": 240, "xray": true}""");
        var merged = SettingsStore.MergeJson(current, doc.RootElement);

        Assert.Equal(240, merged.Fps);
        Assert.True(merged.Xray);
        Assert.True(merged.ShowBuildInfo);
        Assert.True(merged.TeamHudColor);
        Assert.Equal(120, merged.BlurOutputFps);
        Assert.Equal("https://example.com/bp", merged.BlueprintRemoteBaseUrl);
    }

    [Fact]
    public void ComputeSmartBounds_TrimsQuietHold_And_ExpandsOnActiveFight()
    {
        const double tr = 64.0;
        const ulong sid = 76561198000000001UL;
        var kills = new List<KillInfo>
        {
            new(Tick: 1000, TimeS: 1000 / tr, GapS: 0, AttackerSlot: 0, AttackerSteamId64: sid, Attacker: "eirini",
                VictimSlot: 1, Victim: "bot1", Weapon: "ssg08", Headshot: true, ThruSmoke: false, NoScope: false,
                AttackerBlind: false, Penetrated: 0, AttackerInAir: false, Tags: [])
        };

        // Quiet hold (no surrounding actions) -> tight ~2.2s lead, ~2.0s tail
        var (qStart, qEnd, qSegs, qCut) = DemoAnalyzer.ComputeSmartBounds(
            kills, [], sid, floorTick: 0, roundEndTick: 5000, tickRate: tr,
            maxLeadSec: 6.5, maxTailSec: 5.0, smartTrim: true, autoCutDeadTime: true);
        Assert.False(qCut);
        Assert.Single(qSegs);
        Assert.InRange((1000 - qStart) / tr, 2.0, 2.5);
        Assert.InRange((qEnd - 1000) / tr, 1.8, 2.2);

        // Active fight before & after kill -> expands lead/tail beyond quiet minimum
        var actions = new List<ActionTick>
        {
            new(Tick: 800, Weight: 3, PlayerSteamId64: sid),
            new(Tick: 670, Weight: 3, PlayerSteamId64: sid),
            new(Tick: 1180, Weight: 3, PlayerSteamId64: sid),
            new(Tick: 1260, Weight: 3, PlayerSteamId64: sid),
        };
        var (aStart, aEnd, _, _) = DemoAnalyzer.ComputeSmartBounds(
            kills, actions, sid, floorTick: 0, roundEndTick: 5000, tickRate: tr,
            maxLeadSec: 6.5, maxTailSec: 5.0, smartTrim: true, autoCutDeadTime: true);
        Assert.True(aStart < qStart, $"Expected active lead ({aStart}) to start earlier than quiet ({qStart}).");
        Assert.True(aEnd > qEnd, $"Expected active tail ({aEnd}) to end later than quiet ({qEnd}).");
    }

    [Fact]
    public void ComputeSmartBounds_Splits_Long_DeadGap_Into_Segments()
    {
        const double tr = 64.0;
        const ulong sid = 76561198000000001UL;
        var kills = new List<KillInfo>
        {
            new(Tick: 1000, TimeS: 1000 / tr, GapS: 0, AttackerSlot: 0, AttackerSteamId64: sid, Attacker: "eirini",
                VictimSlot: 1, Victim: "bot1", Weapon: "ak47", Headshot: true, ThruSmoke: false, NoScope: false,
                AttackerBlind: false, Penetrated: 0, AttackerInAir: false, Tags: []),
            new(Tick: 2800, TimeS: 2800 / tr, GapS: 28.1, AttackerSlot: 0, AttackerSteamId64: sid, Attacker: "eirini",
                VictimSlot: 2, Victim: "bot2", Weapon: "ak47", Headshot: false, ThruSmoke: false, NoScope: false,
                AttackerBlind: false, Penetrated: 0, AttackerInAir: false, Tags: []),
        }; // 1800 / 64 = 28.125s gap (>18s threshold)

        var (_, _, segs, hasCut) = DemoAnalyzer.ComputeSmartBounds(
            kills, [], sid, floorTick: 0, roundEndTick: 5000, tickRate: tr,
            maxLeadSec: 6.5, maxTailSec: 5.0, smartTrim: true, autoCutDeadTime: true);
        Assert.True(hasCut);
        Assert.Equal(2, segs.Count);
        Assert.True(segs[0].EndTick < segs[1].StartTick);

        var (_, _, singleSeg, noCut) = DemoAnalyzer.ComputeSmartBounds(
            kills, [], sid, floorTick: 0, roundEndTick: 5000, tickRate: tr,
            maxLeadSec: 6.5, maxTailSec: 5.0, smartTrim: true, autoCutDeadTime: false);
        Assert.False(noCut);
        Assert.Single(singleSeg);
    }

    [Fact]
    public void BuildSmartFileName_Formats_Expected_Readable_Names()
    {
        var h = new HighlightItem
        {
            Map = "de_inferno",
            MapDisplay = "Inferno",
            Round = 6,
            Label = "2K",
            PlayerName = "eirini",
            Weapons = ["Scout"],
            Clutch1vX = 2,
            ClutchWon = true,
            HasDeadTimeCut = true,
        };

        Assert.Equal("inferno_R6_2K_1v2_Scout_eirini_tight.mp4", ClipRecorderService.BuildSmartFileName(h, "live"));
        Assert.Equal("inferno_R6_2K_1v2_Scout_eirini_tight_slowmo.mp4", ClipRecorderService.BuildSmartFileName(h, "slowmo"));
    }

    [Fact]
    public void SiblingPrefix_Matches_Built_Smart_FileNames()
    {
        var h = new HighlightItem
        {
            Map = "de_dust2",
            MapDisplay = "Dust 2",
            Round = 12,
            Label = "ACE",
            PlayerName = "Player1!",
            Weapons = ["AK-47"],
            HasDeadTimeCut = false,
        };
        var live = ClipRecorderService.BuildSmartFileName(h, "live");
        Assert.Equal("dust_2_R12_ACE_AK-47_Player1.mp4", live);
        Assert.Equal("dust_2_R12_ACE_AK-47_Player1_xray.mp4", ClipRecorderService.BuildSmartFileName(h, "xray"));
    }

    [Fact]
    public void DetectCs2BetaBranches_Reads_Legacy_And_Sharded_AppInfo()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2vdf_test_{Guid.NewGuid():N}");
        try
        {
            // Legacy single-file appinfo.vdf
            var legacyDir = Path.Combine(tmp, "legacy", "appcache");
            Directory.CreateDirectory(legacyDir);
            File.WriteAllText(Path.Combine(legacyDir, "appinfo.vdf"),
                "Counter-Strike 2 2347770 Game version 1.41.4.1 (19-Apr-2026) Game version 1.40.8.8 (16-Jul-2025)");
            var legacy = SteamEnvironment.DetectCs2BetaBranches(Path.Combine(tmp, "legacy"));
            Assert.Contains(legacy, b => b.Name == "1.41.4.1" && b.Protocol == 14141 && b.Date == "19-Apr-2026");
            Assert.Contains(legacy, b => b.Name == "1.40.8.8" && b.Protocol == 14088 && b.Date == "16-Jul-2025");

            // 2026 sharded appcache\appinfo\appinfo_2e.vdf
            var shardedDir = Path.Combine(tmp, "sharded", "appcache", "appinfo");
            Directory.CreateDirectory(shardedDir);
            File.WriteAllText(Path.Combine(shardedDir, "appinfo_2e.vdf"),
                "Counter-Strike 2 Game version 1.41.8.1 (21-Sep-2026) 1.42.0.1");
            var sharded = SteamEnvironment.DetectCs2BetaBranches(Path.Combine(tmp, "sharded"));
            Assert.Contains(sharded, b => b.Name == "1.41.8.1" && b.Protocol == 14181 && b.Date == "21-Sep-2026");
            Assert.Contains(sharded, b => b.Name == "1.42.0.1" && b.Protocol == 14201);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public void ReadSteamAppState_Parses_BetaKey_And_Update_Progress()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2acf_test_{Guid.NewGuid():N}");
        var steamapps = Path.Combine(tmp, "steamapps");
        var csgo = Path.Combine(steamapps, "common", "Counter-Strike Global Offensive", "game", "csgo");
        Directory.CreateDirectory(csgo);
        try
        {
            File.WriteAllText(Path.Combine(csgo, "steam.inf"), "PatchVersion=1.41.4.1\nVersionDate=Apr 19 2026\n");
            File.WriteAllText(Path.Combine(steamapps, "appmanifest_730.acf"), """
                "AppState"
                {
                    "StateFlags" "1026"
                    "BetaKey" "1.41.4.1"
                    "BytesDownloaded" "250"
                    "BytesToDownload" "1000"
                }
                """);
            var st = SteamEnvironment.ReadSteamAppState(csgo, tmp);
            Assert.Equal("1.41.4.1", st.BetaKey);
            Assert.True(st.Updating);
            Assert.Equal(25.0, st.ProgressPct);
            Assert.Equal(14141, st.Protocol);

            // public/none normalizes to empty string
            File.WriteAllText(Path.Combine(steamapps, "appmanifest_730.acf"), """
                "AppState" { "StateFlags" "4" "BetaKey" "public" "BytesDownloaded" "0" "BytesToDownload" "0" }
                """);
            var live = SteamEnvironment.ReadSteamAppState(csgo, tmp);
            Assert.Equal("", live.BetaKey);
            Assert.False(live.Updating);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public void AspectRatioModeForRes_And_UserPreset_Overrides_Work()
    {
        Assert.Equal("0", SteamEnvironment.AspectRatioModeForRes(1280, 1024));
        Assert.Equal("0", SteamEnvironment.AspectRatioModeForRes(1440, 1080));
        Assert.Equal("2", SteamEnvironment.AspectRatioModeForRes(1920, 1200));
        Assert.Equal("1", SteamEnvironment.AspectRatioModeForRes(1920, 1080));

        var tmp = Path.Combine(Path.GetTempPath(), $"cs2asp_test_{Guid.NewGuid():N}");
        var cfgDir = Path.Combine(tmp, "cfg");
        var bakDir = Path.Combine(tmp, "bak");
        Directory.CreateDirectory(cfgDir);
        try
        {
            var vid = Path.Combine(cfgDir, "cs2_video.txt");
            File.WriteAllText(vid, "\"video.cfg\"\n{\n\t\"setting.defaultres\"\t\t\"1920\"\n\t\"setting.defaultresheight\"\t\t\"1080\"\n\t\"setting.aspectratiomode\"\t\t\"1\"\n\t\"setting.msaa_samples\"\t\t\"8\"\n}\n");
            using (var guard = new SafeConfigGuard(cfgDir, bakDir))
            {
                guard.ApplyVideoOverrides(1280, 1024, "user");
                var updated = File.ReadAllText(vid);
                Assert.Contains("\"setting.defaultres\"\t\t\"1280\"", updated);
                Assert.Contains("\"setting.aspectratiomode\"\t\t\"0\"", updated);
                Assert.Contains("\"setting.fullscreen\"\t\t\"0\"", updated);
                // Must NOT clobber user's MSAA setting under "user" preset
                Assert.Contains("\"setting.msaa_samples\"\t\t\"8\"", updated);
            }
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public void ProtocolRouter_IsProtocolCompatible_Respects_Checkpoints()
    {
        var branches = new List<Cs2BetaBranch>
        {
            new("1.41.8.1", 14181, "21-Sep-2026"),
            new("1.41.4.1", 14141, "19-Apr-2026"),
            new("1.40.8.8", 14088, "16-Jul-2025"),
        };

        Assert.True(ProtocolRouter.IsProtocolCompatible(14141, 14141, branches));
        Assert.False(ProtocolRouter.IsProtocolCompatible(14141, 14140, branches)); // build older than demo
        Assert.True(ProtocolRouter.IsProtocolCompatible(14138, 14141, branches)); // minor patch up to checkpoint
        Assert.False(ProtocolRouter.IsProtocolCompatible(14141, 14155, branches)); // crosses 1.41.4.1 checkpoint (even though delta < 25)
        Assert.False(ProtocolRouter.IsProtocolCompatible(14141, 14181, branches)); // crosses 1.41.8.1 checkpoint
        Assert.False(ProtocolRouter.IsProtocolCompatible(14141, 14202, branches)); // crosses 1.41.8.1 checkpoint
        Assert.False(ProtocolRouter.IsProtocolCompatible(14100, 14130, branches)); // >25 jump
    }

    [Fact]
    public void CasPoolManager_DeleteArchivedBuildSafe_Protects_Live_And_Invalid_Paths()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2del_test_{Guid.NewGuid():N}");
        var liveCsgo = Path.Combine(tmp, "steamapps", "common", "Counter-Strike Global Offensive", "game", "csgo");
        var archRoot = Path.Combine(tmp, "archive");
        var validBuild = Path.Combine(archRoot, "anchors", "branch_1.41.4.1");
        var outsideBuild = Path.Combine(tmp, "external_build");
        Directory.CreateDirectory(liveCsgo);
        Directory.CreateDirectory(Path.Combine(validBuild, "game", "bin", "win64"));
        Directory.CreateDirectory(Path.Combine(validBuild, "game", "csgo"));
        File.WriteAllText(Path.Combine(validBuild, "game", "bin", "win64", "cs2.exe"), "stub");
        Directory.CreateDirectory(outsideBuild);
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(archRoot, ledger);
            pool.EnsureDirectories();

            Assert.Throws<InvalidOperationException>(() => pool.DeleteArchivedBuildSafe(liveCsgo, liveCsgo));
            Assert.Throws<InvalidOperationException>(() => pool.DeleteArchivedBuildSafe(archRoot, liveCsgo));
            Assert.Throws<InvalidOperationException>(() => pool.DeleteArchivedBuildSafe(outsideBuild, liveCsgo));

            pool.DeleteArchivedBuildSafe(Path.Combine(validBuild, "game", "csgo"), liveCsgo);
            Assert.False(Directory.Exists(validBuild));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public async Task DemoTriageService_Extracts_Valid_Gz_And_Zip_Rejects_Bad()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2ext_test_{Guid.NewGuid():N}");
        var outDir = Path.Combine(tmp, "extracted");
        Directory.CreateDirectory(tmp);
        try
        {
            byte[] validDem = System.Text.Encoding.ASCII.GetBytes("PBDEMS2\0\0\0\0\0\0\0\0\0\0\0\0\0");

            // .dem.gz
            var gzPath = Path.Combine(tmp, "match.dem.gz");
            await using (var fs = File.Create(gzPath))
            await using (var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionLevel.Fastest))
                await gz.WriteAsync(validDem);
            var gzRes = await DemoTriageService.ExtractDemoIfCompressedAsync(gzPath, outDir);
            Assert.Single(gzRes);
            Assert.True(DemoTriageService.HasValidDemoHeader(gzRes[0]));

            // .zip
            var zipPath = Path.Combine(tmp, "bundle.zip");
            using (var za = System.IO.Compression.ZipFile.Open(zipPath, System.IO.Compression.ZipArchiveMode.Create))
            {
                var entry = za.CreateEntry("inner_match.dem");
                await using var es = entry.Open();
                await es.WriteAsync(validDem);
            }
            var zipRes = await DemoTriageService.ExtractDemoIfCompressedAsync(zipPath, outDir);
            Assert.Single(zipRes);
            Assert.True(DemoTriageService.HasValidDemoHeader(zipRes[0]));

            // Invalid payload
            var badGz = Path.Combine(tmp, "bad.dem.gz");
            await using (var fs = File.Create(badGz))
            await using (var gz = new System.IO.Compression.GZipStream(fs, System.IO.Compression.CompressionLevel.Fastest))
                await gz.WriteAsync("NOT_A_DEMO"u8.ToArray());
            await Assert.ThrowsAsync<InvalidDataException>(() => DemoTriageService.ExtractDemoIfCompressedAsync(badGz, outDir));
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public void SettingsStore_Reset_PreservePaths_Keeps_Machine_Paths()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2set_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            var store = new SettingsStore(Path.Combine(tmp, "settings.json"));
            var custom = new AppSettings
            {
                Fps = 240,
                Xray = true,
                OutputDir = @"D:\MyClips",
                CsgoDirOverride = @"F:\CustomCS2\game\csgo",
                ArchiveRoot = @"F:\MyArchive",
                ExtraArchivedBuilds = [@"F:\OldBuild\game\csgo"],
                ProxyUrl = "https://worker.example.com",
            };
            store.Save(custom);

            var reset = store.Reset(preservePaths: true);
            Assert.Equal(120, reset.Fps);
            Assert.False(reset.Xray);
            Assert.Equal(@"D:\MyClips", reset.OutputDir);
            Assert.Equal(@"F:\CustomCS2\game\csgo", reset.CsgoDirOverride);
            Assert.Equal(@"F:\MyArchive", reset.ArchiveRoot);
            Assert.Equal([@"F:\OldBuild\game\csgo"], reset.ExtraArchivedBuilds);
            Assert.Equal("https://worker.example.com", reset.ProxyUrl);
        }
        finally
        {
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public void QrSvgEncoder_Generates_Valid_Svg_DataUri()
    {
        var uri = QrSvgEncoder.EncodeToSvgDataUri("https://s.team/q/1/12345678901234567890");
        Assert.StartsWith("data:image/svg+xml;base64,", uri);
        var b64 = uri["data:image/svg+xml;base64,".Length..];
        var svg = System.Text.Encoding.UTF8.GetString(Convert.FromBase64String(b64));
        Assert.Contains("<svg", svg);
        Assert.Contains("<rect", svg);
        Assert.Contains("<path", svg);
    }

    [Fact]
    public void Cs2GcMessages_RoundTrip_Via_CodedStream()
    {
        var req = new CS2Clipper.Core.Steam.CMsgGCCStrike15_v2_MatchListRequestFullGameInfo
        {
            MatchId = 3682914059123456789UL,
            OutcomeId = 987654321012345678UL,
            Token = 42123,
        };
        var reqDec = CS2Clipper.Core.Steam.CMsgGCCStrike15_v2_MatchListRequestFullGameInfo.Decode(req.Encode());
        Assert.Equal(req.MatchId, reqDec.MatchId);
        Assert.Equal(req.OutcomeId, reqDec.OutcomeId);
        Assert.Equal(req.Token, reqDec.Token);

        var ml = new CS2Clipper.Core.Steam.CMsgGCCStrike15_v2_MatchList
        {
            AccountId = 77854445,
            ServerTime = 1797600000,
            Matches =
            [
                new CS2Clipper.Core.Steam.CDataGCCStrike15_v2_MatchInfo
                {
                    MatchId = req.MatchId,
                    MatchTime = 1797599000,
                    RoundStatsAll =
                    [
                        new CS2Clipper.Core.Steam.CMsgGCCStrike15_v2_MatchmakingServerRoundStats
                        {
                            ReservationId = 555,
                            Map = "http://replay1.valve.net/730/test.dem.bz2",
                            Round = 24,
                            MatchDuration = 2100,
                        }
                    ]
                }
            ]
        };
        var mlDec = CS2Clipper.Core.Steam.CMsgGCCStrike15_v2_MatchList.Decode(ml.Encode());
        Assert.Equal(77854445u, mlDec.AccountId);
        Assert.Single(mlDec.Matches);
        Assert.Equal("http://replay1.valve.net/730/test.dem.bz2", mlDec.Matches[0].RoundStatsAll[0].Map);
    }

    [Fact]
    public void SteamSessionManager_Parses_Jwt_SteamId64()
    {
        var hdr = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"alg\":\"EdDSA\"}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var pay = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("{\"sub\":\"76561198038120173\",\"iss\":\"steam\"}")).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        var sid = SteamSessionManager.ParseSteamIdFromJwt($"{hdr}.{pay}.sig");
        Assert.Equal(76561198038120173UL, sid);
    }

    [Fact]
    public void CoreJsonContext_RoundTrips_AppSettings_And_Highlights()
    {
        var s = new AppSettings { Fps = 240, SmartTrim = true, BackgroundCs2 = false };
        var sJson = JsonSerializer.Serialize(s, CoreJsonContext.Default.AppSettings);
        var sBack = JsonSerializer.Deserialize(sJson, CoreJsonContext.Default.AppSettings);
        Assert.NotNull(sBack);
        Assert.Equal(240, sBack!.Fps);
        Assert.True(sBack.SmartTrim);
        Assert.False(sBack.BackgroundCs2);

        var hl = new HighlightItem { Id = "h1", Map = "de_inferno", Round = 6, KillsCount = 4, Label = "4K", HasDeadTimeCut = true };
        var hlJson = JsonSerializer.Serialize(hl, CoreJsonContext.Default.HighlightItem);
        var hlBack = JsonSerializer.Deserialize(hlJson, CoreJsonContext.Default.HighlightItem);
        Assert.NotNull(hlBack);
        Assert.Equal("h1", hlBack!.Id);
        Assert.Equal(4, hlBack.KillsCount);
        Assert.True(hlBack.HasDeadTimeCut);
    }
}
