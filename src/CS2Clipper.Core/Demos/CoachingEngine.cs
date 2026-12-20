using System.Globalization;

namespace CS2Clipper.Core.Demos;

/// <summary>
/// Pure-local Tier 1 + Tier 2 coaching aggregator and Workshop drill recommender.
/// Compares rolling match metrics against transparent mechanical targets with no cloud service.
/// </summary>
public static class CoachingEngine
{
    public static double ComputeLocalRating(PlayerMatchStats s)
    {
        if (s.RoundsPlayed <= 0) return 0;
        double r = s.RoundsPlayed;
        double kpr = s.Kills / r;
        double dpr = s.Deaths / r;
        double apr = s.Assists / r;
        double adr = s.TotalDamage / r;
        double kast = s.KastRounds / r * 100.0;
        double survival = Math.Max(0, r - s.Deaths) / r;

        // Transparent local composite rating centered around ~1.00 for an average match.
        double impact = 2.13 * kpr + 0.42 * apr - 0.41;
        double rating = 0.0073 * kast + 0.3591 * kpr - 0.5329 * dpr + 0.2372 * impact + 0.0032 * adr + 0.1587;
        return Math.Round(Math.Clamp(rating, 0.05, 3.00), 2);
    }

    public static CoachReport BuildReport(IReadOnlyList<PlayerMatchStats> matches)
    {
        if (matches.Count == 0)
        {
            return new CoachReport(
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, null, null, null,
                0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0,
                [], [], [], [], [], []);
        }

        var ordered = matches.OrderByDescending(m => m.PlayedAtUtc).ThenByDescending(m => m.MatchId).ToList();
        var agg = Aggregate(ordered);

        // Compare most recent half (up to 5 matches) against previous half for score deltas
        int half = Math.Min(5, ordered.Count / 2);
        var recentCards = ComputeScores(half >= 2 ? Aggregate(ordered.Take(half).ToList()) : agg);
        var prevCards = half >= 2 ? ComputeScores(Aggregate(ordered.Skip(half).Take(half).ToList())) : null;

        var cards = new List<CoachScoreCard>(recentCards.Count);
        for (int i = 0; i < recentCards.Count; i++)
        {
            var cur = recentCards[i];
            int? delta = prevCards != null ? cur.Score - prevCards[i].Score : null;
            cards.Add(cur with { Delta = delta });
        }

        var mapSummaries = BuildMapSummaries(ordered);
        var weaponSummaries = BuildWeaponSummaries(ordered);
        var rangeSummaries = new List<CoachRangeSummary>
        {
            ToRange("Close (<10m)", agg.CloseK, agg.CloseD, agg.CloseDmg),
            ToRange("Mid (10–22m)", agg.MidK, agg.MidD, agg.MidDmg),
            ToRange("Long (>22m)", agg.LongK, agg.LongD, agg.LongDmg),
        };

        var trends = ordered
            .OrderBy(m => m.PlayedAtUtc)
            .ThenBy(m => m.MatchId)
            .Select(m =>
            {
                double r = Math.Max(1, m.RoundsPlayed);
                double cs = m.StrafeEligibleShots > 0 ? m.ProperStrafeShots * 100.0 / m.StrafeEligibleShots : 0;
                double acc = m.ShotsFired > 0 ? m.ShotsHit * 100.0 / m.ShotsFired : 0;
                double sprayAcc = m.SprayShots > 0 ? m.SprayHits * 100.0 / m.SprayShots : 0;
                return new CoachTrendPoint(
                    m.MatchId, m.MapDisplay, m.PlayedAtUtc,
                    Math.Round(m.Rating > 0 ? m.Rating : ComputeLocalRating(m), 2),
                    Math.Round(m.TotalDamage / r, 1),
                    Math.Round(m.KastRounds * 100.0 / r, 1),
                    Math.Round(m.Kills > 0 ? m.Headshots * 100.0 / m.Kills : 0, 1),
                    Math.Round(cs, 1),
                    Math.Round(acc, 1),
                    Math.Round(sprayAcc, 1),
                    m.TtdCount > 0 ? Math.Round(m.TtdMsSum / m.TtdCount, 0) : null,
                    m.CrosshairErrCount > 0 ? Math.Round(m.CrosshairErrDegSum / m.CrosshairErrCount, 1) : null,
                    m.Kills, m.Deaths, m.Assists, m.WonMatch,
                    Math.Round(m.EnemyFlashS, 1),
                    Math.Round(m.TeamFlashS, 1),
                    m.HeDamage + m.FireDamage,
                    m.UnusedUtilOnDeath,
                    m.OpeningWins,
                    m.OpeningLosses);
            }).ToList();

        // weakSpots computed below once discSum, sideCtDto, sideTDto, and fatigue are ready

        static void AddSide(SideMatchStats dst, SideMatchStats? src)
        {
            if (src == null) return;
            dst.Rounds += src.Rounds;
            dst.RoundsWon += src.RoundsWon;
            dst.Kills += src.Kills;
            dst.Deaths += src.Deaths;
            dst.Assists += src.Assists;
            dst.Headshots += src.Headshots;
            dst.Damage += src.Damage;
            dst.KastRounds += src.KastRounds;
            dst.OpeningWins += src.OpeningWins;
            dst.OpeningLosses += src.OpeningLosses;
        }
        static void AddEcon(EconBandStats dst, EconBandStats? src)
        {
            if (src == null) return;
            dst.Kills += src.Kills;
            dst.Deaths += src.Deaths;
            dst.Damage += src.Damage;
        }
        static void AddClutch(ClutchTierStats dst, ClutchTierStats? src)
        {
            if (src == null) return;
            dst.Attempts += src.Attempts;
            dst.Wins += src.Wins;
            dst.Saves += src.Saves;
        }
        static CoachSideSummary? ToSide(string label, SideMatchStats s)
        {
            if (s.Rounds == 0 && s.Kills == 0 && s.Deaths == 0) return null;
            double r = Math.Max(1, s.Rounds);
            int opTot = s.OpeningWins + s.OpeningLosses;
            return new CoachSideSummary(
                label, s.Rounds,
                Math.Round(s.RoundsWon * 100.0 / r, 1),
                s.Kills, s.Deaths,
                Math.Round(s.Deaths > 0 ? s.Kills / (double)s.Deaths : s.Kills, 2),
                Math.Round(s.Damage / r, 1),
                Math.Round(s.KastRounds * 100.0 / r, 1),
                Math.Round(s.Kills > 0 ? s.Headshots * 100.0 / s.Kills : 0, 1),
                Math.Round(opTot > 0 ? s.OpeningWins * 100.0 / opTot : 0, 1));
        }
        static CoachEconSummary ToEcon(string band, EconBandStats e) =>
            new(band, e.Kills, e.Deaths, Math.Round(e.Deaths > 0 ? e.Kills / (double)e.Deaths : e.Kills, 2), e.Damage);
        static CoachClutchTierSummary ToClutch(string tier, ClutchTierStats c) =>
            new(tier, c.Attempts, c.Wins, c.Saves, Math.Round(c.Attempts > 0 ? c.Wins * 100.0 / c.Attempts : 0, 1));

        var ct = new SideMatchStats();
        var t = new SideMatchStats();
        var eco = new EconBandStats();
        var force = new EconBandStats();
        var full = new EconBandStats();
        var c1 = new ClutchTierStats();
        var c2 = new ClutchTierStats();
        var c3 = new ClutchTierStats();
        var c4 = new ClutchTierStats();
        int flashAssists = 0, smokes = 0, hes = 0, mollies = 0, unusedVal = 0, cfDeaths = 0;
        double tradeMsSum = 0, tradedMsSum = 0, mateDistSum = 0;
        int tradeMsCnt = 0, tradedMsCnt = 0, mateDistCnt = 0;
        var heatPts = new List<CoachHeatmapPoint>(256);

        foreach (var m in ordered)
        {
            AddSide(ct, m.SideCt);
            AddSide(t, m.SideT);
            AddEcon(eco, m.EconEco);
            AddEcon(force, m.EconForce);
            AddEcon(full, m.EconFull);
            AddClutch(c1, m.Clutch1v1);
            AddClutch(c2, m.Clutch1v2);
            AddClutch(c3, m.Clutch1v3);
            AddClutch(c4, m.Clutch1v4Plus);
            flashAssists += m.FlashAssists;
            smokes += m.SmokesThrown;
            hes += m.HesThrown;
            mollies += m.MolotovsThrown;
            unusedVal += m.UnusedUtilValueOnDeath;
            cfDeaths += m.CrossfireDeaths;
            tradeMsSum += m.TradeTimeMsSum; tradeMsCnt += m.TradeTimeCount;
            tradedMsSum += m.DeathTradedMsSum; tradedMsCnt += m.DeathTradedCount;
            mateDistSum += m.DeathTeammateDistSum; mateDistCnt += m.DeathTeammateDistCount;
            if (m.HeatPoints is { Count: > 0 } && heatPts.Count < 800)
            {
                foreach (var hp in m.HeatPoints)
                {
                    heatPts.Add(new CoachHeatmapPoint(m.Map, hp.X, hp.Y, hp.Kind, hp.Side));
                    if (heatPts.Count >= 800) break;
                }
            }
        }

        // Economy-adjusted rating modifier: downweight eco frags vs full-buy frags
        double? ecoAdj = null;
        int econKillsTotal = eco.Kills + force.Kills + full.Kills;
        if (econKillsTotal > 0)
        {
            double weightedK = eco.Kills * 0.65 + force.Kills * 0.90 + full.Kills * 1.15;
            double factor = Math.Clamp(weightedK / econKillsTotal, 0.78, 1.15);
            ecoAdj = Math.Round(agg.AvgRating * factor, 2);
        }

        var sideCtDto = ToSide("CT", ct);
        var sideTDto = ToSide("T", t);
        var econList = new List<CoachEconSummary>
        {
            ToEcon("Eco (<$2000)", eco),
            ToEcon("Force ($2000-$3899)", force),
            ToEcon("Full Buy ($3900+)", full),
        };
        var clutchTiers = new List<CoachClutchTierSummary>
        {
            ToClutch("1v1", c1),
            ToClutch("1v2", c2),
            ToClutch("1v3", c3),
            ToClutch("1v4+", c4),
        };
        var tradeDetail = new CoachTradeDetail(
            agg.TradeKills,
            agg.DeathsTraded,
            agg.Deaths,
            Math.Round(agg.Deaths > 0 ? agg.DeathsTraded * 100.0 / agg.Deaths : 0, 1),
            tradeMsCnt > 0 ? Math.Round(tradeMsSum / tradeMsCnt, 0) : null,
            tradedMsCnt > 0 ? Math.Round(tradedMsSum / tradedMsCnt, 0) : null);
        var positioning = new CoachPositioningSummary(
            mateDistCnt > 0 ? Math.Round(mateDistSum / mateDistCnt, 1) : null,
            cfDeaths,
            Math.Round(agg.Deaths > 0 ? cfDeaths * 100.0 / agg.Deaths : 0, 1));
        var utilityDto = new CoachUtilitySummary(
            agg.FlashesThrown,
            agg.EnemiesFlashed,
            Math.Round(agg.FlashesThrown > 0 ? agg.EnemiesFlashed / (double)agg.FlashesThrown : 0, 2),
            flashAssists,
            Math.Round(agg.EnemyFlashS, 1),
            agg.TeamFlashes,
            Math.Round(agg.TeamFlashS, 1),
            smokes,
            hes,
            mollies,
            agg.HeDmg,
            agg.FireDmg,
            agg.UnusedUtilOnDeath,
            unusedVal);

        var discSum = new DisciplineStats();
        foreach (var m in ordered)
        {
            if (m.Discipline == null) continue;
            var d = m.Discipline;
            discSum.GreedyRepeeks += d.GreedyRepeeks;
            discSum.SwungAfterKill += d.SwungAfterKill;
            discSum.CaughtUtilDeaths += d.CaughtUtilDeaths;
            discSum.CaughtKnifeDeaths += d.CaughtKnifeDeaths;
            discSum.CaughtC4Deaths += d.CaughtC4Deaths;
            discSum.BadReloadDeaths += d.BadReloadDeaths;
            discSum.EarlyCrouchShots += d.EarlyCrouchShots;
            discSum.EarlyRifleShots += d.EarlyRifleShots;
            discSum.Bullet1HitLost += d.Bullet1HitLost;
            discSum.ManUpDeaths += d.ManUpDeaths;
            discSum.PostPlantTDeaths += d.PostPlantTDeaths;
            discSum.Saves += d.Saves;
            discSum.SelfFlashes += d.SelfFlashes;
            discSum.SelfBlindDeaths += d.SelfBlindDeaths;
            discSum.H1Rounds += d.H1Rounds; discSum.H1Damage += d.H1Damage; discSum.H1Kills += d.H1Kills; discSum.H1Deaths += d.H1Deaths;
            discSum.H2Rounds += d.H2Rounds; discSum.H2Damage += d.H2Damage; discSum.H2Kills += d.H2Kills; discSum.H2Deaths += d.H2Deaths;
        }

        // Session fatigue curve: consecutive matches within 3 hours on same session
        var fatigueBuckets = new Dictionary<int, (int Count, double RatingSum, double AdrSum)>();
        long prevTs = 0;
        int gameIdx = 0;
        foreach (var m in ordered)
        {
            if (prevTs > 0 && m.PlayedAtUtc - prevTs <= 3 * 3600) gameIdx++;
            else gameIdx = 1;
            prevTs = m.PlayedAtUtc;
            int slot = Math.Min(4, gameIdx);
            var cur = fatigueBuckets.GetValueOrDefault(slot);
            double rVal = m.Rating > 0 ? m.Rating : ComputeLocalRating(m);
            double adrVal = m.RoundsPlayed > 0 ? m.TotalDamage / (double)m.RoundsPlayed : 0;
            fatigueBuckets[slot] = (cur.Count + 1, cur.RatingSum + rVal, cur.AdrSum + adrVal);
        }
        var fatigue = fatigueBuckets.OrderBy(kv => kv.Key)
            .Select(kv => new CoachSessionFatiguePoint(
                kv.Key >= 4 ? "Game 4+" : $"Game {kv.Key}",
                kv.Value.Count,
                Math.Round(kv.Value.RatingSum / kv.Value.Count, 2),
                Math.Round(kv.Value.AdrSum / kv.Value.Count, 1)))
            .ToList();

        double h1Adr = discSum.H1Rounds > 0 ? discSum.H1Damage / (double)discSum.H1Rounds : 0;
        double h2Adr = discSum.H2Rounds > 0 ? discSum.H2Damage / (double)discSum.H2Rounds : 0;
        double dDen = Math.Max(1, agg.Deaths);
        double kDen = Math.Max(1, agg.Kills);
        double greedyPer100K = Math.Round(discSum.GreedyRepeeks * 100.0 / kDen, 1);
        double badReloadPct = Math.Round(discSum.BadReloadDeaths * 100.0 / dDen, 1);
        double caughtPct = Math.Round((discSum.CaughtUtilDeaths + discSum.CaughtKnifeDeaths + discSum.CaughtC4Deaths) * 100.0 / dDen, 1);
        double manUpPct = Math.Round(discSum.ManUpDeaths * 100.0 / dDen, 1);
        double earlyCrouchPct = Math.Round(discSum.EarlyRifleShots > 0 ? discSum.EarlyCrouchShots * 100.0 / discSum.EarlyRifleShots : 0, 1);
        double selfBlindPct = discSum.SelfBlindDeaths * 100.0 / dDen;

        // Symmetric side-adjusted H1 -> H2 ADR delta:
        // subtracts your own CT/T baseline ADR from BOTH halves so starting side & map bias cancel out.
        double sideAdjSum = 0; int sideAdjWeight = 0;
        foreach (var m in ordered)
        {
            var d = m.Discipline;
            if (d == null || d.H1Rounds <= 0 || d.H2Rounds <= 0) continue;
            if (d.H1Side is not (2 or 3) || d.H2Side is not (2 or 3)) continue;
            var h1Base = d.H1Side == 3 ? sideCtDto?.Adr : sideTDto?.Adr;
            var h2Base = d.H2Side == 3 ? sideCtDto?.Adr : sideTDto?.Adr;
            if (h1Base is > 0 && h2Base is > 0)
            {
                double mH1Diff = (d.H1Damage / (double)d.H1Rounds) - h1Base.Value;
                double mH2Diff = (d.H2Damage / (double)d.H2Rounds) - h2Base.Value;
                int w = Math.Min(d.H1Rounds, d.H2Rounds);
                sideAdjSum += (mH2Diff - mH1Diff) * w;
                sideAdjWeight += w;
            }
        }
        double? sideAdjH2Delta = sideAdjWeight > 0 ? Math.Round(sideAdjSum / sideAdjWeight, 1) : null;

        // Composite 0-100 Discipline score normalized by kills/deaths/rounds with low-sample confidence damping
        double rawDiscPenalty =
            greedyPer100K * 1.4 +
            badReloadPct * 2.2 +
            caughtPct * 1.8 +
            manUpPct * 0.7 +
            selfBlindPct * 2.5 +
            (discSum.PostPlantTDeaths * 100.0 / dDen) * 0.6 +
            Math.Max(0, earlyCrouchPct - 55.0) * 0.4;
        double sampleConf = Math.Clamp(agg.Deaths / 15.0, 0.35, 1.0);
        double rawDisc = 95.0 - rawDiscPenalty * sampleConf + Math.Min(10.0, discSum.Saves * 1.5);
        int discScore = (int)Math.Round(Math.Clamp(rawDisc, 0, 100));

        var disciplineDto = new CoachDisciplineSummary(
            discSum.GreedyRepeeks,
            discSum.SwungAfterKill,
            discSum.CaughtUtilDeaths,
            discSum.CaughtKnifeDeaths,
            discSum.CaughtC4Deaths,
            discSum.BadReloadDeaths,
            earlyCrouchPct,
            discSum.Bullet1HitLost,
            discSum.ManUpDeaths,
            discSum.PostPlantTDeaths,
            discSum.Saves,
            discSum.SelfFlashes,
            discSum.SelfBlindDeaths,
            Math.Round(h1Adr, 1),
            Math.Round(h2Adr, 1),
            Math.Round(discSum.H1Deaths > 0 ? discSum.H1Kills / (double)discSum.H1Deaths : discSum.H1Kills, 2),
            Math.Round(discSum.H2Deaths > 0 ? discSum.H2Kills / (double)discSum.H2Deaths : discSum.H2Kills, 2),
            fatigue,
            discScore,
            sideAdjH2Delta,
            greedyPer100K,
            badReloadPct,
            caughtPct,
            manUpPct);

        var weakSpots = DiagnoseWeakSpots(agg, mapSummaries, discSum, sideCtDto, sideTDto, fatigue);

        return new CoachReport(
            MatchCount: ordered.Count,
            RoundsPlayed: agg.Rounds,
            LocalScore: Math.Round(agg.AvgRating, 2),
            Adr: Math.Round(agg.Adr, 1),
            Kd: Math.Round(agg.Kd, 2),
            KastPct: Math.Round(agg.KastPct, 1),
            HsPct: Math.Round(agg.HsPct, 1),
            CounterStrafePct: Math.Round(agg.CounterStrafePct, 1),
            AccuracyPct: Math.Round(agg.AccuracyPct, 1),
            BurstAccPct: Math.Round(agg.BurstAccPct, 1),
            SprayAccPct: Math.Round(agg.SprayAccPct, 1),
            AvgTtdMs: agg.AvgTtdMs.HasValue ? Math.Round(agg.AvgTtdMs.Value, 0) : null,
            AvgCrosshairErrDeg: agg.AvgCrosshairErrDeg.HasValue ? Math.Round(agg.AvgCrosshairErrDeg.Value, 1) : null,
            AvgCrosshairPitchDeg: agg.AvgCrosshairPitchDeg.HasValue ? Math.Round(agg.AvgCrosshairPitchDeg.Value, 1) : null,
            OpeningWr: Math.Round(agg.OpeningWr, 1),
            TradePct: Math.Round(agg.TradePct, 1),
            UntradedDeathPct: Math.Round(agg.UntradedDeathPct, 1),
            EnemyFlashSPerMatch: Math.Round(agg.EnemyFlashSPerMatch, 1),
            TeamFlashSPerMatch: Math.Round(agg.TeamFlashSPerMatch, 1),
            UtilDmgPerMatch: Math.Round(agg.UtilDmgPerMatch, 1),
            UnusedUtilPerDeath: Math.Round(agg.UnusedUtilPerDeath, 2),
            ClutchWr: Math.Round(agg.ClutchWr, 1),
            HitHeadPct: Math.Round(agg.HitHeadPct, 1),
            HitChestPct: Math.Round(agg.HitChestPct, 1),
            HitStomachPct: Math.Round(agg.HitStomachPct, 1),
            HitLimbPct: Math.Round(agg.HitLimbPct, 1),
            Cards: cards,
            WeakSpots: weakSpots,
            Trends: trends,
            Maps: mapSummaries,
            Weapons: weaponSummaries,
            Ranges: rangeSummaries,
            SideCt: sideCtDto,
            SideT: sideTDto,
            Econ: econList,
            EcoAdjustedRating: ecoAdj,
            ClutchTiers: clutchTiers,
            TradeDetail: tradeDetail,
            Positioning: positioning,
            Utility: utilityDto,
            HeatmapPoints: heatPts,
            Discipline: disciplineDto);
    }

    private sealed class Agg
    {
        public int Matches, Rounds, Kills, Deaths, Assists, Headshots, Damage, KastRounds;
        public int OpeningWins, OpeningLosses, TradeKills, DeathsTraded, ClutchesAttempted, ClutchesWon;
        public int FlashesThrown, EnemiesFlashed, TeamFlashes, HeDmg, FireDmg, UnusedUtilOnDeath;
        public double EnemyFlashS, TeamFlashS, RatingSum;
        public int ShotsFired, ShotsHit, HeadHits, ChestHits, StomachHits, LimbHits;
        public int ProperStrafe, StrafeEligible, RifleProperStrafe, RifleStrafe;
        public int BurstShots, BurstHits, SprayShots, SprayHits, SprayKills;
        public double TtdSum, ChErrSum, ChPitchSum;
        public int TtdCount, ChErrCount;
        public int CloseK, CloseD, CloseDmg, MidK, MidD, MidDmg, LongK, LongD, LongDmg;

        public double R => Math.Max(1, Rounds);
        public double M => Math.Max(1, Matches);
        public double AvgRating => RatingSum / M;
        public double Adr => Damage / R;
        public double Kd => Deaths > 0 ? Kills / (double)Deaths : Kills;
        public double KastPct => KastRounds * 100.0 / R;
        public double HsPct => Kills > 0 ? Headshots * 100.0 / Kills : 0;
        public double CounterStrafePct => RifleStrafe > 0 ? RifleProperStrafe * 100.0 / RifleStrafe : (StrafeEligible > 0 ? ProperStrafe * 100.0 / StrafeEligible : 0);
        public double AccuracyPct => ShotsFired > 0 ? ShotsHit * 100.0 / ShotsFired : 0;
        public double BurstAccPct => BurstShots > 0 ? BurstHits * 100.0 / BurstShots : 0;
        public double SprayAccPct => SprayShots > 0 ? SprayHits * 100.0 / SprayShots : 0;
        public double? AvgTtdMs => TtdCount > 0 ? TtdSum / TtdCount : null;
        public double? AvgCrosshairErrDeg => ChErrCount > 0 ? ChErrSum / ChErrCount : null;
        public double? AvgCrosshairPitchDeg => ChErrCount > 0 ? ChPitchSum / ChErrCount : null;
        public double OpeningWr => (OpeningWins + OpeningLosses) > 0 ? OpeningWins * 100.0 / (OpeningWins + OpeningLosses) : 0;
        public double TradePct => Kills > 0 ? TradeKills * 100.0 / Kills : 0;
        public double UntradedDeathPct => Deaths > 0 ? Math.Max(0, Deaths - DeathsTraded) * 100.0 / Deaths : 0;
        public double EnemyFlashSPerMatch => EnemyFlashS / M;
        public double TeamFlashSPerMatch => TeamFlashS / M;
        public double UtilDmgPerMatch => (HeDmg + FireDmg) / M;
        public double UnusedUtilPerDeath => Deaths > 0 ? UnusedUtilOnDeath / (double)Deaths : 0;
        public double ClutchWr => ClutchesAttempted > 0 ? ClutchesWon * 100.0 / ClutchesAttempted : 0;
        public double TotalBodyHits => Math.Max(1, HeadHits + ChestHits + StomachHits + LimbHits);
        public double HitHeadPct => HeadHits * 100.0 / TotalBodyHits;
        public double HitChestPct => ChestHits * 100.0 / TotalBodyHits;
        public double HitStomachPct => StomachHits * 100.0 / TotalBodyHits;
        public double HitLimbPct => LimbHits * 100.0 / TotalBodyHits;
    }

    private static Agg Aggregate(IReadOnlyList<PlayerMatchStats> list)
    {
        var a = new Agg { Matches = list.Count };
        foreach (var s in list)
        {
            a.Rounds += s.RoundsPlayed;
            a.Kills += s.Kills;
            a.Deaths += s.Deaths;
            a.Assists += s.Assists;
            a.Headshots += s.Headshots;
            a.Damage += s.TotalDamage;
            a.KastRounds += s.KastRounds;
            a.OpeningWins += s.OpeningWins;
            a.OpeningLosses += s.OpeningLosses;
            a.TradeKills += s.TradeKills;
            a.DeathsTraded += s.DeathsTraded;
            a.ClutchesAttempted += s.ClutchesAttempted;
            a.ClutchesWon += s.ClutchesWon;
            a.FlashesThrown += s.FlashesThrown;
            a.EnemiesFlashed += s.EnemiesFlashed;
            a.EnemyFlashS += s.EnemyFlashS;
            a.TeamFlashes += s.TeamFlashes;
            a.TeamFlashS += s.TeamFlashS;
            a.HeDmg += s.HeDamage;
            a.FireDmg += s.FireDamage;
            a.UnusedUtilOnDeath += s.UnusedUtilOnDeath;
            a.ShotsFired += s.ShotsFired;
            a.ShotsHit += s.ShotsHit;
            a.HeadHits += s.HeadHits;
            a.ChestHits += s.ChestHits;
            a.StomachHits += s.StomachHits;
            a.LimbHits += s.LimbHits;
            a.ProperStrafe += s.ProperStrafeShots;
            a.StrafeEligible += s.StrafeEligibleShots;
            a.RifleProperStrafe += s.RifleProperStrafeShots;
            a.RifleStrafe += s.RifleStrafeShots;
            a.BurstShots += s.BurstShots;
            a.BurstHits += s.BurstHits;
            a.SprayShots += s.SprayShots;
            a.SprayHits += s.SprayHits;
            a.SprayKills += s.SprayKills;
            a.TtdSum += s.TtdMsSum;
            a.TtdCount += s.TtdCount;
            a.ChErrSum += s.CrosshairErrDegSum;
            a.ChPitchSum += s.CrosshairPitchErrDegSum;
            a.ChErrCount += s.CrosshairErrCount;
            a.CloseK += s.RangeClose.Kills; a.CloseD += s.RangeClose.Deaths; a.CloseDmg += s.RangeClose.Damage;
            a.MidK += s.RangeMid.Kills; a.MidD += s.RangeMid.Deaths; a.MidDmg += s.RangeMid.Damage;
            a.LongK += s.RangeLong.Kills; a.LongD += s.RangeLong.Deaths; a.LongDmg += s.RangeLong.Damage;
            a.RatingSum += s.Rating > 0 ? s.Rating : ComputeLocalRating(s);
        }
        return a;
    }

    private static List<CoachScoreCard> ComputeScores(Agg a)
    {
        int Clamp100(double v) => (int)Math.Round(Math.Clamp(v, 0, 100));

        double aimBase = a.HsPct * 0.8 + a.AccuracyPct * 1.4;
        if (a.AvgCrosshairErrDeg.HasValue) aimBase += Math.Clamp((16.0 - a.AvgCrosshairErrDeg.Value) * 2.2, -15, 22);
        if (a.AvgTtdMs.HasValue) aimBase += Math.Clamp((650.0 - a.AvgTtdMs.Value) / 20.0, -15, 18);

        int movementScore = Clamp100(a.CounterStrafePct * 1.12);
        int sprayScore = Clamp100(a.SprayAccPct * 3.1 + a.BurstAccPct * 0.6);
        int utilScore = Clamp100(
            a.EnemyFlashSPerMatch * 2.2 +
            a.UtilDmgPerMatch * 0.45 +
            Math.Min(12.0, (a.EnemiesFlashed / Math.Max(1.0, a.FlashesThrown)) * 8.0) -
            a.TeamFlashSPerMatch * 6.0 -
            a.UnusedUtilPerDeath * 8.5 + 32.0);
        // Bayesian smoothing toward 50% prior so 1-2 opening duels don't swing Opening to 0 or 100
        int opTotal = a.OpeningWins + a.OpeningLosses;
        double smoothedOpWr = (a.OpeningWins + 2.5) / (opTotal + 5.0) * 100.0;
        int openingScore = Clamp100(smoothedOpWr * 1.4 + 10.0);
        // Teamplay rewards trading teammates (+trade kills per match) alongside KAST & traded deaths
        double tradeKillsBonus = Math.Min(12.0, (a.TradeKills / a.M) * 3.5);
        int teamplayScore = Clamp100(a.KastPct * 1.02 + tradeKillsBonus - Math.Max(0, a.UntradedDeathPct - 60.0) * 0.48);

        return
        [
            new("aim", "Aim", Clamp100(aimBase), null,
                string.Create(CultureInfo.InvariantCulture, $"{a.HsPct:0}% HS"),
                a.AvgTtdMs.HasValue ? string.Create(CultureInfo.InvariantCulture, $"{a.AvgTtdMs:0}ms TTD · {a.AccuracyPct:0}% acc") : string.Create(CultureInfo.InvariantCulture, $"{a.AccuracyPct:0}% acc")),
            new("movement", "Movement", movementScore, null,
                string.Create(CultureInfo.InvariantCulture, $"{a.CounterStrafePct:0}%"),
                "Counter-strafed rifle shots"),
            new("spray", "Spray", sprayScore, null,
                string.Create(CultureInfo.InvariantCulture, $"{a.SprayAccPct:0}%"),
                string.Create(CultureInfo.InvariantCulture, $"Burst {a.BurstAccPct:0}% · {a.SprayKills} spray K")),
            new("utility", "Utility", utilScore, null,
                string.Create(CultureInfo.InvariantCulture, $"{a.UtilDmgPerMatch:0} dmg"),
                string.Create(CultureInfo.InvariantCulture, $"{a.EnemyFlashSPerMatch:0.0}s blind · {a.TeamFlashSPerMatch:0.0}s team")),
            new("opening", "Opening", openingScore, null,
                string.Create(CultureInfo.InvariantCulture, $"{a.OpeningWr:0}% WR"),
                string.Create(CultureInfo.InvariantCulture, $"{a.OpeningWins}W / {a.OpeningLosses}L")),
            new("teamplay", "Teamplay", teamplayScore, null,
                string.Create(CultureInfo.InvariantCulture, $"{a.KastPct:0}% KAST"),
                string.Create(CultureInfo.InvariantCulture, $"{a.UntradedDeathPct:0}% untraded")),
        ];
    }

    private static List<CoachWeakSpot> DiagnoseWeakSpots(
        Agg a,
        IReadOnlyList<CoachMapSummary> maps,
        DisciplineStats disc,
        CoachSideSummary? sideCt,
        CoachSideSummary? sideT,
        IReadOnlyList<CoachSessionFatiguePoint> fatigue)
    {
        var spots = new List<(int Priority, CoachWeakSpot Spot)>();

        if (a.RifleStrafe >= 20 && a.CounterStrafePct < 75.0)
        {
            string sev = a.CounterStrafePct < 60.0 ? "critical" : "warn";
            spots.Add((sev == "critical" ? 100 : 80, new CoachWeakSpot(
                "counter_strafe",
                "Shots fired while moving",
                sev,
                string.Create(CultureInfo.InvariantCulture, $"{a.CounterStrafePct:0.0}% stopped"),
                "Target ≥ 78%",
                "You are firing rifles before stopping below 34% max speed. Drill A/D counter-strafe taps on moving bots.",
                [ToDrill(WorkshopCatalog.CsStatsTraining), ToDrill(WorkshopCatalog.AimRush)])));
        }

        if (a.AvgCrosshairErrDeg.HasValue && a.ChErrCount >= 10 && a.AvgCrosshairErrDeg.Value > 9.5)
        {
            string pitchNote = a.AvgCrosshairPitchDeg is < -2.0
                ? " Your aim tends to sit below head height."
                : a.AvgCrosshairPitchDeg is > 2.0
                    ? " Your aim tends to sit slightly above head height."
                    : "";
            string sev = a.AvgCrosshairErrDeg.Value > 13.5 ? "critical" : "warn";
            spots.Add((sev == "critical" ? 95 : 75, new CoachWeakSpot(
                "crosshair_placement",
                "Wide pre-aim correction",
                sev,
                string.Create(CultureInfo.InvariantCulture, $"{a.AvgCrosshairErrDeg.Value:0.0}° off"),
                "Target ≤ 8.0°",
                $"Big flicks before your first hit lose duels.{pitchNote} Run prefire routes to keep your crosshair at head height.",
                [ToDrill(WorkshopCatalog.YpracHub), ToDrill(WorkshopCatalog.CsStatsTraining)])));
        }

        if (a.AvgTtdMs.HasValue && a.TtdCount >= 10 && a.AvgTtdMs.Value > 560.0)
        {
            string sev = a.AvgTtdMs.Value > 680.0 ? "critical" : "warn";
            spots.Add((sev == "critical" ? 90 : 70, new CoachWeakSpot(
                "ttd",
                "Slow time-to-damage",
                sev,
                string.Create(CultureInfo.InvariantCulture, $"{a.AvgTtdMs.Value:0} ms"),
                "Target ≤ 520 ms",
                "Warm up on moving targets before queueing to speed up your first hit.",
                [ToDrill(WorkshopCatalog.FastAimReflex), ToDrill(WorkshopCatalog.AimBotz)])));
        }

        if (a.SprayShots >= 25 && a.SprayAccPct < 24.0)
        {
            string sev = a.SprayAccPct < 17.0 ? "critical" : "warn";
            spots.Add((sev == "critical" ? 85 : 68, new CoachWeakSpot(
                "spray_control",
                "Low spray accuracy (bullet 4+)",
                sev,
                string.Create(CultureInfo.InvariantCulture, $"{a.SprayAccPct:0.0}% hit"),
                "Target ≥ 26%",
                "Shots after bullet 3 drift off target. Drill the first 10 bullets of AK-47 and M4 on Recoil Master.",
                [ToDrill(WorkshopCatalog.RecoilMaster), ToDrill(WorkshopCatalog.AimRush)])));
        }

        if (a.TeamFlashSPerMatch >= 2.0)
        {
            spots.Add((78, new CoachWeakSpot(
                "team_flash",
                "Heavy team flashing",
                a.TeamFlashSPerMatch >= 4.0 ? "critical" : "warn",
                string.Create(CultureInfo.InvariantCulture, $"{a.TeamFlashSPerMatch:0.0}s / match"),
                "Target ≤ 1.5s / match",
                "Too many flashes catch teammates. Learn high pop-flashes thrown behind their sightlines.",
                [ToDrill(WorkshopCatalog.YpracHub)])));
        }

        if (a.UnusedUtilPerDeath >= 1.3 && a.Deaths >= 10)
        {
            spots.Add((62, new CoachWeakSpot(
                "unused_util",
                "Dying with unused utility",
                "warn",
                string.Create(CultureInfo.InvariantCulture, $"{a.UnusedUtilPerDeath:0.0} nades / death"),
                "Target ≤ 1.0",
                "Use early info smokes/molotovs before taking dry duels, or buy fewer nades on aggressive rounds.",
                [ToDrill(WorkshopCatalog.YpracHub)])));
        }

        if ((a.OpeningWins + a.OpeningLosses) >= 6 && a.OpeningWr < 45.0)
        {
            spots.Add((72, new CoachWeakSpot(
                "opening_duels",
                "Losing opening duels",
                a.OpeningWr < 36.0 ? "critical" : "warn",
                string.Create(CultureInfo.InvariantCulture, $"{a.OpeningWr:0}% WR"),
                "Target ≥ 50%",
                "Avoid dry-peeking common AWP/anchor angles. Practice prefire paths and pop-flash your entry.",
                [ToDrill(WorkshopCatalog.YpracHub), ToDrill(WorkshopCatalog.AimRush)])));
        }

        if (a.HsPct < 38.0 && a.Kills >= 12)
        {
            spots.Add((64, new CoachWeakSpot(
                "headshot_pct",
                "Low headshot rate",
                "warn",
                string.Create(CultureInfo.InvariantCulture, $"{a.HsPct:0.0}% HS"),
                "Target ≥ 44%",
                "First bullets are landing body/limbs. Warm up with slow, strict head-only taps in Aim Botz.",
                [ToDrill(WorkshopCatalog.AimBotz), ToDrill(WorkshopCatalog.FiveEAimHub)])));
        }

        if (a.Deaths >= 15 && a.UntradedDeathPct > 78.0)
        {
            spots.Add((58, new CoachWeakSpot(
                "untraded_deaths",
                "Isolated untraded deaths",
                "warn",
                string.Create(CultureInfo.InvariantCulture, $"{a.UntradedDeathPct:0}% untraded"),
                "Target ≤ 72%",
                "Stay close enough for a teammate to trade you when taking map control.",
                [ToDrill(WorkshopCatalog.AimRush)])));
        }

        // Weakest map with >= 2 matches gets a targeted Workshop utility/prefire drill
        var worstMap = maps.Where(m => m.Matches >= 2).OrderBy(m => m.Rating).ThenBy(m => m.WinPct).FirstOrDefault();
        if (worstMap != null && (worstMap.WinPct < 50.0 || worstMap.Adr < 72.0))
        {
            spots.Add((55, new CoachWeakSpot(
                $"map_{worstMap.Map}",
                $"Weakest map: {worstMap.MapDisplay}",
                "warn",
                string.Create(CultureInfo.InvariantCulture, $"{worstMap.WinPct:0}% WR · {worstMap.Adr:0} ADR"),
                "Target ≥ 50% WR",
                $"Practice key {worstMap.MapDisplay} smokes, flashes, and prefire angles to turn around early rounds.",
                [ToDrill(WorkshopCatalog.MapUtilitySearch(worstMap.Map)), ToDrill(WorkshopCatalog.YpracHub)])));
        }

        // Discipline & habit-leak Focus Drills (data-driven, normalized by kills/deaths)
        double dDen = Math.Max(1, a.Deaths);
        double kDen = Math.Max(1, a.Kills);
        double greedyPer100K = disc.GreedyRepeeks * 100.0 / kDen;
        if (disc.GreedyRepeeks >= 3 && greedyPer100K >= 10.0)
        {
            spots.Add((disc.GreedyRepeeks >= 6 ? 88 : 66, new CoachWeakSpot(
                "greedy_repeeks",
                "Greedy post-kill re-peeks",
                disc.GreedyRepeeks >= 6 ? "critical" : "warn",
                string.Create(CultureInfo.InvariantCulture, $"{greedyPer100K:0.0} / 100K"),
                "Target ≤ 8.0",
                "You re-peeked the same angle after picking someone. Disengage right after kill 1 and reset.",
                [ToDrill(WorkshopCatalog.YpracHub)])));
        }

        double badReloadPct = disc.BadReloadDeaths * 100.0 / dDen;
        if (disc.BadReloadDeaths >= 2 && badReloadPct >= 6.0)
        {
            spots.Add((badReloadPct >= 12.0 ? 86 : 64, new CoachWeakSpot(
                "bad_reloads",
                "Dying mid-reload (≥10 bullets)",
                badReloadPct >= 12.0 ? "critical" : "warn",
                string.Create(CultureInfo.InvariantCulture, $"{badReloadPct:0.0}% of deaths"),
                "Target ≤ 4.0%",
                "Resist habit-reloading with 10+ bullets left. Only reload behind hard cover or after confirming safety.",
                [ToDrill(WorkshopCatalog.AimRush)])));
        }

        int caughtTotal = disc.CaughtUtilDeaths + disc.CaughtKnifeDeaths + disc.CaughtC4Deaths;
        double caughtPct = caughtTotal * 100.0 / dDen;
        if (caughtTotal >= 3 && caughtPct >= 8.0)
        {
            spots.Add((67, new CoachWeakSpot(
                "caught_out",
                "Caught holding util / knife / C4",
                caughtPct >= 15.0 ? "critical" : "warn",
                string.Create(CultureInfo.InvariantCulture, $"{caughtPct:0.0}% of deaths"),
                "Target ≤ 6.0%",
                $"Died {disc.CaughtUtilDeaths}x holding nades, {disc.CaughtKnifeDeaths}x knife, {disc.CaughtC4Deaths}x C4. Clear first or tuck behind cover before switching.",
                [ToDrill(WorkshopCatalog.YpracHub)])));
        }

        double earlyCrouchPct = disc.EarlyRifleShots > 0 ? disc.EarlyCrouchShots * 100.0 / disc.EarlyRifleShots : 0;
        if (disc.EarlyRifleShots >= 30 && earlyCrouchPct >= 65.0)
        {
            spots.Add((59, new CoachWeakSpot(
                "early_crouch",
                "Instant crouch-commit on duels",
                "warn",
                string.Create(CultureInfo.InvariantCulture, $"{earlyCrouchPct:0}% crouched"),
                "Target ≤ 50%",
                "You crouch on bullets 1-2, locking your movement. Stay standing so you can strafe out if bullet 1 misses.",
                [ToDrill(WorkshopCatalog.AimBotz)])));
        }

        double manUpPct = disc.ManUpDeaths * 100.0 / dDen;
        if (disc.ManUpDeaths >= 5 && manUpPct >= 38.0)
        {
            spots.Add((61, new CoachWeakSpot(
                "man_up_throws",
                "Giving away man-up advantages",
                "warn",
                string.Create(CultureInfo.InvariantCulture, $"{manUpPct:0}% of deaths"),
                "Target ≤ 32%",
                "Too many deaths come when your team is already up a player. Hold crossfires and make them swing into you.",
                [ToDrill(WorkshopCatalog.YpracHub)])));
        }

        if (sideCt != null && sideT != null && sideCt.Rounds >= 20 && sideT.Rounds >= 20)
        {
            double gap = sideCt.Adr - sideT.Adr;
            if (Math.Abs(gap) >= 18.0)
            {
                string weak = gap < 0 ? "CT" : "T";
                double low = Math.Min(sideCt.Adr, sideT.Adr);
                double high = Math.Max(sideCt.Adr, sideT.Adr);
                spots.Add((57, new CoachWeakSpot(
                    "weak_side",
                    $"Weak {weak} side impact",
                    "warn",
                    string.Create(CultureInfo.InvariantCulture, $"{low:0.0} vs {high:0.0} ADR"),
                    "Target gap ≤ 14 ADR",
                    weak == "CT"
                        ? "CT ADR lags behind T side. Drill site anchor setups, early util stalling, and crossfire positioning."
                        : "T ADR lags behind CT side. Use flashes before dry-peeking defaults and trade behind your entry.",
                    [ToDrill(WorkshopCatalog.YpracHub)])));
            }
        }

        if (fatigue.Count >= 3)
        {
            var g1 = fatigue[0];
            var late = fatigue[^1];
            if (g1.Matches >= 2 && late.Matches >= 2 && g1.AvgAdr - late.AvgAdr >= 10.0)
            {
                spots.Add((56, new CoachWeakSpot(
                    "session_fatigue",
                    "Late-session fatigue drop-off",
                    "warn",
                    string.Create(CultureInfo.InvariantCulture, $"{late.AvgAdr:0.0} vs {g1.AvgAdr:0.0} ADR"),
                    $"Break after {fatigue.Count - 1} games",
                    $"Performance drops sharply by {late.GameNum}. Take a 20-minute break or stop queuing earlier.",
                    [ToDrill(WorkshopCatalog.FastAimReflex)])));
            }
        }

        if (spots.Count == 0)
        {
            spots.Add((10, new CoachWeakSpot(
                "maintenance",
                "Solid baseline across tracked stats",
                "good",
                string.Create(CultureInfo.InvariantCulture, $"{a.AvgRating:0.00} score"),
                "Keep sharpening",
                "Nothing stands out as a big leak here. Run a short warm-up and keep sharpening map utility.",
                [ToDrill(WorkshopCatalog.FiveEAimHub), ToDrill(WorkshopCatalog.YpracHub)])));
        }

        return spots.OrderByDescending(s => s.Priority).Take(6).Select(s => s.Spot).ToList();
    }

    private static List<CoachMapSummary> BuildMapSummaries(IReadOnlyList<PlayerMatchStats> matches) =>
        matches
            .GroupBy(m => m.Map, StringComparer.OrdinalIgnoreCase)
            .Select(g =>
            {
                var a = Aggregate(g.ToList());
                var map = g.First().Map;
                return new CoachMapSummary(
                    map,
                    DemoAnalyzer.PrettyMapName(map),
                    g.Count(),
                    Math.Round(g.Count(x => x.WonMatch) * 100.0 / g.Count(), 1),
                    Math.Round(a.AvgRating, 2),
                    Math.Round(a.Adr, 1),
                    Math.Round(a.KastPct, 1),
                    Math.Round(a.OpeningWr, 1),
                    WorkshopCatalog.MapUtilitySearch(map).Url);
            })
            .OrderByDescending(m => m.Matches)
            .ThenByDescending(m => m.Rating)
            .ToList();

    private static List<CoachWeaponSummary> BuildWeaponSummaries(IReadOnlyList<PlayerMatchStats> matches)
    {
        var byW = new Dictionary<string, WeaponCoachingStats>(StringComparer.OrdinalIgnoreCase);
        foreach (var m in matches)
        {
            foreach (var w in m.Weapons)
            {
                if (string.IsNullOrWhiteSpace(w.Weapon)) continue;
                if (!byW.TryGetValue(w.Weapon, out var acc))
                {
                    acc = new WeaponCoachingStats { Weapon = w.Weapon };
                    byW[w.Weapon] = acc;
                }
                acc.Shots += w.Shots;
                acc.Hits += w.Hits;
                acc.Kills += w.Kills;
                acc.Headshots += w.Headshots;
                acc.Damage += w.Damage;
                acc.SprayShots += w.SprayShots;
                acc.SprayHits += w.SprayHits;
                acc.ProperStrafeShots += w.ProperStrafeShots;
                acc.StrafeEligibleShots += w.StrafeEligibleShots;
                if (w.SprayBuckets is { Count: > 0 })
                {
                    var dstList = acc.SprayBuckets ??= [];
                    foreach (var sb in w.SprayBuckets)
                    {
                        var dst = dstList.FirstOrDefault(x => x.Bullet == sb.Bullet);
                        if (dst == null)
                        {
                            dst = new SprayBulletStat { Bullet = sb.Bullet };
                            dstList.Add(dst);
                        }
                        dst.Samples += sb.Samples;
                        dst.Hits += sb.Hits;
                        dst.DPitchSum += sb.DPitchSum;
                        dst.DYawSum += sb.DYawSum;
                    }
                }
            }
        }

        return byW.Values
            .Where(w => w.Shots > 0 || w.Kills > 0 || w.Damage > 0)
            .Select(w =>
            {
                List<CoachSprayBulletSummary>? pattern = null;
                if (w.SprayBuckets is { Count: > 0 })
                {
                    pattern = w.SprayBuckets
                        .Where(sb => sb.Samples > 0)
                        .OrderBy(sb => sb.Bullet)
                        .Select(sb => new CoachSprayBulletSummary(
                            sb.Bullet,
                            sb.Samples,
                            sb.Hits,
                            Math.Round(sb.Hits * 100.0 / sb.Samples, 1),
                            Math.Round(sb.DPitchSum / sb.Samples, 2),
                            Math.Round(sb.DYawSum / sb.Samples, 2)))
                        .ToList();
                }
                return new CoachWeaponSummary(
                    w.Weapon,
                    w.Shots,
                    w.Hits,
                    w.Kills,
                    Math.Round(w.Shots > 0 ? w.Hits * 100.0 / w.Shots : 0, 1),
                    Math.Round(w.Kills > 0 ? w.Headshots * 100.0 / w.Kills : 0, 1),
                    Math.Round(w.SprayShots > 0 ? w.SprayHits * 100.0 / w.SprayShots : 0, 1),
                    Math.Round(w.StrafeEligibleShots > 0 ? w.ProperStrafeShots * 100.0 / w.StrafeEligibleShots : 0, 1),
                    pattern);
            })
            .OrderByDescending(w => w.Kills)
            .ThenByDescending(w => w.Shots)
            .ToList();
    }

    private static CoachRangeSummary ToRange(string band, int k, int d, int dmg) =>
        new(band, k, d, Math.Round(d > 0 ? k / (double)d : k, 2), dmg);

    private static CoachDrillDto ToDrill(WorkshopDrill d) =>
        new(d.Name, d.Url, d.ConsoleCmd, d.Focus);
}
