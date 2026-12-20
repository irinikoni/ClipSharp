using System.Globalization;
using System.Text.Json;
using CS2Clipper.Core.Archive;
using CS2Clipper.Core.Config;
using CS2Clipper.Core.Data;
using CS2Clipper.Core.Demos;
using CS2Clipper.Core.Recording;
using Xunit;

namespace CS2Clipper.Core.Tests;

public class RegressionTests
{
    [Fact]
    public void MachineFacingFormatting_DoesNotUseCommaDecimalCulture()
    {
        var previous = CultureInfo.CurrentCulture;
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2culture_test_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        try
        {
            CultureInfo.CurrentCulture = new CultureInfo("de-DE");
            var settings = new AppSettings { FlashOpacity = 0.30, BlurAmount = 0.49 };
            var convars = ClipRecorderService.BuildConvarList(settings);
            Assert.Contains("r_spectator_flashbang_opacity 0.3", convars);
            Assert.DoesNotContain(convars, c => c.Contains("0,3", StringComparison.Ordinal));

            var cfg = Path.Combine(tmp, "blur.vdf");
            BlurConfigWriter.Write(cfg, settings, gpuEncode: false);
            var text = File.ReadAllText(cfg);
            Assert.Contains("blur amount: 0.49", text);
            Assert.DoesNotContain("blur amount: 0,49", text);

            var buildArgs = typeof(ClipRecorderService).GetMethod(
                "BuildFfmpegBaseArgs",
                System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!;
            var ffmpegArgs = (List<string>)buildArgs.Invoke(null,
                new object?[] { "raw.mp4", 4.0, new List<string>(), new List<string>() })!;
            Assert.Contains("3.500", ffmpegArgs);
            Assert.DoesNotContain("3,500", ffmpegArgs);
        }
        finally
        {
            CultureInfo.CurrentCulture = previous;
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    [Fact]
    public void SmartFileName_IncludesStableMatchIdentity()
    {
        var h = new HighlightItem
        {
            Map = "de_inferno",
            MapDisplay = "Inferno",
            Round = 6,
            Label = "2K",
            PlayerName = "eirini",
            Weapons = ["Scout"],
            MatchId = "match-a",
        };
        var other = new HighlightItem
        {
            Map = h.Map,
            MapDisplay = h.MapDisplay,
            Round = h.Round,
            Label = h.Label,
            PlayerName = h.PlayerName,
            Weapons = ["Scout"],
            MatchId = "match-b",
        };

        var first = ClipRecorderService.BuildSmartFileName(h, "live");
        var second = ClipRecorderService.BuildSmartFileName(other, "live");
        Assert.NotEqual(first, second);
        Assert.Equal(first, ClipRecorderService.BuildSmartFileName(h, "live"));
        Assert.Matches(@"^inferno_[0-9a-z]{4}_R6_2K_Scout_eirini\.mp4$", first);
    }

    [Fact]
    public void HighlightJson_UsesStringSteamIdsAndSnakeCaseKills_AndReadsLegacyNumbers()
    {
        const ulong sid = 76561198012345678UL;
        var highlight = new HighlightItem
        {
            Id = "h1",
            PlayerSteamId64 = sid,
            Kills =
            [
                new KillInfo(
                    Tick: 10,
                    TimeS: 1.25,
                    GapS: 0.5,
                    AttackerSlot: 0,
                    AttackerSteamId64: sid,
                    Attacker: "attacker",
                    VictimSlot: 1,
                    Victim: "victim",
                    Weapon: "AK-47",
                    Headshot: true,
                    ThruSmoke: false,
                    NoScope: false,
                    AttackerBlind: false,
                    Penetrated: 0,
                    AttackerInAir: false,
                    Tags: ["tag"]),
            ],
        };

        var json = JsonSerializer.Serialize(highlight, CoreJsonContext.Default.HighlightItem);
        Assert.Contains($"\"player_steamid64\":\"{sid}\"", json);
        Assert.Contains($"\"attacker_steamid64\":\"{sid}\"", json);
        Assert.Contains("\"gap_s\":0.5", json);
        Assert.Contains("\"victim\":\"victim\"", json);

        var roundTrip = JsonSerializer.Deserialize(json, CoreJsonContext.Default.HighlightItem);
        Assert.NotNull(roundTrip);
        Assert.Equal(sid, roundTrip!.PlayerSteamId64);
        Assert.Equal(sid, roundTrip.Kills[0].AttackerSteamId64);
        Assert.Equal("victim", roundTrip.Kills[0].Victim);

        var legacy = json.Replace($"\"player_steamid64\":\"{sid}\"", $"\"player_steamid64\":{sid}")
            .Replace($"\"attacker_steamid64\":\"{sid}\"", $"\"attacker_steamid64\":{sid}");
        var legacyRoundTrip = JsonSerializer.Deserialize(legacy, CoreJsonContext.Default.HighlightItem);
        Assert.NotNull(legacyRoundTrip);
        Assert.Equal(sid, legacyRoundTrip!.PlayerSteamId64);
        Assert.Equal(sid, legacyRoundTrip.Kills[0].AttackerSteamId64);
    }

    [Fact]
    public void SpecialScoreRule_RequiresAtLeastTwoKills()
    {
        var policy = new ValueGatePolicy { KeepMinKills = 3, KeepClutch1vX = 2, KeepMinScore = 60 };
        var oneK = new HighlightItem { KillsCount = 1, Score = 100, HasSmoke = true };
        var twoK = new HighlightItem { KillsCount = 2, Score = 60, HasSmoke = true };
        Assert.False(policy.Evaluate([oneK]).Keep);
        Assert.True(policy.Evaluate([twoK]).Keep);
    }

    [Fact]
    public void LiveSnapshotDiscovery_RequiresValidCompletionMarker_ButLegacyPacksRemainVisible()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2snapshot_test_{Guid.NewGuid():N}");
        var archive = Path.Combine(tmp, "archive");
        try
        {
            using var ledger = new MatchLedgerStore(Path.Combine(tmp, "matches.db"));
            var pool = new CasPoolManager(archive, ledger);
            pool.EnsureDirectories();

            var live = CreateStubBuild(archive, "live_14202");
            var legacyPack = CreateStubBuild(archive, "2026");
            Assert.DoesNotContain(pool.DiscoverArchivedBuilds(), b => b.Id == "live_14202");
            Assert.Contains(pool.DiscoverArchivedBuilds(), b => b.Id == "2026");
            Assert.False(CasPoolManager.IsCompleteSnapshot(live, 14202));

            File.WriteAllText(Path.Combine(live, "snapshot.complete"),
                "protocol=14202\ncompleted_utc=2026-01-01T00:00:00Z\n");
            Assert.True(CasPoolManager.IsCompleteSnapshot(live, 14202));
            Assert.False(CasPoolManager.IsCompleteSnapshot(live, 14201));
            Assert.Contains(pool.DiscoverArchivedBuilds(), b => b.Id == "live_14202");
            Assert.Contains(pool.DiscoverArchivedBuilds(), b => b.Id == "2026");
            Assert.True(Directory.Exists(legacyPack));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            if (Directory.Exists(tmp)) Directory.Delete(tmp, true);
        }
    }

    private static string CreateStubBuild(string archive, string id)
    {
        var root = Path.Combine(archive, "anchors", id);
        var csgo = Path.Combine(root, "game", "csgo");
        Directory.CreateDirectory(csgo);
        Directory.CreateDirectory(Path.Combine(root, "game", "bin", "win64"));
        File.WriteAllText(Path.Combine(root, "game", "bin", "win64", "cs2.exe"), "stub");
        File.WriteAllText(Path.Combine(csgo, "steam.inf"), "PatchVersion=1.42.0.2\nVersionDate=Jan 01 2026\n");
        return root;
    }
}
