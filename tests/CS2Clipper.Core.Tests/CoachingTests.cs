using CS2Clipper.Core.Data;
using CS2Clipper.Core.Demos;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class CoachingTests
{
    [Fact]
    public void CoachingEngine_Diagnoses_WeakSpots_And_Workshop_Urls()
    {
        var matches = new List<PlayerMatchStats>();
        for (int i = 0; i < 6; i++)
        {
            matches.Add(new PlayerMatchStats
            {
                MatchId = $"m{i}",
                SteamId64 = 76561198000000001UL,
                PlayerName = "TestPlayer",
                Map = "de_mirage",
                MapDisplay = "Mirage",
                PlayedAtUtc = 1700000000 + i * 3600,
                RoundsPlayed = 24,
                RoundsWon = i % 2 == 0 ? 13 : 9,
                WonMatch = i % 2 == 0,
                Kills = 16,
                Deaths = 18,
                Assists = 4,
                Headshots = 5,
                TotalDamage = 1560,
                KastRounds = 15,
                OpeningWins = 1,
                OpeningLosses = 3,
                DeathsTraded = 2,
                TeamFlashes = 3,
                TeamFlashS = 4.5,
                UnusedUtilOnDeath = 28,
                ShotsFired = 180,
                ShotsHit = 32,
                HeadHits = 6,
                ChestHits = 16,
                StomachHits = 6,
                LimbHits = 4,
                RifleStrafeShots = 80,
                RifleProperStrafeShots = 44,
                StrafeEligibleShots = 120,
                ProperStrafeShots = 66,
                BurstShots = 90,
                BurstHits = 20,
                SprayShots = 90,
                SprayHits = 12,
                TtdMsSum = 640 * 10,
                TtdCount = 10,
                CrosshairErrDegSum = 14.2 * 10,
                CrosshairPitchErrDegSum = -3.8 * 10,
                CrosshairErrCount = 10,
                Weapons = [new WeaponCoachingStats { Weapon = "ak47", Shots = 120, Hits = 22, Kills = 11, Headshots = 4, SprayShots = 60, SprayHits = 8, StrafeEligibleShots = 80, ProperStrafeShots = 44 }],
            });
        }

        var report = CoachingEngine.BuildReport(matches);
        Assert.Equal(6, report.MatchCount);
        Assert.Equal(144, report.RoundsPlayed);
        Assert.Equal(6, report.Cards.Count);
        Assert.True(report.CounterStrafePct < 60.0);
        Assert.True(report.SprayAccPct < 15.0);
        Assert.Equal(640, report.AvgTtdMs);
        Assert.Equal(14.2, report.AvgCrosshairErrDeg);
        Assert.NotEmpty(report.WeakSpots);
        Assert.Contains(report.WeakSpots, w => w.Id == "counter_strafe");
        Assert.Contains(report.WeakSpots, w => w.Id == "crosshair_placement");
        Assert.All(report.WeakSpots.SelectMany(w => w.Drills), d =>
            Assert.StartsWith("https://steamcommunity.com/", d.Url, StringComparison.OrdinalIgnoreCase));
        Assert.Single(report.Maps);
        Assert.Equal("ak47", report.Weapons[0].Weapon);
    }

    [Fact]
    public void MatchLedgerStore_Persists_And_Queries_PlayerMatchStats()
    {
        var tmp = Path.Combine(Path.GetTempPath(), $"cs2coach_db_{Guid.NewGuid():N}.db");
        try
        {
            using var ledger = new MatchLedgerStore(tmp);
            var stats = new PlayerMatchStats
            {
                MatchId = "match_1",
                SteamId64 = 76561198000000099UL,
                PlayerName = "eirini",
                Map = "de_inferno",
                MapDisplay = "Inferno",
                PlayedAtUtc = 1790000000,
                RoundsPlayed = 22,
                RoundsWon = 13,
                WonMatch = true,
                Kills = 24,
                Deaths = 14,
                Headshots = 12,
                TotalDamage = 2100,
                KastRounds = 18,
                Rating = 1.38,
            };
            ledger.UpsertPlayerMatchStats([stats]);

            var players = ledger.ListCoachedPlayers();
            Assert.Single(players);
            Assert.Equal("eirini", players[0].Name);

            var rows = ledger.ListPlayerMatchStats(76561198000000099UL, "de_inferno");
            Assert.Single(rows);
            Assert.Equal(2100, rows[0].TotalDamage);
            Assert.Equal(1.38, rows[0].Rating);
            Assert.Empty(ledger.ListPlayerMatchStats(76561198000000099UL, "de_nuke"));
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { File.Delete(tmp); } catch { }
        }
    }

    [Fact]
    public async Task DemoAnalyzer_Populates_Real_Tier1_And_Tier2_Stats_When_Demo_Exists()
    {
        const string demoPath = @"F:\CS2Clipper_Archive\demos\14202\match730_003860067113142059054_0000000046_34681.dem";
        if (!File.Exists(demoPath)) return;

        var parsed = await new DemoAnalyzer().ParseAsync(demoPath);
        Assert.NotNull(parsed.PlayerStats);
        Assert.NotEmpty(parsed.PlayerStats);
        Assert.Contains(parsed.PlayerStats, p => p.ShotsFired > 0 && p.TotalDamage > 0 && p.RoundsPlayed > 0);
        Assert.Contains(parsed.PlayerStats, p => p.RifleStrafeShots > 0);
        Assert.Contains(parsed.PlayerStats, p => p.TtdCount > 0 || p.CrosshairErrCount > 0);
    }

    [Fact]
    public async Task DemoTriageService_Persists_Coaching_Stats_Before_Discarding_Demo()
    {
        const string sourceDemo = @"F:\CS2Clipper_Archive\demos\14202\match730_003860067113142059054_0000000046_34681.dem";
        if (!File.Exists(sourceDemo)) return;

        var tmp = Path.Combine(Path.GetTempPath(), $"cs2coach_triage_{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        var tempDem = Path.Combine(tmp, "discard_me.dem");
        var dbPath = Path.Combine(tmp, "matches.db");
        try
        {
            File.Copy(sourceDemo, tempDem, overwrite: true);
            using var ledger = new MatchLedgerStore(dbPath);
            var triage = new DemoTriageService(new DemoAnalyzer(), ledger, Path.Combine(tmp, "archive"));

            // Impossible value-gate thresholds force discard.
            var strictPolicy = new ValueGatePolicy { KeepMinKills = 99, KeepClutch1vX = 99, KeepMinScore = 9999 };
            var outcome = await triage.TriageAsync(
                matchId: "triage_discard_1",
                shareCode: null,
                source: "test",
                playedAtUtc: 1790001234,
                tempDemPath: tempDem,
                targetSteamIds: null,
                policy: strictPolicy);

            Assert.False(outcome.Kept);
            Assert.False(File.Exists(tempDem));
            var players = ledger.ListCoachedPlayers();
            Assert.NotEmpty(players);
            var saved = ledger.ListPlayerMatchStats(players[0].SteamId64, limit: 10);
            Assert.Single(saved);
            Assert.Equal("triage_discard_1", saved[0].MatchId);
            Assert.Equal(1790001234, saved[0].PlayedAtUtc);
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            try { Directory.Delete(tmp, true); } catch { }
        }
    }

    [Fact]
    public void BuildReport_PopulatesUtilityOpeningTrends_AndMergesSprayBuckets()
    {
        var m1 = new PlayerMatchStats
        {
            MatchId = "m_u1", SteamId64 = 1, Map = "de_mirage", MapDisplay = "Mirage", PlayedAtUtc = 1000,
            RoundsPlayed = 20, RoundsWon = 12, WonMatch = true,
            EnemyFlashS = 6.4, TeamFlashS = 1.2, HeDamage = 40, FireDamage = 35, UnusedUtilOnDeath = 5,
            OpeningWins = 3, OpeningLosses = 2,
            Weapons =
            [
                new WeaponCoachingStats
                {
                    Weapon = "ak47", Shots = 50, Hits = 10, Kills = 4,
                    SprayBuckets =
                    [
                        new SprayBulletStat { Bullet = 1, Samples = 10, Hits = 5, DPitchSum = 0, DYawSum = 0 },
                        new SprayBulletStat { Bullet = 5, Samples = 4, Hits = 1, DPitchSum = 12.0, DYawSum = -2.0 },
                    ],
                },
            ],
        };
        var m2 = new PlayerMatchStats
        {
            MatchId = "m_u2", SteamId64 = 1, Map = "de_inferno", MapDisplay = "Inferno", PlayedAtUtc = 2000,
            RoundsPlayed = 18, RoundsWon = 8, WonMatch = false,
            EnemyFlashS = 4.0, TeamFlashS = 0.0, HeDamage = 20, FireDamage = 0, UnusedUtilOnDeath = 3,
            OpeningWins = 1, OpeningLosses = 3,
            Weapons =
            [
                new WeaponCoachingStats
                {
                    Weapon = "ak47", Shots = 30, Hits = 6, Kills = 2,
                    SprayBuckets =
                    [
                        new SprayBulletStat { Bullet = 5, Samples = 6, Hits = 2, DPitchSum = 18.0, DYawSum = -3.0 },
                    ],
                },
            ],
        };

        var report = CoachingEngine.BuildReport([m1, m2]);
        Assert.Equal(2, report.Trends.Count);
        Assert.Equal(6.4, report.Trends[0].EnemyFlashS);
        Assert.Equal(1.2, report.Trends[0].TeamFlashS);
        Assert.Equal(75, report.Trends[0].UtilDmg);
        Assert.Equal(5, report.Trends[0].UnusedUtilOnDeath);
        Assert.Equal(3, report.Trends[0].OpeningWins);
        Assert.Equal(2, report.Trends[0].OpeningLosses);

        var ak = Assert.Single(report.Weapons, w => w.Weapon == "ak47");
        Assert.NotNull(ak.SprayPattern);
        var b5 = Assert.Single(ak.SprayPattern!, b => b.Bullet == 5);
        Assert.Equal(10, b5.Samples);
        Assert.Equal(3, b5.Hits);
        Assert.Equal(30.0, b5.HitPct);
        Assert.Equal(3.0, b5.AvgPullDownDeg);
        Assert.Equal(-0.5, b5.AvgHorizDeg);
    }

    [Theory]
    [InlineData("m4a1", "m4a1_silencer", true)]
    [InlineData("hkp2000", "usp_silencer", true)]
    [InlineData("mp7", "mp5sd", true)]
    [InlineData("deagle", "revolver", true)]
    [InlineData("ak47", "m4a1_silencer", false)]
    [InlineData("m4a1", "ak47", false)]
    public void AltWeaponAlias_MatchesExpectedSharedSlotPairs(string hurtWeapon, string firedWeapon, bool expected)
    {
        Assert.Equal(expected, CoachingTelemetryAccumulator.IsAltWeaponAlias(hurtWeapon, firedWeapon));
    }

    [Fact]
    public void BuildReport_AggregatesSidesEconClutchTradesPositioningUtilityAndHeatmaps()
    {
        var m = new PlayerMatchStats
        {
            MatchId = "leet1",
            SteamId64 = 76561198000000001UL,
            Map = "de_mirage",
            MapDisplay = "Mirage",
            PlayedAtUtc = 1796000000,
            RoundsPlayed = 20,
            RoundsWon = 12,
            WonMatch = true,
            Kills = 20,
            Deaths = 10,
            TotalDamage = 1800,
            KastRounds = 15,
            TradeKills = 4,
            DeathsTraded = 3,
            TradeTimeMsSum = 4000,
            TradeTimeCount = 4,
            DeathTradedMsSum = 6000,
            DeathTradedCount = 3,
            DeathTeammateDistSum = 65.0,
            DeathTeammateDistCount = 10,
            CrossfireDeaths = 2,
            FlashesThrown = 10,
            EnemiesFlashed = 12,
            FlashAssists = 3,
            EnemyFlashS = 18.0,
            SmokesThrown = 6,
            HesThrown = 4,
            MolotovsThrown = 3,
            HeDamage = 90,
            FireDamage = 60,
            UnusedUtilOnDeath = 5,
            UnusedUtilValueOnDeath = 1400,
            SideCt = new SideMatchStats { Rounds = 10, RoundsWon = 6, Kills = 11, Deaths = 4, Damage = 950, KastRounds = 8, OpeningWins = 2, OpeningLosses = 1 },
            SideT = new SideMatchStats { Rounds = 10, RoundsWon = 6, Kills = 9, Deaths = 6, Damage = 850, KastRounds = 7, OpeningWins = 1, OpeningLosses = 2 },
            EconEco = new EconBandStats { Kills = 4, Deaths = 1, Damage = 350 },
            EconFull = new EconBandStats { Kills = 16, Deaths = 9, Damage = 1450 },
            Clutch1v1 = new ClutchTierStats { Attempts = 2, Wins = 1 },
            Clutch1v2 = new ClutchTierStats { Attempts = 1, Wins = 1 },
            HeatPoints = [new MapHeatPoint(100, 200, "k", 3), new MapHeatPoint(-50, 80, "d", 2)],
            Weapons = [new WeaponCoachingStats { Weapon = "mag7", Shots = 3, Hits = 2, Kills = 1, Damage = 110 }],
        };

        var r = CoachingEngine.BuildReport([m]);
        Assert.NotNull(r.SideCt);
        Assert.Equal(60.0, r.SideCt!.WinPct);
        Assert.NotNull(r.SideT);
        Assert.Equal(85.0, r.SideT!.Adr);
        Assert.NotNull(r.EcoAdjustedRating);
        Assert.Equal(4, r.ClutchTiers!.Count);
        Assert.Equal(100.0, r.ClutchTiers.First(c => c.Tier == "1v2").WinPct);
        Assert.Equal(1000.0, r.TradeDetail!.AvgTradeMs);
        Assert.Equal(6.5, r.Positioning!.AvgMateDistM);
        Assert.Equal(20.0, r.Positioning.CrossfirePct);
        Assert.Equal(1.2, r.Utility!.EnemiesPerFlash);
        Assert.Equal(1400, r.Utility.UnusedUtilValue);
        Assert.Equal(2, r.HeatmapPoints!.Count);
        Assert.Contains(r.Weapons, w => w.Weapon == "mag7");
    }

    [Fact]
    public void BuildReport_AggregatesDisciplineAndSessionFatigue()
    {
        var m1 = new PlayerMatchStats
        {
            MatchId = "s1", SteamId64 = 1UL, Map = "de_mirage", PlayedAtUtc = 1796000000,
            RoundsPlayed = 20, Kills = 20, Deaths = 10, TotalDamage = 1900, Rating = 1.20,
            Discipline = new DisciplineStats
            {
                GreedyRepeeks = 2, SwungAfterKill = 1, BadReloadDeaths = 1,
                CaughtUtilDeaths = 1, CaughtKnifeDeaths = 1, CaughtC4Deaths = 0,
                EarlyCrouchShots = 6, EarlyRifleShots = 20, Bullet1HitLost = 3,
                ManUpDeaths = 2, PostPlantTDeaths = 1, Saves = 1,
                SelfFlashes = 2, SelfBlindDeaths = 1,
                H1Rounds = 12, H1Damage = 1200, H1Kills = 12, H1Deaths = 5,
                H2Rounds = 8, H2Damage = 700, H2Kills = 8, H2Deaths = 5,
            },
        };
        var m2 = new PlayerMatchStats
        {
            MatchId = "s2", SteamId64 = 1UL, Map = "de_dust2", PlayedAtUtc = 1796003000,
            RoundsPlayed = 20, Kills = 14, Deaths = 14, TotalDamage = 1400, Rating = 0.90,
            Discipline = new DisciplineStats { GreedyRepeeks = 1, BadReloadDeaths = 2 },
        };

        var r = CoachingEngine.BuildReport([m1, m2]);
        Assert.NotNull(r.Discipline);
        Assert.Equal(3, r.Discipline!.GreedyRepeeks);
        Assert.Equal(1, r.Discipline.SwungAfterKill);
        Assert.Equal(3, r.Discipline.BadReloadDeaths);
        Assert.Equal(30.0, r.Discipline.EarlyCrouchPct);
        Assert.Equal(100.0, r.Discipline.H1Adr);
        Assert.Equal(87.5, r.Discipline.H2Adr);
        Assert.Equal(2, r.Discipline.Fatigue.Count);
        Assert.Equal("Game 1", r.Discipline.Fatigue[0].GameNum);
        Assert.Equal(1.20, r.Discipline.Fatigue[0].AvgRating);
        Assert.Equal("Game 2", r.Discipline.Fatigue[1].GameNum);
        Assert.Equal(0.90, r.Discipline.Fatigue[1].AvgRating);
    }

    [Fact]
    public void SessionFatigue_ResetsAcrossMultiDayGaps_InChronologicalOrder()
    {
        var g1Day1 = new PlayerMatchStats
        {
            MatchId = "d1_g1", SteamId64 = 1UL, Map = "de_mirage", PlayedAtUtc = 1790000000,
            RoundsPlayed = 20, TotalDamage = 2000, Rating = 1.30,
        };
        var g2Day1 = new PlayerMatchStats
        {
            MatchId = "d1_g2", SteamId64 = 1UL, Map = "de_dust2", PlayedAtUtc = 1790003600, // +1h same session
            RoundsPlayed = 20, TotalDamage = 1300, Rating = 0.85,
        };
        var g1Day10 = new PlayerMatchStats
        {
            MatchId = "d10_g1", SteamId64 = 1UL, Map = "de_inferno", PlayedAtUtc = 1790800000, // +9 days new session
            RoundsPlayed = 20, TotalDamage = 1920, Rating = 1.26,
        };

        var r = CoachingEngine.BuildReport([g1Day10, g2Day1, g1Day1]);
        Assert.NotNull(r.Discipline);
        Assert.Equal(2, r.Discipline!.Fatigue.Count);
        Assert.Equal("Game 1", r.Discipline.Fatigue[0].GameNum);
        Assert.Equal(2, r.Discipline.Fatigue[0].Matches);
        Assert.Equal(98.0, r.Discipline.Fatigue[0].AvgAdr);
        Assert.Equal("Game 2", r.Discipline.Fatigue[1].GameNum);
        Assert.Equal(1, r.Discipline.Fatigue[1].Matches);
        Assert.Equal(65.0, r.Discipline.Fatigue[1].AvgAdr);
    }

    [Fact]
    public void PrimaryAwper_IsNotPenalizedForLowOverallHeadshotPct_AndShotgunsAreTracked()
    {
        Assert.True(CoachingTelemetryAccumulator.IsTrackedFirearm("mag7"));
        Assert.True(CoachingTelemetryAccumulator.IsTrackedFirearm("xm1014"));
        Assert.True(CoachingTelemetryAccumulator.IsTrackedFirearm("nova"));
        Assert.True(CoachingTelemetryAccumulator.IsTrackedFirearm("taser"));
        Assert.Equal(34.0, CoachingTelemetryAccumulator.GetStrafeSpeedThreshold("awp", isScoped: true));
        Assert.Equal(51.0, CoachingTelemetryAccumulator.GetStrafeSpeedThreshold("aug", isScoped: true));

        var awpMatch = new PlayerMatchStats
        {
            MatchId = "awp1", SteamId64 = 1UL, Map = "de_mirage", PlayedAtUtc = 1796000000,
            RoundsPlayed = 24, RoundsWon = 13, WonMatch = true,
            Kills = 28, Deaths = 12, Headshots = 6, TotalDamage = 2400, KastRounds = 19,
            ShotsFired = 58, ShotsHit = 32, BurstShots = 54, BurstHits = 31,
            TtdMsSum = 390 * 14, TtdCount = 14,
            CrosshairErrDegSum = 4.8 * 14, CrosshairErrCount = 14,
            HasV2Telemetry = true, TradeableDeaths = 7, DeathsTraded = 3,
            Weapons =
            [
                new WeaponCoachingStats { Weapon = "awp", Shots = 34, Hits = 23, Kills = 22, Headshots = 2, Damage = 1950 },
                new WeaponCoachingStats { Weapon = "usp_silencer", Shots = 24, Hits = 9, Kills = 6, Headshots = 4, Damage = 450 },
            ],
        };

        var r = CoachingEngine.BuildReport([awpMatch]);
        Assert.True(r.HsPct < 25.0); // raw HS% is 21.4%
        Assert.Equal(66.7, r.RifleHsPct); // non-AWP HS% is 66.7%
        Assert.DoesNotContain(r.WeakSpots, w => w.Id == "headshot_pct");
        var aimCard = Assert.Single(r.Cards, c => c.Id == "aim");
        Assert.True(aimCard.Score >= 75);
        // UntradedDeathPct uses TradeableDeaths (4/7 = 57.1%), excluding 5 last-alive 1vX deaths
        Assert.Equal(57.1, r.UntradedDeathPct);
    }

    [Fact]
    public void ContextEconomy_And_FirstHitConversion_SurfaceActionableDrills()
    {
        var m = new PlayerMatchStats
        {
            MatchId = "ctx1", SteamId64 = 1UL, Map = "de_anubis", PlayedAtUtc = 1796100000,
            RoundsPlayed = 24, Kills = 8, Deaths = 16, TotalDamage = 1350, KastRounds = 13,
            HasV2Telemetry = true, TradeableDeaths = 14, DeathsTraded = 4,
            EconPistol = new EconBandStats { Kills = 2, Deaths = 2, Damage = 210 },
            EconGun = new EconBandStats { Kills = 3, Deaths = 8, Damage = 740 },
            EconAntiEco = new EconBandStats { Kills = 2, Deaths = 5, Damage = 260 },
            EconHero = new EconBandStats { Kills = 1, Deaths = 1, Damage = 140 },
            Discipline = new DisciplineStats { Bullet1HitLost = 8 },
        };

        var r = CoachingEngine.BuildReport([m]);
        Assert.Equal(4, r.Econ!.Count);
        Assert.Contains(r.Econ, e => e.Band.StartsWith("Anti-Eco", StringComparison.Ordinal) && e.Kd == 0.4);
        Assert.Equal(50.0, r.Discipline!.FirstHitConvPct);
        Assert.Contains(r.WeakSpots, w => w.Id == "duel_conversion");
        Assert.Contains(r.WeakSpots, w => w.Id == "anti_eco_throws");
    }
}
