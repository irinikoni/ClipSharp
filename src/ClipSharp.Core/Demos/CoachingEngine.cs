using System.Globalization;

namespace ClipSharp.Core.Demos;

/// <summary>
/// Pure-local Tier 1 + Tier 2 coaching aggregator and Workshop drill recommender.
/// Uses per-24-round normalization, weapon-role-aware Aim grading, tradeable-only untraded death %,
/// context-classified economy duels, chronological session fatigue, and actionable Focus Drills.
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

        // Round-swing impact: rewards opening entries, trade kills, clutch conversions, and flash assists
        // on top of baseline multi-kill/assist output so passive exit-fragging does not outscore entry/clutch play.
        double swingBonus =
            0.30 * (s.OpeningWins / r) -
            0.12 * (s.OpeningLosses / r) +
            0.18 * (s.TradeKills / r) +
            0.45 * (s.ClutchesWon / r) +
            0.16 * (s.FlashAssists / r);
        double impact = Math.Max(0.0, 2.08 * kpr + 0.42 * apr - 0.41 + swingBonus);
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
        var chronological = ordered.AsEnumerable().Reverse().ToList();
        var agg = Aggregate(ordered);

        // Pillar scores reflect the full selected window (matching the KPI header 1:1),
        // while Deltas compare recent form (up to 5 matches) against the preceding window.
        var baseCards = ComputeScores(agg);
        int half = Math.Min(5, ordered.Count / 2);
        var recentCards = half >= 2 ? ComputeScores(Aggregate(ordered.Take(half).ToList())) : null;
        var prevCards = half >= 2 ? ComputeScores(Aggregate(ordered.Skip(half).Take(half).ToList())) : null;

        var cards = new List<CoachScoreCard>(baseCards.Count);
        for (int i = 0; i < baseCards.Count; i++)
        {
            var cur = baseCards[i];
            int? delta = (recentCards != null && prevCards != null)
                ? recentCards[i].Score - prevCards[i].Score
                : null;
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

        var trends = chronological
            .Select(m =>
            {
                double r = Math.Max(1, m.RoundsPlayed);
                // Match top-level CounterStrafePct (precision rifle/sniper first, fallback to StrafeEligibleShots)
                double cs = m.RifleStrafeShots > 0
                    ? m.RifleProperStrafeShots * 100.0 / m.RifleStrafeShots
                    : (m.StrafeEligibleShots > 0 ? m.ProperStrafeShots * 100.0 / m.StrafeEligibleShots : 0);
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
        static bool HasEcon(EconBandStats e) => e.Kills > 0 || e.Deaths > 0 || e.Damage > 0;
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
        var ctxPistol = new EconBandStats();
        var ctxGun = new EconBandStats();
        var ctxAntiEco = new EconBandStats();
        var ctxHero = new EconBandStats();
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
            AddEcon(ctxPistol, m.EconPistol);
            AddEcon(ctxGun, m.EconGun);
            AddEcon(ctxAntiEco, m.EconAntiEco);
            AddEcon(ctxHero, m.EconHero);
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
                    heatPts.Add(new CoachHeatmapPoint(
                        m.Map, hp.X, hp.Y, hp.Kind, hp.Side,
                        hp.Round, hp.Weapon, hp.Headshot,
                        hp.OtherX, hp.OtherY, hp.DistM,
                        hp.Reason, hp.Tip, m.MatchId, hp.HeldWeapon, hp.Z, hp.Tick));
                    if (heatPts.Count >= 800) break;
                }
            }
        }

        bool hasContextEcon = HasEcon(ctxPistol) || HasEcon(ctxGun) || HasEcon(ctxAntiEco) || HasEcon(ctxHero);
        double? ecoAdj = null;
        if (hasContextEcon)
        {
            int ctxKills = ctxPistol.Kills + ctxGun.Kills + ctxAntiEco.Kills + ctxHero.Kills;
            if (ctxKills > 0)
            {
                // Pistol & Hero eco kills carry bonus leverage; anti-eco farming carries discounted weight
                double weightedK = ctxPistol.Kills * 1.12 + ctxGun.Kills * 1.06 + ctxAntiEco.Kills * 0.70 + ctxHero.Kills * 1.28;
                double factor = Math.Clamp(weightedK / ctxKills, 0.80, 1.20);
                ecoAdj = Math.Round(agg.AvgRating * factor, 2);
            }
        }
        else
        {
            int econKillsTotal = eco.Kills + force.Kills + full.Kills;
            if (econKillsTotal > 0)
            {
                double weightedK = eco.Kills * 0.65 + force.Kills * 0.90 + full.Kills * 1.15;
                double factor = Math.Clamp(weightedK / econKillsTotal, 0.78, 1.15);
                ecoAdj = Math.Round(agg.AvgRating * factor, 2);
            }
        }

        var sideCtDto = ToSide("CT", ct);
        var sideTDto = ToSide("T", t);
        var econList = hasContextEcon
            ? new List<CoachEconSummary>
            {
                ToEcon("Pistol Rounds (R1/R13)", ctxPistol),
                ToEcon("Gun vs Gun (Even Buy)", ctxGun),
                ToEcon("Anti-Eco (Gear Adv)", ctxAntiEco),
                ToEcon("Eco / Hero (vs Buy)", ctxHero),
            }
            : new List<CoachEconSummary>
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
            agg.TradeableDeaths,
            Math.Round(agg.TradeableDeaths > 0 ? Math.Min(100.0, agg.DeathsTraded * 100.0 / agg.TradeableDeaths) : 0, 1),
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

        var discSum = agg.Disc;

        // Session fatigue curve: iterate CHRONOLOGICALLY ascending so Game 1 is the start of each session
        // and >3h gaps reset to a fresh session.
        var fatigueBuckets = new Dictionary<int, (int Count, double RatingSum, double AdrSum)>();
        long prevTs = 0;
        int gameIdx = 0;
        foreach (var m in chronological)
        {
            if (prevTs > 0 && m.PlayedAtUtc >= prevTs && m.PlayedAtUtc - prevTs <= 3 * 3600) gameIdx++;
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
        int firstHitDuels = agg.Kills + discSum.Bullet1HitLost;
        double? firstHitConvPct = firstHitDuels >= 3
            ? Math.Round(agg.Kills * 100.0 / firstHitDuels, 1)
            : null;

        // Symmetric side-adjusted H1 -> H2 ADR delta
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
            Math.Max(0, manUpPct - 24.0) * 0.95 +
            selfBlindPct * 2.5 +
            (discSum.PostPlantTDeaths * 100.0 / dDen) * 0.65 +
            Math.Max(0, earlyCrouchPct - 55.0) * 0.4;
        double sampleConf = Math.Clamp(agg.Deaths / 15.0, 0.35, 1.0);
        double saveRateBonus = Math.Min(10.0, (discSum.Saves * 24.0 / agg.R) * 2.2);
        double rawDisc = 94.0 - rawDiscPenalty * sampleConf + saveRateBonus;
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
            manUpPct,
            firstHitConvPct);

        var weakSpots = DiagnoseWeakSpots(agg, mapSummaries, discSum, sideCtDto, sideTDto, fatigue, hasContextEcon ? ctxAntiEco : null, cfDeaths, firstHitConvPct);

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
            Discipline: disciplineDto,
            RifleHsPct: agg.HsEligibleKills > 0 ? Math.Round(agg.RifleHsPct, 1) : null,
            OpeningInvolvementPct: Math.Round(agg.OpeningInvolvementPct, 1));
    }

    private sealed class Agg
    {
        public int Matches, Rounds, Kills, Deaths, TradeableDeaths, Assists, Headshots, Damage, KastRounds;
        public int OpeningWins, OpeningLosses, TOpeningWins, CtOpeningLosses;
        public int TradeKills, DeathsTraded, ClutchesAttempted, ClutchesWon;
        public int FlashesThrown, EnemiesFlashed, FlashAssists, SmokesThrown, TeamFlashes, HeDmg, FireDmg, UnusedUtilOnDeath, EarlyUnusedUtilOnDeath;
        public double EnemyFlashS, TeamFlashS, RatingSum;
        public int ShotsFired, ShotsHit, HeadHits, ChestHits, StomachHits, LimbHits;
        public int ProperStrafe, StrafeEligible, RifleProperStrafe, RifleStrafe;
        public int BurstShots, BurstHits, SprayShots, SprayHits, SprayKills;
        public int HsEligibleKills, HsEligibleHeadshots, BodyWeaponShots, BodyWeaponHits, BodyWeaponKills;
        public double TtdSum, ChErrSum, ChPitchSum;
        public int TtdCount, ChErrCount;
        public int CloseK, CloseD, CloseDmg, MidK, MidD, MidDmg, LongK, LongD, LongDmg;
        public readonly DisciplineStats Disc = new();

        public double R => Math.Max(1, Rounds);
        public double M => Math.Max(1, Matches);
        public double Scale24 => 24.0 / R;
        public double AvgRating => RatingSum / M;
        public double Adr => Damage / R;
        public double Kd => Deaths > 0 ? Kills / (double)Deaths : Kills;
        public double KastPct => KastRounds * 100.0 / R;
        public double HsPct => Kills > 0 ? Headshots * 100.0 / Kills : 0;
        public double RifleHsPct => HsEligibleKills > 0 ? HsEligibleHeadshots * 100.0 / HsEligibleKills : HsPct;
        public double BodyWeaponShare => (HsEligibleKills + BodyWeaponKills) > 0 ? BodyWeaponKills / (double)(HsEligibleKills + BodyWeaponKills) : 0;
        public double CounterStrafePct => RifleStrafe > 0 ? RifleProperStrafe * 100.0 / RifleStrafe : (StrafeEligible > 0 ? ProperStrafe * 100.0 / StrafeEligible : 0);
        public double AccuracyPct => ShotsFired > 0 ? ShotsHit * 100.0 / ShotsFired : 0;
        public double BurstAccPct => BurstShots > 0 ? BurstHits * 100.0 / BurstShots : 0;
        public double SprayAccPct => SprayShots > 0 ? SprayHits * 100.0 / SprayShots : 0;
        public double? AvgTtdMs => TtdCount > 0 ? TtdSum / TtdCount : null;
        public double? AvgCrosshairErrDeg => ChErrCount > 0 ? ChErrSum / ChErrCount : null;
        public double? AvgCrosshairPitchDeg => ChErrCount > 0 ? ChPitchSum / ChErrCount : null;
        public double OpeningWr => (OpeningWins + OpeningLosses) > 0 ? OpeningWins * 100.0 / (OpeningWins + OpeningLosses) : 0;
        public double OpeningInvolvementPct => (OpeningWins + OpeningLosses) * 100.0 / R;
        public double TradePct => Kills > 0 ? TradeKills * 100.0 / Kills : 0;
        // Excludes 1vX last-alive deaths where trading is physically impossible
        public double UntradedDeathPct => TradeableDeaths > 0
            ? Math.Clamp(TradeableDeaths - DeathsTraded, 0, TradeableDeaths) * 100.0 / TradeableDeaths
            : 0;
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
        bool anyV2 = list.Any(x => x.HasV2Telemetry);
        foreach (var s in list)
        {
            a.Rounds += s.RoundsPlayed;
            a.Kills += s.Kills;
            a.Deaths += s.Deaths;
            int tradeable = s.HasV2Telemetry
                ? s.TradeableDeaths
                : Math.Max(0, s.Deaths - Math.Max(0, s.ClutchesAttempted - s.ClutchesWon));
            a.TradeableDeaths += tradeable;
            a.Assists += s.Assists;
            a.Headshots += s.Headshots;
            a.Damage += s.TotalDamage;
            a.KastRounds += s.KastRounds;
            a.OpeningWins += s.OpeningWins;
            a.OpeningLosses += s.OpeningLosses;
            if (s.SideT != null) a.TOpeningWins += s.SideT.OpeningWins;
            if (s.SideCt != null) a.CtOpeningLosses += s.SideCt.OpeningLosses;
            a.TradeKills += s.TradeKills;
            a.DeathsTraded += s.DeathsTraded;
            a.ClutchesAttempted += s.ClutchesAttempted;
            a.ClutchesWon += s.ClutchesWon;
            a.FlashesThrown += s.FlashesThrown;
            a.EnemiesFlashed += s.EnemiesFlashed;
            a.FlashAssists += s.FlashAssists;
            a.SmokesThrown += s.SmokesThrown;
            a.EnemyFlashS += s.EnemyFlashS;
            a.TeamFlashes += s.TeamFlashes;
            a.TeamFlashS += s.TeamFlashS;
            a.HeDmg += s.HeDamage;
            a.FireDmg += s.FireDamage;
            a.UnusedUtilOnDeath += s.UnusedUtilOnDeath;
            a.EarlyUnusedUtilOnDeath += s.EarlyUnusedUtilOnDeath;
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
            if (!anyV2 || s.HasV2Telemetry)
            {
                a.TtdSum += s.TtdMsSum;
                a.TtdCount += s.TtdCount;
                a.ChErrSum += s.CrosshairErrDegSum;
                a.ChPitchSum += s.CrosshairPitchErrDegSum;
                a.ChErrCount += s.CrosshairErrCount;
            }
            a.CloseK += s.RangeClose.Kills; a.CloseD += s.RangeClose.Deaths; a.CloseDmg += s.RangeClose.Damage;
            a.MidK += s.RangeMid.Kills; a.MidD += s.RangeMid.Deaths; a.MidDmg += s.RangeMid.Damage;
            a.LongK += s.RangeLong.Kills; a.LongD += s.RangeLong.Deaths; a.LongDmg += s.RangeLong.Damage;
            a.RatingSum += s.Rating > 0 ? s.Rating : ComputeLocalRating(s);

            foreach (var w in s.Weapons)
            {
                if (CoachingTelemetryAccumulator.IsBodyTargetWeapon(w.Weapon))
                {
                    a.BodyWeaponShots += w.Shots;
                    a.BodyWeaponHits += w.Hits;
                    a.BodyWeaponKills += w.Kills;
                }
                else
                {
                    a.HsEligibleKills += w.Kills;
                    a.HsEligibleHeadshots += w.Headshots;
                }
            }

            if (s.Discipline != null)
            {
                var d = s.Discipline;
                a.Disc.GreedyRepeeks += d.GreedyRepeeks;
                a.Disc.SwungAfterKill += d.SwungAfterKill;
                a.Disc.CaughtUtilDeaths += d.CaughtUtilDeaths;
                a.Disc.CaughtKnifeDeaths += d.CaughtKnifeDeaths;
                a.Disc.CaughtC4Deaths += d.CaughtC4Deaths;
                a.Disc.BadReloadDeaths += d.BadReloadDeaths;
                a.Disc.EarlyCrouchShots += d.EarlyCrouchShots;
                a.Disc.EarlyRifleShots += d.EarlyRifleShots;
                a.Disc.Bullet1HitLost += d.Bullet1HitLost;
                a.Disc.ManUpDeaths += d.ManUpDeaths;
                a.Disc.PostPlantTDeaths += d.PostPlantTDeaths;
                a.Disc.Saves += d.Saves;
                a.Disc.SelfFlashes += d.SelfFlashes;
                a.Disc.SelfBlindDeaths += d.SelfBlindDeaths;
                a.Disc.H1Rounds += d.H1Rounds; a.Disc.H1Damage += d.H1Damage; a.Disc.H1Kills += d.H1Kills; a.Disc.H1Deaths += d.H1Deaths;
                a.Disc.H2Rounds += d.H2Rounds; a.Disc.H2Damage += d.H2Damage; a.Disc.H2Kills += d.H2Kills; a.Disc.H2Deaths += d.H2Deaths;
            }
        }
        return a;
    }

    private static List<CoachScoreCard> ComputeScores(Agg a)
    {
        int Clamp100(double v) => (int)Math.Round(Math.Clamp(v, 0, 100));

        // 1) AIM: Weapon-role-aware (doesn't punish AWP/Shotgun body kills) + initial-shot BurstAcc (orthogonal to Spray)
        double bodyHitPct = a.BodyWeaponShots > 0 ? a.BodyWeaponHits * 100.0 / a.BodyWeaponShots : 45.0;
        double bodyEquivHs = Math.Clamp(bodyHitPct * 0.96, 26.0, 64.0);
        double effectiveHs = a.HsEligibleKills > 0
            ? a.RifleHsPct * (1.0 - a.BodyWeaponShare) + bodyEquivHs * a.BodyWeaponShare
            : (a.BodyWeaponKills > 0 ? bodyEquivHs : a.HsPct);
        double initialAcc = a.BurstShots >= 12 ? a.BurstAccPct : a.AccuracyPct;
        double aimBase = effectiveHs * 0.78 + initialAcc * 1.25;
        if (a.AvgCrosshairErrDeg.HasValue) aimBase += Math.Clamp((14.0 - a.AvgCrosshairErrDeg.Value) * 2.2, -16, 21);
        if (a.AvgTtdMs.HasValue) aimBase += Math.Clamp((600.0 - a.AvgTtdMs.Value) / 18.0, -16, 17);

        // 2) MOVEMENT: Curved around CS2 counter-strafe thresholds + crouch-commit & knife-out discipline
        double cs = a.CounterStrafePct;
        double moveBase = cs <= 65.0 ? cs * 0.83 : 54.0 + (cs - 65.0) * 1.65;
        double earlyCrouchPct = a.Disc.EarlyRifleShots >= 20 ? a.Disc.EarlyCrouchShots * 100.0 / a.Disc.EarlyRifleShots : 0;
        double knifeDeathPct = a.Deaths >= 8 ? a.Disc.CaughtKnifeDeaths * 100.0 / a.Deaths : 0;
        moveBase -= Math.Clamp((earlyCrouchPct - 60.0) * 0.35, 0, 8.0);
        moveBase -= Math.Clamp(knifeDeathPct * 1.2, 0, 7.0);
        int movementScore = Clamp100(moveBase);

        // 3) SPRAY: Sustained bullet 4+ hit rate + burst-to-spray transition + first-hit duel conversion
        double sprayBase = a.SprayAccPct * 2.85 + a.BurstAccPct * 0.45;
        int firstHitDuels = a.Kills + a.Disc.Bullet1HitLost;
        if (firstHitDuels >= 8)
        {
            double convPct = a.Kills * 100.0 / firstHitDuels;
            sprayBase += Math.Clamp((convPct - 68.0) * 0.4, -10.0, 8.0);
        }
        int sprayScore = Clamp100(sprayBase);

        // 4) UTILITY: Normalized per 24 rounds (fair across 14-round stomps & 36-round OTs) + credits smokes & flash assists
        double s24 = a.Scale24;
        double enemyBlind24 = a.EnemyFlashS * s24;
        double teamBlind24 = a.TeamFlashS * s24;
        double utilDmg24 = (a.HeDmg + a.FireDmg) * s24;
        double smokes24 = a.SmokesThrown * s24;
        double flashAssists24 = a.FlashAssists * s24;
        int utilScore = Clamp100(
            32.0 +
            Math.Min(24.0, enemyBlind24 * 1.55) +
            Math.Min(22.0, utilDmg24 * 0.22) +
            Math.Min(12.0, smokes24 * 0.85) +
            Math.Min(12.0, flashAssists24 * 3.8) +
            Math.Min(10.0, (a.EnemiesFlashed / Math.Max(1.0, a.FlashesThrown)) * 7.5) -
            teamBlind24 * 4.2 -
            a.UnusedUtilPerDeath * 7.5);

        // 5) OPENING: Neutral 65 prior at 0 duels (never 80+ emerald with 0 duels!), rewards high entry volume + T entries
        int opTotal = a.OpeningWins + a.OpeningLosses;
        double smoothedOpWr = (a.OpeningWins + 3.0) / (opTotal + 6.0) * 100.0;
        double opBase = 65.0 + (smoothedOpWr - 50.0) * 1.35;
        if (opTotal >= 4)
        {
            double invBonus = Math.Clamp((a.OpeningInvolvementPct - 18.0) * 0.45, -4.0, 7.0);
            if (smoothedOpWr >= 47.0 || invBonus < 0) opBase += invBonus;
            if (a.TOpeningWins >= 3) opBase += Math.Min(4.0, (a.TOpeningWins * s24) * 0.6);
        }
        int openingScore = Clamp100(opBase);

        // 6) TEAMPLAY: KAST + per-24-round trade kills & flash assists - tradeable-only untraded death penalty
        double tradeKills24 = a.TradeKills * s24;
        int teamplayScore = Clamp100(
            a.KastPct * 0.98 +
            Math.Min(13.0, tradeKills24 * 3.0) +
            Math.Min(6.0, flashAssists24 * 1.8) -
            Math.Max(0, a.UntradedDeathPct - 58.0) * 0.55);

        string aimPrimary = a.BodyWeaponShare >= 0.25 && a.HsEligibleKills > 0
            ? string.Create(CultureInfo.InvariantCulture, $"{a.RifleHsPct:0}% rifle HS")
            : string.Create(CultureInfo.InvariantCulture, $"{a.HsPct:0}% HS");
        string aimDetail = a.AvgTtdMs.HasValue
            ? string.Create(CultureInfo.InvariantCulture, $"{a.AvgTtdMs:0}ms TTD · {initialAcc:0}% burst")
            : string.Create(CultureInfo.InvariantCulture, $"{initialAcc:0}% burst · {a.AccuracyPct:0}% acc");

        return
        [
            new("aim", "Aim", Clamp100(aimBase), null, aimPrimary, aimDetail),
            new("movement", "Movement", movementScore, null,
                string.Create(CultureInfo.InvariantCulture, $"{a.CounterStrafePct:0}%"),
                "Stopped precision shots"),
            new("spray", "Spray", sprayScore, null,
                string.Create(CultureInfo.InvariantCulture, $"{a.SprayAccPct:0}%"),
                firstHitDuels >= 6
                    ? string.Create(CultureInfo.InvariantCulture, $"{a.Kills * 100.0 / firstHitDuels:0}% finish · {a.SprayKills} spray K")
                    : string.Create(CultureInfo.InvariantCulture, $"Burst {a.BurstAccPct:0}% · {a.SprayKills} spray K")),
            new("utility", "Utility", utilScore, null,
                string.Create(CultureInfo.InvariantCulture, $"{utilDmg24:0} dmg/24r"),
                string.Create(CultureInfo.InvariantCulture, $"{enemyBlind24:0.0}s blind · {a.SmokesThrown} smk")),
            new("opening", "Opening", openingScore, null,
                string.Create(CultureInfo.InvariantCulture, $"{a.OpeningWr:0}% WR"),
                string.Create(CultureInfo.InvariantCulture, $"{a.OpeningWins}W/{a.OpeningLosses}L · {a.OpeningInvolvementPct:0}% rds")),
            new("teamplay", "Teamplay", teamplayScore, null,
                string.Create(CultureInfo.InvariantCulture, $"{a.KastPct:0}% KAST"),
                string.Create(CultureInfo.InvariantCulture, $"{a.TradeKills} trades · {a.UntradedDeathPct:0}% untraded")),
        ];
    }

    private static List<CoachWeakSpot> DiagnoseWeakSpots(
        Agg a,
        IReadOnlyList<CoachMapSummary> maps,
        DisciplineStats disc,
        CoachSideSummary? sideCt,
        CoachSideSummary? sideT,
        IReadOnlyList<CoachSessionFatiguePoint> fatigue,
        EconBandStats? antiEco,
        int cfDeaths,
        double? firstHitConvPct)
    {
        var spots = new List<(int Priority, CoachWeakSpot Spot)>();
        double s24 = a.Scale24;

        if (a.RifleStrafe >= 16 && a.CounterStrafePct < 75.0)
        {
            string sev = a.CounterStrafePct < 60.0 ? "critical" : "warn";
            spots.Add((sev == "critical" ? 100 : 80, new CoachWeakSpot(
                "counter_strafe",
                "Shots fired while moving",
                sev,
                string.Create(CultureInfo.InvariantCulture, $"{a.CounterStrafePct:0.0}% stopped"),
                "Target ≥ 78%",
                "Precision rifle/sniper opening shots are firing above the 34% accuracy speed cap (34 u/s scoped AWP, ~73 u/s AK). Tap the opposite strafe key before bullet 1.",
                [ToDrill(WorkshopCatalog.CsStatsTraining), ToDrill(WorkshopCatalog.AimRush)])));
        }

        if (a.AvgCrosshairErrDeg.HasValue && a.ChErrCount >= 8 && a.AvgCrosshairErrDeg.Value > 9.5)
        {
            string pitchNote = a.AvgCrosshairPitchDeg is < -2.0
                ? " Crosshair sits below head level."
                : a.AvgCrosshairPitchDeg is > 2.0
                    ? " Crosshair sits above head level."
                    : "";
            string sev = a.AvgCrosshairErrDeg.Value > 13.5 ? "critical" : "warn";
            spots.Add((sev == "critical" ? 95 : 75, new CoachWeakSpot(
                "crosshair_placement",
                "Wide pre-aim correction",
                sev,
                string.Create(CultureInfo.InvariantCulture, $"{a.AvgCrosshairErrDeg.Value:0.0}° off"),
                "Target ≤ 8.0°",
                $"Opening bullets require large flicks onto visible targets.{pitchNote} Hold wider off wall corners so enemies walk into your crosshair.",
                [ToDrill(WorkshopCatalog.YpracHub), ToDrill(WorkshopCatalog.CsStatsTraining)])));
        }

        if (a.AvgTtdMs.HasValue && a.TtdCount >= 8 && a.AvgTtdMs.Value > 560.0)
        {
            string sev = a.AvgTtdMs.Value > 680.0 ? "critical" : "warn";
            spots.Add((sev == "critical" ? 90 : 70, new CoachWeakSpot(
                "ttd",
                "Slow time-to-damage",
                sev,
                string.Create(CultureInfo.InvariantCulture, $"{a.AvgTtdMs.Value:0} ms"),
                "Target ≤ 520 ms",
                "Too much time passes between spotting an aware enemy and landing your first hit. Warm up micro-adjustments on moving bots.",
                [ToDrill(WorkshopCatalog.FastAimReflex), ToDrill(WorkshopCatalog.AimBotz)])));
        }

        if (a.SprayShots >= 20 && a.SprayAccPct < 24.0)
        {
            string sev = a.SprayAccPct < 17.0 ? "critical" : "warn";
            spots.Add((sev == "critical" ? 85 : 68, new CoachWeakSpot(
                "spray_control",
                "Low spray accuracy (bullet 4+)",
                sev,
                string.Create(CultureInfo.InvariantCulture, $"{a.SprayAccPct:0.0}% hit"),
                "Target ≥ 26%",
                "Combat shots after bullet 3 drift off target. Drill the first 10 bullets of AK-47 and M4 on Recoil Master.",
                [ToDrill(WorkshopCatalog.RecoilMaster), ToDrill(WorkshopCatalog.AimRush)])));
        }

        if (disc.Bullet1HitLost >= 5 && firstHitConvPct is < 62.0)
        {
            spots.Add((firstHitConvPct.Value < 50.0 ? 84 : 67, new CoachWeakSpot(
                "duel_conversion",
                "Losing duels after landing first hit",
                firstHitConvPct.Value < 50.0 ? "critical" : "warn",
                string.Create(CultureInfo.InvariantCulture, $"{firstHitConvPct.Value:0}% converted"),
                "Target ≥ 68%",
                $"You tagged the enemy first and still lost the duel {disc.Bullet1HitLost} times. Pull down earlier on bullets 2–5 instead of resetting aim mid-fight.",
                [ToDrill(WorkshopCatalog.RecoilMaster), ToDrill(WorkshopCatalog.FiveEAimHub)])));
        }

        double teamBlind24 = a.TeamFlashS * s24;
        if (teamBlind24 >= 2.2)
        {
            spots.Add((78, new CoachWeakSpot(
                "team_flash",
                "Heavy team flashing",
                teamBlind24 >= 4.2 ? "critical" : "warn",
                string.Create(CultureInfo.InvariantCulture, $"{teamBlind24:0.0}s / 24r"),
                "Target ≤ 1.6s / 24r",
                "Flashes are blinding teammates in front of you. Throw high pop-flashes behind their sightlines or call the flash 1s early.",
                [ToDrill(WorkshopCatalog.YpracHub)])));
        }

        if (a.UnusedUtilPerDeath >= 1.3 && a.Deaths >= 10)
        {
            string earlyNote = a.EarlyUnusedUtilOnDeath >= 4
                ? $" ({a.EarlyUnusedUtilOnDeath} nades lost on early 5v5/4v5 deaths)"
                : "";
            spots.Add((62, new CoachWeakSpot(
                "unused_util",
                "Dying with unused utility",
                "warn",
                string.Create(CultureInfo.InvariantCulture, $"{a.UnusedUtilPerDeath:0.0} nades / death"),
                "Target ≤ 1.0",
                $"Spend early smokes, HEs, or molotovs before taking dry duels{earlyNote}, or buy fewer nades on aggressive peeks.",
                [ToDrill(WorkshopCatalog.YpracHub)])));
        }

        if ((a.OpeningWins + a.OpeningLosses) >= 6 && a.OpeningWr < 45.0)
        {
            string ctGiveaway = a.CtOpeningLosses >= 4 && a.CtOpeningLosses * 2 > a.OpeningLosses
                ? " Most opening losses are on CT side — stop dry-peeking when you already hold the site."
                : " Avoid dry-peeking common AWP/anchor angles; ask for an entry pop-flash.";
            spots.Add((72, new CoachWeakSpot(
                "opening_duels",
                "Losing opening duels",
                a.OpeningWr < 36.0 ? "critical" : "warn",
                string.Create(CultureInfo.InvariantCulture, $"{a.OpeningWr:0}% WR"),
                "Target ≥ 50%",
                ctGiveaway.Trim(),
                [ToDrill(WorkshopCatalog.YpracHub), ToDrill(WorkshopCatalog.AimRush)])));
        }

        // Only flag headshot % on non-AWP/non-shotgun weapon kills so AWPers are never misdiagnosed!
        double checkHsPct = a.HsEligibleKills >= 8 ? a.RifleHsPct : (a.BodyWeaponShare < 0.25 ? a.HsPct : 100.0);
        int checkHsKills = a.HsEligibleKills >= 8 ? a.HsEligibleKills : a.Kills;
        if (checkHsPct < 38.0 && checkHsKills >= 10)
        {
            spots.Add((64, new CoachWeakSpot(
                "headshot_pct",
                "Low rifle / pistol headshot rate",
                "warn",
                string.Create(CultureInfo.InvariantCulture, $"{checkHsPct:0.0}% HS"),
                "Target ≥ 44%",
                "Rifle and pistol kills are finishing on the body instead of the head. Practice strict 2-bullet head-level bursts.",
                [ToDrill(WorkshopCatalog.AimBotz), ToDrill(WorkshopCatalog.FiveEAimHub)])));
        }

        if (a.TradeableDeaths >= 12 && a.UntradedDeathPct > 74.0)
        {
            spots.Add((58, new CoachWeakSpot(
                "untraded_deaths",
                "Isolated untraded deaths",
                "warn",
                string.Create(CultureInfo.InvariantCulture, $"{a.UntradedDeathPct:0}% untraded"),
                "Target ≤ 68%",
                "Excludes 1vX clutch deaths: teammates were alive when you died, yet couldn't refrag within 5s. Swing within trade spacing.",
                [ToDrill(WorkshopCatalog.AimRush)])));
        }

        double cfPct = a.Deaths > 0 ? cfDeaths * 100.0 / a.Deaths : 0;
        if (cfDeaths >= 6 && cfPct >= 32.0)
        {
            spots.Add((63, new CoachWeakSpot(
                "crossfire_exposure",
                "Swinging into 2+ enemy crossfires",
                cfPct >= 42.0 ? "critical" : "warn",
                string.Create(CultureInfo.InvariantCulture, $"{cfPct:0}% of deaths"),
                "Target ≤ 26%",
                "Nearly a third of your deaths involve taking damage from 2+ enemies within 2.5s. Slice angles thinner or smoke off one lane.",
                [ToDrill(WorkshopCatalog.YpracHub)])));
        }

        if (antiEco != null && antiEco.Deaths >= 4)
        {
            double aeKd = antiEco.Kills / (double)antiEco.Deaths;
            if (aeKd < 1.5)
            {
                spots.Add((65, new CoachWeakSpot(
                    "anti_eco_throws",
                    "Donating rifles against eco pistols",
                    aeKd < 1.0 ? "critical" : "warn",
                    string.Create(CultureInfo.InvariantCulture, $"{aeKd:0.00} anti-eco K/D"),
                    "Target ≥ 2.00 K/D",
                    $"Died {antiEco.Deaths}x with full rifles against sub-$2000 eco gear. Keep long-range angles and clear close corners with utility.",
                    [ToDrill(WorkshopCatalog.AimRush)])));
            }
        }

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
                "You re-peeked the same angle after getting a pick. Reposition right after kill 1 and force them to clear two spots.",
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
                "Resist habit-reloading with 10+ bullets left. Ten rifle bullets is enough for 2 kills — tuck behind hard cover first.",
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
                $"Died {disc.CaughtUtilDeaths}x holding nades, {disc.CaughtKnifeDeaths}x knife, {disc.CaughtC4Deaths}x C4. Clear danger angles or step behind cover before switching.",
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
                "You crouch on bullets 1–2, making your head an easy stationary target. Fire bullets 1–3 standing so you can strafe out.",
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
                "Too many deaths happen while your team is up 5v4 or 4v3. Pair up in crossfires so any death is instantly traded.",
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
                        ? "CT ADR lags behind T side. Hold survivable fall-back angles, spend incendiary/smoke early, and fight with your rotator."
                        : "T ADR lags behind CT side. Stop dry-swinging anchors; clear close corners with molotovs and swing off teammate flashes.",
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
                    $"Output drops by {(g1.AvgAdr - late.AvgAdr):0.0} ADR by {late.GameNum} in continuous 3h sessions. Take a 15-minute reset before queueing again.",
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
                "Nothing stands out as a major leak here. Run a short warm-up and keep expanding map utility lineups.",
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
                    Math.Round(Math.Min(100.0, w.Shots > 0 ? w.Hits * 100.0 / w.Shots : 0), 1),
                    Math.Round(w.Kills > 0 ? w.Headshots * 100.0 / w.Kills : 0, 1),
                    Math.Round(Math.Min(100.0, w.SprayShots > 0 ? w.SprayHits * 100.0 / w.SprayShots : 0), 1),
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
