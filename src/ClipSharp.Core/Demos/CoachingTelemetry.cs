using DemoFile;
using DemoFile.Game.Cs;

namespace ClipSharp.Core.Demos;

/// <summary>
/// Single-pass Tier 1 + Tier 2 telemetry accumulator attached inside <see cref="DemoAnalyzer.ParseAsync"/>.
/// Filters freeze-time, post-round mag-dumps, and non-combat prop/smoke spam; tracks scoped/precision
/// counter-strafing, crouch-aware per-target pre-aim, 2-tick visibility TTD with trigger-discipline
/// filtering, live dollar equipment contexts, tradeable deaths, and clutch saves.
/// </summary>
internal sealed class CoachingTelemetryAccumulator
{
    private enum RoundPhase { Freeze, Live, PostRound }

    private sealed class PendingShot
    {
        public int BulletIndex;
        public bool IsSpray;
        public bool IsBlind;
        public bool EvalStrafe;
        public bool ProperStrafe;
        public bool IsPrimaryRifleOrSniper;
        public bool EvalEarlyCrouch;
        public bool EarlyCrouched;
    }

    private sealed class ActiveBurst
    {
        public string Weapon = "";
        public int LastTick;
        public int BulletIndex;
        public bool LastProperStrafe;
        public SprayTrack? Track;
        public bool InCombat;
        public readonly List<PendingShot> Pending = new(16);
    }

    private const double TradeWindowS = 5.0;
    private const double BurstGapS = 0.28;
    private const double TtdWindowS = 1.6;
    private const double UnitsPerMeter = 39.37;
    private const int MaxSprayBullets = 15;
    internal const double TtdMinMs = 150.0; // Human visual reaction floor; excludes prefires & late SpottedByMask flips
    private const double TtdMaxMs = 1800.0;
    private const double TtdUnawareMaxMs = 850.0;
    private const double SpottedCadenceHalfMs = 100.0; // Server m_bSpottedByMask updates on a ~200ms radar cadence
    private const double TtdMaxDistM = 65.0;
    private const double Cos55Deg = 0.573576436; // cos(55 deg)
    private const double Cos35Deg = 0.819152044; // cos(35 deg)
    private const double Cos16Deg = 0.961261696; // cos(16 deg)
    internal const int MaxHeatPointsPerPlayer = 180;
    private const int BadReloadMinClip = 10;
    private const float MaxStillInaccuracy = 0.0005f; // game value is 0 when stopped; allows for rounding only
    private const int PoseHistorySize = 16; // 16 * 2 ticks = 32 ticks (~500ms) rolling pre-flick aim history

    private readonly record struct PoseSample(int Tick, float X, float Y, float EyeZ, float Pitch, float Yaw);

    private readonly Dictionary<ulong, PlayerMatchStats> _stats = new();
    private readonly Dictionary<ulong, Dictionary<string, WeaponCoachingStats>> _weapons = new();
    private readonly Dictionary<ulong, int> _playerTeam = new();
    private readonly Dictionary<ulong, int> _roundEquip = new();
    private readonly Dictionary<ulong, ActiveBurst> _bursts = new();
    private readonly Dictionary<ulong, Queue<PoseSample>> _poseHist = new();
    private readonly Dictionary<(ulong Shooter, ulong Target), (int Tick, float ErrDeg, float PitchDeg)> _lastShotAimByPair = new();
    private readonly Dictionary<(ulong Viewer, ulong Enemy), (int Tick, bool EnemyUnaware, float PreAimDeg, float PreAimPitchDeg)> _spottedStartTick = new();
    private readonly Dictionary<(ulong Attacker, ulong Victim), int> _lastHitTick = new();
    private readonly Dictionary<ulong, int> _lastCombatTick = new();
    private readonly Dictionary<ulong, int> _lastHitShotTick = new();
    private readonly Dictionary<uint, (int Tick, float Inaccuracy)> _lastBulletByPawn = new();

    private readonly AimReviewTracker _aim = new();

    private RoundPhase _roundPhase = RoundPhase.Freeze;
    private int _lastVisSampleTick = -100;

    // Per-round transient state
    private int _roundNum;
    private bool _roundOpeningRecorded;
    private readonly HashSet<ulong> _roundParticipants = new();
    private readonly HashSet<ulong> _roundAlive = new();
    private readonly HashSet<ulong> _roundKast = new();
    private readonly List<(ulong Victim, ulong Killer, int Team, int Tick)> _roundDeaths = new();
    private readonly Dictionary<ulong, int> _teamDeathsInRound = new();
    private readonly Dictionary<ulong, int> _deathTickByVictim = new();
    private readonly Dictionary<ulong, List<(ulong Attacker, int Tick)>> _recentDamagers = new();
    private readonly Dictionary<ulong, int> _lastKillTick = new();
    private readonly Dictionary<ulong, (int Tick, float X, float Y, float Yaw, string Weapon, bool WasPeeking, bool MovedAway, bool RepeekedBack)> _lastKillCtx = new();
    private readonly Dictionary<ulong, int> _lastFireAfterKillTick = new();
    private readonly Dictionary<ulong, (int Tick, int Clip)> _lastReload = new();
    private readonly Dictionary<ulong, int> _selfBlindUntilTick = new();
    private readonly Dictionary<ulong, int> _anyBlindUntilTick = new();
    private bool _roundBombPlanted;
    private int _lastTotalRounds;

    private static DisciplineStats GetDisc(PlayerMatchStats s) => s.Discipline ??= new DisciplineStats();

    private static SideMatchStats GetSide(PlayerMatchStats s, int team) =>
        team == 3 ? (s.SideCt ??= new SideMatchStats()) : (s.SideT ??= new SideMatchStats());

    private static EconBandStats GetLegacyOppEcon(PlayerMatchStats s, int oppEquip)
    {
        if (oppEquip < 2000) return s.EconEco ??= new EconBandStats();
        if (oppEquip < 3900) return s.EconForce ??= new EconBandStats();
        return s.EconFull ??= new EconBandStats();
    }

    private EconBandStats GetContextEcon(PlayerMatchStats s, int selfEquip, int oppEquip)
    {
        if (_roundNum is 1 or 13)
            return s.EconPistol ??= new EconBandStats();
        if (selfEquip >= 3200 && oppEquip > 0 && oppEquip < 2000)
            return s.EconAntiEco ??= new EconBandStats();
        if (selfEquip > 0 && selfEquip < 2000 && oppEquip >= 2600)
            return s.EconHero ??= new EconBandStats();
        return s.EconGun ??= new EconBandStats();
    }

    private static void AddHeatPoint(
        PlayerMatchStats s,
        float x,
        float y,
        string kind,
        int side,
        int round = 0,
        string? weapon = null,
        bool headshot = false,
        float? otherX = null,
        float? otherY = null,
        int? distM = null,
        string? reason = null,
        string? tip = null,
        string? heldWeapon = null,
        float? z = null,
        int? tick = null)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) return;
        var list = s.HeatPoints ??= new List<MapHeatPoint>(32);
        if (list.Count >= MaxHeatPointsPerPlayer) return;
        int? ox = otherX.HasValue && float.IsFinite(otherX.Value) ? (int)Math.Round(otherX.Value) : null;
        int? oy = otherY.HasValue && float.IsFinite(otherY.Value) ? (int)Math.Round(otherY.Value) : null;
        int? zi = z.HasValue && float.IsFinite(z.Value) ? (int)Math.Round(z.Value) : null;
        list.Add(new MapHeatPoint((int)Math.Round(x), (int)Math.Round(y), kind, side, round, weapon, headshot, ox, oy, distM, reason, tip, heldWeapon, zi, tick));
    }

    private int GetLiveEquipValue(CCSPlayerController? p)
    {
        if (p == null) return 0;
        try
        {
            var pawn = p.PlayerPawn;
            if (pawn != null)
            {
                if (pawn.CurrentEquipmentValue > 0) return pawn.CurrentEquipmentValue;
                if (pawn.FreezetimeEndEquipmentValue > 0) return pawn.FreezetimeEndEquipmentValue;
                if (pawn.RoundStartEquipmentValue > 0) return pawn.RoundStartEquipmentValue;
            }
        }
        catch { }
        return p.SteamID != 0 && _roundEquip.TryGetValue(p.SteamID, out var cached) ? cached : 0;
    }

    private PlayerMatchStats GetOrCreate(ulong sid, string? name = null)
    {
        if (!_stats.TryGetValue(sid, out var s))
        {
            s = new PlayerMatchStats { SteamId64 = sid, PlayerName = name ?? "", HasV2Telemetry = true };
            _stats[sid] = s;
        }
        else
        {
            s.HasV2Telemetry = true;
            if (!string.IsNullOrWhiteSpace(name))
                s.PlayerName = name;
        }
        return s;
    }

    private static SprayBulletStat GetSprayBucket(WeaponCoachingStats ws, int bulletIdx)
    {
        var list = ws.SprayBuckets ??= new List<SprayBulletStat>(MaxSprayBullets);
        for (int i = 0; i < list.Count; i++)
            if (list[i].Bullet == bulletIdx) return list[i];
        var stat = new SprayBulletStat { Bullet = bulletIdx };
        list.Add(stat);
        return stat;
    }

    private WeaponCoachingStats GetWeapon(ulong sid, string weapon)
    {
        if (!_weapons.TryGetValue(sid, out var dict))
        {
            dict = new Dictionary<string, WeaponCoachingStats>(StringComparer.OrdinalIgnoreCase);
            _weapons[sid] = dict;
        }
        if (!dict.TryGetValue(weapon, out var ws))
        {
            ws = new WeaponCoachingStats { Weapon = weapon };
            dict[weapon] = ws;
        }
        return ws;
    }

    public void ResetMatch()
    {
        _stats.Clear();
        _weapons.Clear();
        _playerTeam.Clear();
        _roundEquip.Clear();
        _bursts.Clear();
        _lastShotAimByPair.Clear();
        _spottedStartTick.Clear();
        _lastHitTick.Clear();
        _lastCombatTick.Clear();
        _lastHitShotTick.Clear();
        _lastBulletByPawn.Clear();
        _aim.Reset();
        _roundPhase = RoundPhase.Freeze;
        _lastVisSampleTick = -100;
        _roundNum = 0;
        _lastTotalRounds = 0;
        ResetRoundState();
    }

    private void ResetRoundState()
    {
        FlushAllBursts();
        _aim.EndRound();
        _roundOpeningRecorded = false;
        _roundParticipants.Clear();
        _roundAlive.Clear();
        _roundKast.Clear();
        _roundDeaths.Clear();
        _teamDeathsInRound.Clear();
        _deathTickByVictim.Clear();
        _recentDamagers.Clear();
        _lastKillTick.Clear();
        _lastKillCtx.Clear();
        _lastFireAfterKillTick.Clear();
        _lastReload.Clear();
        _selfBlindUntilTick.Clear();
        _anyBlindUntilTick.Clear();
        _roundEquip.Clear();
        _roundBombPlanted = false;
        _roundPhase = RoundPhase.Freeze;
        _lastVisSampleTick = -100;
        _spottedStartTick.Clear();
        _lastShotAimByPair.Clear();
        _poseHist.Clear();
        _lastHitTick.Clear();
        _lastCombatTick.Clear();
        _lastHitShotTick.Clear();
        _bursts.Clear();
    }

    private void FlushAllBursts()
    {
        foreach (var (sid, b) in _bursts)
            EndBurst(sid, b);
        _bursts.Clear();
    }

    /// <summary>
    /// Flushes a finished burst. The spray pattern is only recorded here, because a later hit can show
    /// that earlier bullets were already aimed at another enemy.
    /// </summary>
    private void EndBurst(ulong sid, ActiveBurst b)
    {
        FlushBurst(sid, b);
        if (!b.InCombat || b.Track == null) return;

        var ws = GetWeapon(sid, b.Weapon);
        foreach (var (bulletIdx, dPitch, dYaw) in b.Track.Resolve())
        {
            if (Math.Abs(dPitch) > 22.0 || Math.Abs(dYaw) > 22.0) continue;
            var bucket = GetSprayBucket(ws, bulletIdx);
            bucket.Samples++;
            bucket.DPitchSum += dPitch;
            bucket.DYawSum += dYaw;
        }
        b.Track = null;
    }

    private void FlushBurst(ulong sid, ActiveBurst b)
    {
        if (b.Pending.Count == 0) return;
        var s = GetOrCreate(sid);
        if (!b.InCombat)
        {
            s.SpamShots += b.Pending.Count;
            b.Pending.Clear();
            return;
        }

        var ws = GetWeapon(sid, b.Weapon);
        for (int i = 0; i < b.Pending.Count; i++)
        {
            var p = b.Pending[i];
            s.ShotsFired++;
            ws.Shots++;

            if (!p.IsBlind)
            {
                if (p.IsSpray) { s.SprayShots++; ws.SprayShots++; }
                else s.BurstShots++;
            }

            if (p.EvalStrafe)
            {
                s.StrafeEligibleShots++;
                ws.StrafeEligibleShots++;
                if (p.ProperStrafe)
                {
                    s.ProperStrafeShots++;
                    ws.ProperStrafeShots++;
                }
                if (p.IsPrimaryRifleOrSniper)
                {
                    s.RifleStrafeShots++;
                    if (p.ProperStrafe) s.RifleProperStrafeShots++;
                }
            }

            if (p.EvalEarlyCrouch)
            {
                var d = GetDisc(s);
                d.EarlyRifleShots++;
                if (p.EarlyCrouched) d.EarlyCrouchShots++;
            }
        }
        b.Pending.Clear();
    }

    public void OnRoundStart()
    {
        FlushAllBursts();
        _roundNum++;
        ResetRoundState();
    }

    /// <summary>
    /// Samples server-reported line-of-sight visibility (<c>EntitySpottedState.SpottedByMask</c>)
    /// every 2 ticks during active play using fast 3D forward dot-products for Leetify-style TTD.
    /// </summary>
    public void OnVisibilityTick(IEnumerable<CCSPlayerController> playersEnum, int tick, double tickRate)
    {
        if (_roundPhase != RoundPhase.Live || tick - _lastVisSampleTick < 2) return;
        _lastVisSampleTick = tick;
        var players = playersEnum as IReadOnlyList<CCSPlayerController> ?? playersEnum.ToList();

        int repeekWindowTicks = (int)Math.Ceiling(3.0 * Math.Max(1, tickRate));
        for (int i = 0; i < players.Count; i++)
        {
            var viewer = players[i];
            if (viewer == null || viewer.SteamID == 0 || !viewer.PawnIsAlive) continue;
            int vTeam = (int)viewer.TeamNum;
            if (vTeam is not (2 or 3)) continue;
            int vSlot = (int)viewer.EntityIndex.Value - 1;
            if (vSlot is < 0 or >= 64) continue;
            var vp = viewer.PlayerPawn;
            if (vp == null) continue;
            var vOrig = vp.Origin;

            // Track post-kill disengage -> re-peek movement pattern for up to 3s after a kill
            if (_lastKillCtx.TryGetValue(viewer.SteamID, out var kctx) && tick - kctx.Tick <= repeekWindowTicks)
            {
                double kdx = vOrig.X - kctx.X;
                double kdy = vOrig.Y - kctx.Y;
                double kDist = Math.Sqrt(kdx * kdx + kdy * kdy);
                if (!kctx.MovedAway && kDist >= 95.0)
                    _lastKillCtx[viewer.SteamID] = (kctx.Tick, kctx.X, kctx.Y, kctx.Yaw, kctx.Weapon, kctx.WasPeeking, true, false);
                else if (kctx.MovedAway && !kctx.RepeekedBack && kDist <= 75.0)
                    _lastKillCtx[viewer.SteamID] = (kctx.Tick, kctx.X, kctx.Y, kctx.Yaw, kctx.Weapon, kctx.WasPeeking, true, true);
            }

            var vEye = vp.EyeAngles;
            double vEyeZ = vOrig.Z + (vp.MovementServices?.Ducked == true ? 46.0 : 64.0);
            if (!_poseHist.TryGetValue(viewer.SteamID, out var ph))
            {
                ph = new Queue<PoseSample>(PoseHistorySize + 1);
                _poseHist[viewer.SteamID] = ph;
            }
            ph.Enqueue(new PoseSample(tick, vOrig.X, vOrig.Y, (float)vEyeZ, vEye.Pitch, vEye.Yaw));
            while (ph.Count > PoseHistorySize) ph.Dequeue();

            var (fx, fy, fz) = AngleToForward(vEye.Pitch, vEye.Yaw);
            int word = vSlot >> 5;
            uint bit = 1u << (vSlot & 31);

            for (int j = 0; j < players.Count; j++)
            {
                if (i == j) continue;
                var enemy = players[j];
                if (enemy == null || enemy.SteamID == 0 || !enemy.PawnIsAlive) continue;
                int eTeam = (int)enemy.TeamNum;
                if (eTeam is not (2 or 3) || eTeam == vTeam) continue;
                var ep = enemy.PlayerPawn;
                if (ep == null) continue;

                var mask = ep.EntitySpottedState?.SpottedByMask;
                bool spotted = mask != null && word < mask.Length && (mask[word] & bit) != 0;
                var pair = (viewer.SteamID, enemy.SteamID);
                if (!spotted)
                {
                    _spottedStartTick.Remove(pair);
                    continue;
                }

                var eOrig = ep.Origin;
                double dx = eOrig.X - vOrig.X;
                double dy = eOrig.Y - vOrig.Y;
                double eHeadZ = eOrig.Z + (ep.MovementServices?.Ducked == true ? 44.0 : 62.0);
                double dz = eHeadZ - vEyeZ;
                double horizSq = dx * dx + dy * dy;
                double maxUnits = TtdMaxDistM * UnitsPerMeter;
                if (horizSq > maxUnits * maxUnits || horizSq < 100.0)
                {
                    _spottedStartTick.Remove(pair);
                    continue;
                }

                double dist3d = Math.Sqrt(horizSq + dz * dz);
                double cosAngle = (dx * fx + dy * fy + dz * fz) / dist3d;
                if (cosAngle < Cos55Deg)
                {
                    _spottedStartTick.Remove(pair);
                    continue;
                }

                // Never reset an active visibility clock mid-sightline; only stamp on not-visible -> visible transition
                if (!_spottedStartTick.ContainsKey(pair))
                {
                    var eEye = ep.EyeAngles;
                    var (efx, efy, _) = AngleToForward(0f, eEye.Yaw);
                    double horiz = Math.Sqrt(horizSq);
                    // Vector from enemy to viewer is (-dx, -dy); negative dot => enemy facing >90 deg away (unaware)
                    double enemyDotToViewer = ((-dx) * efx + (-dy) * efy) / horiz;
                    bool enemyUnaware = enemyDotToViewer < -0.087; // >95 deg turned away

                    // Measure PRE-FLICK crosshair placement at the moment enemy becomes visible (or ~200ms earlier if flick already began)
                    double targetYaw = Math.Atan2(dy, dx) * (180.0 / Math.PI);
                    double targetPitch = -Math.Atan2(dz, horiz) * (180.0 / Math.PI);
                    float dYawNow = (float)Math.Abs(NormalizeAngle(vEye.Yaw - targetYaw));
                    float dPitchNow = (float)NormalizeAngle(targetPitch - vEye.Pitch);
                    float preAimNow = (float)Math.Sqrt(dYawNow * dYawNow + dPitchNow * dPitchNow);
                    float preAimDeg = preAimNow;
                    float preAimPitch = dPitchNow;

                    int effectiveVisTick = tick;
                    int lookbackTicks = (int)Math.Ceiling(0.24 * Math.Max(1, tickRate));
                    if (_poseHist.TryGetValue(viewer.SteamID, out var vHist) && vHist.Count >= 2)
                    {
                        foreach (var ps in vHist)
                        {
                            if (tick - ps.Tick > lookbackTicks || ps.Tick >= tick) continue;
                            double pdx = eOrig.X - ps.X;
                            double pdy = eOrig.Y - ps.Y;
                            double pdz = eHeadZ - ps.EyeZ;
                            double phor = Math.Sqrt(pdx * pdx + pdy * pdy);
                            if (phor < 10.0) continue;
                            double ptYaw = Math.Atan2(pdy, pdx) * (180.0 / Math.PI);
                            double ptPitch = -Math.Atan2(pdz, phor) * (180.0 / Math.PI);
                            float pdY = (float)Math.Abs(NormalizeAngle(ps.Yaw - ptYaw));
                            float pdP = (float)NormalizeAngle(ptPitch - ps.Pitch);
                            float pErr = (float)Math.Sqrt(pdY * pdY + pdP * pdP);
                            // If player already flicked >2.2 deg toward this enemy before SpottedByMask flipped,
                            // backdate onset to the pre-flick tick and record the pre-flick crosshair angle.
                            if (pErr - preAimNow >= 2.2f && pErr <= 35f)
                            {
                                effectiveVisTick = ps.Tick;
                                preAimDeg = pErr;
                                preAimPitch = pdP;
                                break;
                            }
                        }
                    }

                    _spottedStartTick[pair] = (effectiveVisTick, enemyUnaware, preAimDeg, preAimPitch);
                }
            }
        }
    }

    public void OnRoundFreezeEnd(IEnumerable<CCSPlayerController> players)
    {
        if (_roundNum == 0) _roundNum = 1;
        _roundPhase = RoundPhase.Live;
        _roundParticipants.Clear();
        _roundAlive.Clear();
        _roundEquip.Clear();
        foreach (var p in players)
        {
            if (p.SteamID == 0) continue;
            var team = (int)p.TeamNum;
            if (team is not (2 or 3)) continue;
            _playerTeam[p.SteamID] = team;
            GetOrCreate(p.SteamID, p.PlayerName);
            _roundParticipants.Add(p.SteamID);
            if (p.PawnIsAlive) _roundAlive.Add(p.SteamID);
            int eq = GetLiveEquipValue(p);
            if (eq > 0) _roundEquip[p.SteamID] = eq;
        }
    }

    public void OnPlayerSpawn(CCSPlayerController? p)
    {
        if (p == null || p.SteamID == 0) return;
        var team = (int)p.TeamNum;
        if (team is not (2 or 3)) return;
        _playerTeam[p.SteamID] = team;
        GetOrCreate(p.SteamID, p.PlayerName);
        if (_roundPhase != RoundPhase.PostRound)
        {
            _roundParticipants.Add(p.SteamID);
            _roundAlive.Add(p.SteamID);
        }
    }

    public void OnRoundEnd(int winnerTeam, double tickRate)
    {
        FlushAllBursts();
        _lastTotalRounds = Math.Max(_lastTotalRounds, _roundNum);
        int tradeTicks = (int)Math.Ceiling(TradeWindowS * Math.Max(1, tickRate));

        // Credit traded deaths for anyone whose killer died within TradeWindowS
        for (int i = 0; i < _roundDeaths.Count; i++)
        {
            var d = _roundDeaths[i];
            if (d.Killer == 0) continue;
            int laterTick = -1;
            for (int j = 0; j < _roundDeaths.Count; j++)
            {
                var l = _roundDeaths[j];
                if (l.Victim == d.Killer && l.Tick >= d.Tick && l.Tick - d.Tick <= tradeTicks)
                {
                    laterTick = l.Tick;
                    break;
                }
            }
            if (laterTick >= 0)
            {
                var vs = GetOrCreate(d.Victim);
                vs.DeathsTraded++;
                vs.DeathTradedMsSum += (laterTick - d.Tick) * 1000.0 / Math.Max(1, tickRate);
                vs.DeathTradedCount++;
                _roundKast.Add(d.Victim);
            }
        }

        // Credit Survived, RoundsPlayed, RoundsWon, KAST (overall + CT/T side split)
        foreach (var sid in _roundParticipants)
        {
            var s = GetOrCreate(sid);
            s.RoundsPlayed++;
            bool hasTeam = _playerTeam.TryGetValue(sid, out var team);
            SideMatchStats? side = hasTeam ? GetSide(s, team) : null;
            if (side != null) side.Rounds++;
            if (hasTeam)
            {
                s.RoundLog.RemoveAll(x => x.Round == _roundNum);
                s.RoundLog.Add(new RoundResult(_roundNum, team == winnerTeam, team));
            }
            if (hasTeam && team == winnerTeam)
            {
                s.RoundsWon++;
                if (side != null) side.RoundsWon++;
            }
            if (_roundAlive.Contains(sid))
                _roundKast.Add(sid);
            if (_roundKast.Contains(sid))
            {
                s.KastRounds++;
                if (side != null) side.KastRounds++;
            }

            // Half 1 (rounds 1-12) vs Half 2 (rounds 13-24; excludes OT rounds 25+ so OT does not skew half comparisons)
            var disc = GetDisc(s);
            if (_roundNum is >= 1 and <= 12)
            {
                disc.H1Rounds++;
                if (hasTeam && team is 2 or 3) disc.H1Side = team;
            }
            else if (_roundNum is >= 13 and <= 24)
            {
                disc.H2Rounds++;
                if (hasTeam && team is 2 or 3) disc.H2Side = team;
            }

            // Save discipline: survived a lost round when outnumbered (<=2 alive vs >=2 enemies, or 1v2+)
            if (hasTeam && team != winnerTeam && _roundAlive.Contains(sid))
            {
                int ownAlive = _roundAlive.Count(id => _playerTeam.TryGetValue(id, out var tm) && tm == team);
                int oppAlive = _roundAlive.Count(id => _playerTeam.TryGetValue(id, out var tm) && tm != team);
                if (ownAlive <= 2 && oppAlive > ownAlive) disc.Saves++;
            }
        }

        // Stay in PostRound until RoundPrestart so exit kills never become next round's Opening Duel
        // and celebratory shots with 0 enemies alive are ignored.
        _roundPhase = RoundPhase.PostRound;
    }

    /// <summary>Stores how much moving and jumping spoiled this bullet, as calculated by the game itself.</summary>
    public void OnFireBullets(uint pawnIndex, int tick, float moveInaccuracy, float airInaccuracy)
    {
        float total = moveInaccuracy + airInaccuracy;
        if (float.IsFinite(total)) _lastBulletByPawn[pawnIndex] = (tick, total);
    }

    /// <summary>Remembers where every living player stands, so shots can be judged by what the shooter saw.</summary>
    public void OnPoseTick(IEnumerable<CCSPlayerController> players, int gameTick)
    {
        if (_roundPhase != RoundPhase.Live) return;
        foreach (var p in players)
        {
            if (p == null || p.SteamID == 0 || !p.PawnIsAlive || p.PlayerPawn is not { } pawn) continue;
            var o = pawn.Origin;
            _aim.AddPose(p.SteamID, gameTick, new AimPoint(o.X, o.Y, o.Z), pawn.MovementServices?.DuckAmount ?? 0f);
        }
    }

    /// <summary>Aim line of a bullet, and the moment the shooter's screen showed when it was fired.</summary>
    public void OnBulletAim(uint pawnIndex, int gameTick, AimPoint origin, double pitch, double yaw, double renderTick) =>
        _aim.AddBullet(pawnIndex, gameTick, origin, pitch, yaw, renderTick);

    /// <summary>True when movement did not spoil the shot. Falls back to speed when the demo has no bullet record for it.</summary>
    internal bool IsStoppedShot(uint pawnIndex, int tick, double speed, double speedThreshold) =>
        _lastBulletByPawn.TryGetValue(pawnIndex, out var bullet) && bullet.Tick == tick
            ? bullet.Inaccuracy <= MaxStillInaccuracy
            : speed <= speedThreshold;

    /// <summary>One bullet or shotgun shell counts as one hit, even when it goes through several enemies.</summary>
    internal bool TryCountHit(ulong shooter, int shotTick)
    {
        if (_lastHitShotTick.TryGetValue(shooter, out var prev) && prev == shotTick) return false;
        _lastHitShotTick[shooter] = shotTick;
        return true;
    }

    public void OnWeaponFire(CCSPlayerController? shooter, string? rawWeapon, int tick, double tickRate, IEnumerable<CCSPlayerController> players)
    {
        if (shooter == null || shooter.SteamID == 0 || _roundPhase == RoundPhase.Freeze) return;
        var w = NormalizeWeapon(rawWeapon);
        if (string.IsNullOrEmpty(w)) return;

        var sid = shooter.SteamID;
        int shooterTeam = (int)shooter.TeamNum;
        if (_roundPhase == RoundPhase.PostRound)
        {
            // Ignore celebratory post-round shooting / leftover grenade throws when all enemies are already dead
            bool anyEnemyAlive = _roundAlive.Any(id => _playerTeam.TryGetValue(id, out var tm) && tm != shooterTeam);
            if (!anyEnemyAlive) return;
        }

        var s = GetOrCreate(sid, shooter.PlayerName);

        if (w == "flashbang") { s.FlashesThrown++; return; }
        if (w == "smokegrenade") { s.SmokesThrown++; return; }
        if (w == "hegrenade") { s.HesThrown++; return; }
        if (w is "molotov" or "incgrenade") { s.MolotovsThrown++; return; }
        if (!IsTrackedFirearm(w)) return;

        if (_lastKillTick.TryGetValue(sid, out var lkTick) && tick > lkTick && _roundPhase == RoundPhase.Live)
            _lastFireAfterKillTick[sid] = tick;

        int gapMax = (int)Math.Ceiling(BurstGapS * Math.Max(1, tickRate));
        var pawn = shooter.PlayerPawn;
        var playersList = players as IReadOnlyList<CCSPlayerController> ?? players.ToList();
        float eyePitch = pawn?.EyeAngles.Pitch ?? 0f;
        float eyeYaw = pawn?.EyeAngles.Yaw ?? 0f;

        if (!_bursts.TryGetValue(sid, out var burst) || burst.Weapon != w || tick - burst.LastTick > gapMax)
        {
            if (burst != null) EndBurst(sid, burst);
            burst = new ActiveBurst
            {
                Weapon = w,
                LastTick = tick,
                BulletIndex = 1,
                LastProperStrafe = true,
            };
            if (pawn != null && IsSprayPatternWeapon(w))
                burst.Track = new SprayTrack(PickSprayTarget(shooter, pawn, playersList));
            _bursts[sid] = burst;
        }
        else
        {
            burst.BulletIndex++;
            burst.LastTick = tick;
        }

        int bulletIdx = burst.BulletIndex;
        bool isBlind = _anyBlindUntilTick.TryGetValue(sid, out var bUntil) && tick <= bUntil;
        bool isSpray = bulletIdx >= 4;

        if (pawn != null && bulletIdx <= MaxSprayBullets)
            burst.Track?.AddBullet(bulletIdx, EyePoint(pawn), eyePitch, eyeYaw, LivingEnemies(shooter, playersList));

        // Precision counter-strafe check:
        // - Only evaluates precision firearms (excludes run-and-gun SMGs, shotguns, glock/tec9/fiveseven, Zeus)
        // - Uses the game's own movement + jump inaccuracy for the bullet; without it, exact scoped speed
        //   thresholds (34 u/s scoped AWP/Auto, 51 u/s scoped AUG/SG553)
        // - Evaluates burst-entry bullets (1-3) plus any mid-spray bullet where the player started moving (>threshold),
        //   so stationary bullets 4-20 of a crouch-spray never dilute a failed entry counter-strafe.
        bool evalStrafe = false;
        bool properStrafe = false;
        bool isPrimary = IsPrimaryRifleOrSniper(w);
        bool evalEarlyCrouch = false;
        bool earlyCrouched = false;

        if (pawn != null && !isBlind && IsPrecisionStrafeWeapon(w))
        {
            var vel = pawn.Velocity;
            double speed = Math.Sqrt(vel.X * vel.X + vel.Y * vel.Y);
            bool isScoped = false;
            try { isScoped = pawn.IsScoped; } catch { }
            double threshold = GetStrafeSpeedThreshold(w, isScoped);
            properStrafe = IsStoppedShot(pawn.EntityIndex.Value, tick, speed, threshold);

            if (bulletIdx <= 3 || !properStrafe || !burst.LastProperStrafe)
                evalStrafe = true;

            burst.LastProperStrafe = properStrafe;

            if (isPrimary && bulletIdx <= 2)
            {
                evalEarlyCrouch = true;
                earlyCrouched = pawn.MovementServices?.Ducked == true;
            }
        }

        if (pawn != null && bulletIdx == 1 && !isBlind)
            SampleOpeningShotTelemetry(shooter, pawn, playersList, tick);

        // Determine if this burst is targeting a real combat engagement vs blind prop/smoke spam
        if (!burst.InCombat && pawn != null)
        {
            burst.InCombat = EvaluateCombatEngagement(shooter, pawn, playersList, tick, tickRate, bulletIdx);
        }
        else if (burst.InCombat && bulletIdx >= 5 && !HasRecentDamage(sid, tick, tickRate) && pawn != null)
        {
            // If a burst only tentatively qualified via 1-4 bullet tight prefire ray (with 0 spotted enemies & 0 hits)
            // and turns into a 5+ bullet blind wall/smoke dump with still nobody spotted, keep waiting for a real spot/hit.
        }

        burst.Pending.Add(new PendingShot
        {
            BulletIndex = bulletIdx,
            IsSpray = isSpray,
            IsBlind = isBlind,
            EvalStrafe = evalStrafe,
            ProperStrafe = properStrafe,
            IsPrimaryRifleOrSniper = isPrimary,
            EvalEarlyCrouch = evalEarlyCrouch,
            EarlyCrouched = earlyCrouched,
        });

        if (pawn != null && _roundPhase == RoundPhase.Live && !isBlind)
        {
            var enemies = new List<(ulong Sid, string Name, bool Seen)>(5);
            foreach (var p in playersList)
                if (p != null && p.SteamID != 0 && p.PawnIsAlive && p.TeamNum != shooter.TeamNum)
                    enemies.Add((p.SteamID, p.PlayerName ?? "", _spottedStartTick.ContainsKey((sid, p.SteamID))));
            bool moving = _lastBulletByPawn.TryGetValue(pawn.EntityIndex.Value, out var rec) && rec.Tick == tick && rec.Inaccuracy > MaxStillInaccuracy;
            _aim.AddShot(sid, shooterTeam, pawn.EntityIndex.Value, _roundNum, tick, w, bulletIdx, moving, enemies);
        }

        if (burst.InCombat)
            FlushBurst(sid, burst);
    }

    private bool HasRecentDamage(ulong sid, int tick, double tickRate) =>
        _lastCombatTick.TryGetValue(sid, out var t) && tick - t <= (int)Math.Ceiling(2.5 * Math.Max(1, tickRate));

    private bool EvaluateCombatEngagement(
        CCSPlayerController shooter,
        CCSPlayerPawn pawn,
        IReadOnlyList<CCSPlayerController> players,
        int tick,
        double tickRate,
        int bulletIdx)
    {
        ulong sid = shooter.SteamID;
        if (HasRecentDamage(sid, tick, tickRate)) return true;

        int vTeam = (int)shooter.TeamNum;
        int vSlot = (int)shooter.EntityIndex.Value - 1;
        int word = vSlot >= 0 ? (vSlot >> 5) : -1;
        uint bit = vSlot >= 0 ? (1u << (vSlot & 31)) : 0u;

        var orig = pawn.Origin;
        var eye = pawn.EyeAngles;
        double eyeZ = orig.Z + (pawn.MovementServices?.Ducked == true ? 46.0 : 64.0);
        var (fx, fy, fz) = AngleToForward(eye.Pitch, eye.Yaw);

        for (int i = 0; i < players.Count; i++)
        {
            var p = players[i];
            if (p == null || p.SteamID == 0 || p.SteamID == sid || !p.PawnIsAlive) continue;
            int eTeam = (int)p.TeamNum;
            if (eTeam is not (2 or 3) || eTeam == vTeam) continue;

            if (_spottedStartTick.ContainsKey((sid, p.SteamID)))
                return true;

            var ep = p.PlayerPawn;
            if (ep == null) continue;
            var eo = ep.Origin;
            double dx = eo.X - orig.X;
            double dy = eo.Y - orig.Y;
            double dz = (eo.Z + (ep.MovementServices?.Ducked == true ? 44.0 : 62.0)) - eyeZ;
            double horizSq = dx * dx + dy * dy;
            if (horizSq < 25.0) return true;

            double dist3d = Math.Sqrt(horizSq + dz * dz);
            double distM = Math.Sqrt(horizSq) / UnitsPerMeter;
            double cos = (dx * fx + dy * fy + dz * fz) / dist3d;

            var mask = ep.EntitySpottedState?.SpottedByMask;
            bool selfSpotted = mask != null && word >= 0 && word < mask.Length && (mask[word] & bit) != 0;
            if (selfSpotted && cos >= 0.4226) // <= 65 deg
                return true;

            bool teamSpotted = mask != null && ((mask.Length > 0 && mask[0] != 0) || (mask.Length > 1 && mask[1] != 0));
            if (teamSpotted && distM <= 60.0 && cos >= Cos35Deg)
                return true;

            // Close CQB corner swing before SpottedByMask updates (<14m & <45 deg)
            if (distM <= 14.0 && cos >= 0.7071)
                return true;

            // Fast 1-3 bullet peek/flick aimed tightly (<16 deg) at an alive enemy within 55m
            if (bulletIdx <= 3 && distM <= 55.0 && cos >= Cos16Deg)
                return true;
        }
        return false;
    }

    public void OnPlayerHurt(CCSPlayerController? attacker, CCSPlayerController? victim, string? rawWeapon, int dmgHealth, int hitgroup, int tick, double tickRate)
    {
        if (_roundPhase == RoundPhase.Freeze) return;
        if (attacker == null || victim == null || attacker.SteamID == 0 || victim.SteamID == 0) return;
        if (attacker.SteamID == victim.SteamID) return;
        if (attacker.TeamNum == victim.TeamNum) return; // ignore friendly fire for damage/accuracy

        var sid = attacker.SteamID;
        var vsid = victim.SteamID;
        _lastCombatTick[sid] = tick;
        _lastCombatTick[vsid] = tick;

        var s = GetOrCreate(sid, attacker.PlayerName);
        var clampedDmg = Math.Clamp(dmgHealth, 0, 100);
        s.TotalDamage += clampedDmg;
        if (_roundPhase == RoundPhase.Live)
        {
            var hDisc = GetDisc(s);
            if (_roundNum is >= 1 and <= 12) hDisc.H1Damage += clampedDmg;
            else if (_roundNum is >= 13 and <= 24) hDisc.H2Damage += clampedDmg;
        }
        if ((int)attacker.TeamNum is 2 or 3)
            GetSide(s, (int)attacker.TeamNum).Damage += clampedDmg;

        int attEquip = GetLiveEquipValue(attacker);
        int vicEquip = GetLiveEquipValue(victim);
        if (vicEquip > 0) GetLegacyOppEcon(s, vicEquip).Damage += clampedDmg;
        GetContextEcon(s, attEquip, vicEquip).Damage += clampedDmg;

        // Track recent distinct attackers for crossfire detection (2.5s window)
        if (!_recentDamagers.TryGetValue(vsid, out var dmgrs))
        {
            dmgrs = new List<(ulong, int)>(4);
            _recentDamagers[vsid] = dmgrs;
        }
        dmgrs.Add((sid, tick));

        var w = NormalizeWeapon(rawWeapon);
        if (w == "hegrenade") { s.HeDamage += clampedDmg; return; }
        if (w is "inferno" or "molotov" or "incgrenade") { s.FireDamage += clampedDmg; return; }
        if (!IsTrackedFirearm(w)) return;

        // Re-attribute shared-slot alt weapons (m4a1_silencer, usp_silencer, mp5sd, revolver)
        // and retroactively promote any pending wallbang/smoke burst to real combat once a bullet lands!
        int hurtBurstWindow = Math.Max(1, (int)(tickRate * 0.25));
        bool hasRecentBurst = _bursts.TryGetValue(sid, out var b) && tick - b.LastTick <= hurtBurstWindow;
        if (hasRecentBurst && b != null)
        {
            if (IsAltWeaponAlias(w, b.Weapon))
                w = b.Weapon;
            if (b.Weapon == w && !b.InCombat)
            {
                b.InCombat = true;
                FlushBurst(sid, b);
            }
        }

        var ws = GetWeapon(sid, w);
        ws.Damage += clampedDmg;

        var hitBurst = hasRecentBurst && b != null && b.Weapon == w ? b : null;
        bool isPatternBullet = hitBurst is { BulletIndex: >= 1 and <= MaxSprayBullets } && IsSprayPatternWeapon(w);
        if (TryCountHit(sid, hasRecentBurst && b != null ? b.LastTick : tick))
        {
            s.ShotsHit++;
            ws.Hits++;
            if (hitBurst != null)
            {
                if (hitBurst.BulletIndex >= 4) { s.SprayHits++; ws.SprayHits++; }
                else s.BurstHits++;
                if (isPatternBullet) GetSprayBucket(ws, hitBurst.BulletIndex).Hits++;
            }
        }
        if (isPatternBullet) hitBurst!.Track?.AddHit(hitBurst.BulletIndex, vsid); // every victim helps find the spray target

        // Hitgroup mapping: 1=head, 2=chest, 3=stomach, 4-7=arms/legs
        if (hitgroup == 1) s.HeadHits++;
        else if (hitgroup == 2) s.ChestHits++;
        else if (hitgroup == 3) s.StomachHits++;
        else if (hitgroup is >= 4 and <= 7) s.LimbHits++;

        // Engagement TTD & target-matched pre-aim sample (once per engagement pair)
        if (_roundPhase == RoundPhase.Live)
            _aim.AddHit(sid, attacker.PlayerName ?? "", (int)attacker.TeamNum, vsid, victim.PlayerName ?? "", w, hitgroup, clampedDmg, _roundNum, tick);

        var pair = (sid, vsid);
        int ttdMaxTicks = (int)Math.Ceiling(TtdWindowS * Math.Max(1, tickRate));
        bool freshEngagement = !_lastHitTick.TryGetValue(pair, out var lastHit) || (tick - lastHit) > ttdMaxTicks;
        _lastHitTick[pair] = tick;

        bool attBlind = _anyBlindUntilTick.TryGetValue(sid, out var attBlindUntil) && tick <= attBlindUntil;
        if (freshEngagement && !attBlind && _roundPhase == RoundPhase.Live)
        {
            bool recordedPreAim = false;
            if (_spottedStartTick.TryGetValue(pair, out var vis) && tick >= vis.Tick)
            {
                double rawTtdMs = (tick - vis.Tick) * 1000.0 / Math.Max(1, tickRate);
                // Compensate for Source 2 server m_bSpottedByMask radar-update cadence (~100ms avg lag)
                double ttdMs = rawTtdMs + SpottedCadenceHalfMs;
                double maxAllowed = vis.EnemyUnaware ? TtdUnawareMaxMs : TtdMaxMs;
                if (ttdMs >= TtdMinMs && ttdMs <= maxAllowed)
                {
                    s.TtdMsSum += ttdMs;
                    s.TtdCount++;
                }
                if (vis.PreAimDeg <= 32f)
                {
                    s.CrosshairErrDegSum += vis.PreAimDeg;
                    s.CrosshairPitchErrDegSum += vis.PreAimPitchDeg;
                    s.CrosshairErrCount++;
                    recordedPreAim = true;
                }
                _spottedStartTick.Remove(pair);
            }
            if (!recordedPreAim && _lastShotAimByPair.TryGetValue(pair, out var aim) && tick >= aim.Tick && (tick - aim.Tick) <= ttdMaxTicks)
            {
                s.CrosshairErrDegSum += aim.ErrDeg;
                s.CrosshairPitchErrDegSum += aim.PitchDeg;
                s.CrosshairErrCount++;
                _lastShotAimByPair.Remove(pair);
            }
        }

        // Range band damage
        var distM = GetDistanceMeters(attacker.PlayerPawn, victim.PlayerPawn);
        if (distM.HasValue)
        {
            if (distM.Value < 10.0) s.RangeClose.Damage += clampedDmg;
            else if (distM.Value <= 22.0) s.RangeMid.Damage += clampedDmg;
            else s.RangeLong.Damage += clampedDmg;
        }
    }

    public void OnPlayerBlind(CCSPlayerController? attacker, CCSPlayerController? victim, float blindDuration, int tick = 0, double tickRate = 64.0)
    {
        if (_roundPhase == RoundPhase.Freeze) return;
        if (attacker == null || victim == null || attacker.SteamID == 0 || victim.SteamID == 0) return;
        // In CS2 Source 2, blind_duration includes full alpha fade-out; <0.65s is a harmless peripheral glint.
        if (blindDuration < 0.65f) return;

        double effDur = blindDuration >= 1.4f
            ? Math.Clamp(blindDuration - 0.45, 0.35, 6.5)
            : Math.Max(0.12, (blindDuration - 0.55) * 0.45);

        if (attacker.SteamID == victim.SteamID)
        {
            if (blindDuration >= 1.1f)
            {
                var sd = GetDisc(GetOrCreate(attacker.SteamID, attacker.PlayerName));
                sd.SelfFlashes++;
                if (tick > 0)
                {
                    double whiteoutS = Math.Clamp(blindDuration - 0.7, 0.4, 5.5);
                    int until = tick + (int)Math.Ceiling(whiteoutS * Math.Max(1, tickRate));
                    _selfBlindUntilTick[attacker.SteamID] = until;
                    _anyBlindUntilTick[attacker.SteamID] = Math.Max(_anyBlindUntilTick.GetValueOrDefault(attacker.SteamID), until);
                }
            }
            return;
        }

        if (tick > 0 && blindDuration >= 1.35f)
        {
            double whiteoutS = Math.Clamp(blindDuration - 0.8, 0.4, 5.5);
            int until = tick + (int)Math.Ceiling(whiteoutS * Math.Max(1, tickRate));
            _anyBlindUntilTick[victim.SteamID] = Math.Max(_anyBlindUntilTick.GetValueOrDefault(victim.SteamID), until);
        }

        var s = GetOrCreate(attacker.SteamID, attacker.PlayerName);
        if (attacker.TeamNum == victim.TeamNum)
        {
            if (blindDuration >= 1.0f) s.TeamFlashes++;
            s.TeamFlashS += effDur;
        }
        else
        {
            if (blindDuration >= 1.0f) s.EnemiesFlashed++;
            s.EnemyFlashS += effDur;
        }
    }

    public void OnBombPlanted() => _roundBombPlanted = true;

    public void OnWeaponReload(CCSPlayerController? player, int tick)
    {
        if (_roundPhase != RoundPhase.Live || player == null || player.SteamID == 0) return;
        int clip = 0;
        try { clip = player.PlayerPawn?.ActiveWeapon?.Clip1 ?? 0; }
        catch { clip = 0; }
        _lastReload[player.SteamID] = (tick, clip);
    }

    public void OnGrenadeDetonate(CCSPlayerController? player, float x, float y, string kind, float? z = null, int? tick = null)
    {
        if (_roundPhase == RoundPhase.Freeze || player == null || player.SteamID == 0) return;
        var s = GetOrCreate(player.SteamID, player.PlayerName);
        AddHeatPoint(s, x, y, kind, (int)player.TeamNum, round: _roundNum, weapon: kind == "f" ? "flashbang" : "smokegrenade", z: z, tick: tick);
    }

    public void OnPlayerDeath(CsDemoParser parser, CCSPlayerController? attacker, CCSPlayerController? victim, CCSPlayerController? assister, string? rawWeapon, bool headshot, int tick, double tickRate, bool assistedFlash = false)
    {
        if (_roundPhase == RoundPhase.Freeze) return;
        bool isLive = _roundPhase == RoundPhase.Live;

        if (victim != null && victim.SteamID != 0)
        {
            if (_bursts.TryGetValue(victim.SteamID, out var vb))
            {
                EndBurst(victim.SteamID, vb);
                _bursts.Remove(victim.SteamID);
            }

            var vs = GetOrCreate(victim.SteamID, victim.PlayerName);
            vs.Deaths++;
            var vTeam = (int)victim.TeamNum;
            var vDisc = GetDisc(vs);
            if (isLive)
            {
                if (_roundNum is >= 1 and <= 12) vDisc.H1Deaths++;
                else if (_roundNum is >= 13 and <= 24) vDisc.H2Deaths++;
            }
            if (vTeam is 2 or 3) GetSide(vs, vTeam).Deaths++;

            int ownAliveBefore = _roundAlive.Count(id => _playerTeam.TryGetValue(id, out var tm) && tm == vTeam);
            int oppAliveBefore = _roundAlive.Count(id => _playerTeam.TryGetValue(id, out var tm) && tm != vTeam);

            int teamDeathOrder = 1;
            if (vTeam is 2 or 3)
            {
                teamDeathOrder = _teamDeathsInRound.GetValueOrDefault((ulong)vTeam) + 1;
                _teamDeathsInRound[(ulong)vTeam] = teamDeathOrder;
            }

            bool deathSelfBlind = false;
            int deathBadReloadClip = 0;
            string deathCaughtItem = "";
            bool deathB1HitLost = false;
            bool deathGreedyRepeek = false;
            bool deathSwungAfterKill = false;
            bool deathManUp = false;
            bool deathPostPlantT = false;
            double? deathMateDist = null;
            int deathUtilCount = 0;
            int deathUtilValue = 0;

            if (isLive)
            {
                // A death is only tradeable when at least one teammate is alive to refrag!
                if (ownAliveBefore >= 2) vs.TradeableDeaths++;
                if (ownAliveBefore > oppAliveBefore) { vDisc.ManUpDeaths++; deathManUp = true; }
                if (_roundBombPlanted && vTeam == 2 && ownAliveBefore >= 2) { vDisc.PostPlantTDeaths++; deathPostPlantT = true; }
            }

            _roundAlive.Remove(victim.SteamID);
            _deathTickByVictim[victim.SteamID] = tick;
            if (isLive)
                _roundDeaths.Add((victim.SteamID, attacker?.SteamID ?? 0, vTeam, tick));

            if (isLive)
            {
                if (_selfBlindUntilTick.TryGetValue(victim.SteamID, out var sbUntil) && tick <= sbUntil)
                {
                    vDisc.SelfBlindDeaths++;
                    deathSelfBlind = true;
                }

                if (_lastReload.TryGetValue(victim.SteamID, out var rl) && tick - rl.Tick <= (int)Math.Ceiling(2.5 * Math.Max(1, tickRate)) && rl.Clip >= BadReloadMinClip)
                {
                    vDisc.BadReloadDeaths++;
                    deathBadReloadClip = rl.Clip;
                }

                try
                {
                    var aw = NormalizeWeapon(victim.PlayerPawn?.ActiveWeapon?.ServerClass?.Name);
                    if (aw is "flashbang" or "smokegrenade" or "hegrenade" or "molotov" or "incgrenade" or "decoy")
                    {
                        vDisc.CaughtUtilDeaths++;
                        deathCaughtItem = "utility";
                    }
                    else if (aw.Contains("knife", StringComparison.Ordinal) || aw.Contains("bayonet", StringComparison.Ordinal))
                    {
                        vDisc.CaughtKnifeDeaths++;
                        deathCaughtItem = "knife";
                    }
                    else if (aw is "c4")
                    {
                        vDisc.CaughtC4Deaths++;
                        deathCaughtItem = "C4";
                    }
                }
                catch { }

                if (attacker != null && attacker.SteamID != 0 && _lastHitTick.TryGetValue((victim.SteamID, attacker.SteamID), out var vht) && tick - vht <= (int)Math.Ceiling(TtdWindowS * Math.Max(1, tickRate)))
                {
                    vDisc.Bullet1HitLost++;
                    deathB1HitLost = true;
                }
            }

            int distinctCount = 0;
            if (_recentDamagers.TryGetValue(victim.SteamID, out var dmgrs))
            {
                int cfWindow = (int)Math.Ceiling(2.5 * Math.Max(1, tickRate));
                var distinct = new HashSet<ulong>();
                for (int i = 0; i < dmgrs.Count; i++)
                    if (tick - dmgrs[i].Tick <= cfWindow) distinct.Add(dmgrs[i].Attacker);
                distinctCount = distinct.Count;
                if (isLive && distinctCount >= 2) vs.CrossfireDeaths++;
            }

            if (isLive && _lastKillTick.TryGetValue(victim.SteamID, out var vKillTick) && tick - vKillTick <= (int)Math.Ceiling(3.0 * Math.Max(1, tickRate)))
            {
                bool firedBack = _lastFireAfterKillTick.TryGetValue(victim.SteamID, out var fbt) && fbt >= vKillTick;
                bool hasCtx = _lastKillCtx.TryGetValue(victim.SteamID, out var kctx);
                bool repeekedBack = hasCtx && kctx.RepeekedBack;
                bool wasPeeking = hasCtx && kctx.WasPeeking;
                bool isSniper = hasCtx && kctx.Weapon is "awp" or "ssg08" or "scar20" or "g3sg1";
                float deathYaw = victim.PlayerPawn?.EyeAngles.Yaw ?? (hasCtx ? kctx.Yaw : 0f);
                bool sameAngle = hasCtx && Math.Abs(NormalizeAngle(deathYaw - kctx.Yaw)) <= (isSniper ? 25.0 : 35.0);
                bool forcedCtRetake = _roundBombPlanted && vTeam == 3;
                bool forcedClutch = ownAliveBefore == 1;

                if (distinctCount >= 2 || forcedCtRetake || !sameAngle)
                {
                    vDisc.SwungAfterKill++;
                    deathSwungAfterKill = true;
                }
                else if (forcedClutch)
                {
                    if (repeekedBack && sameAngle) { vDisc.GreedyRepeeks++; deathGreedyRepeek = true; }
                    else { vDisc.SwungAfterKill++; deathSwungAfterKill = true; }
                }
                else if (isSniper)
                {
                    if (repeekedBack || firedBack) { vDisc.GreedyRepeeks++; deathGreedyRepeek = true; }
                    else { vDisc.SwungAfterKill++; deathSwungAfterKill = true; }
                }
                else if (repeekedBack || (wasPeeking && firedBack) || (ownAliveBefore > oppAliveBefore && firedBack))
                {
                    vDisc.GreedyRepeeks++;
                    deathGreedyRepeek = true;
                }
                else
                {
                    vDisc.SwungAfterKill++;
                    deathSwungAfterKill = true;
                }
            }

            if (attacker != null && attacker.SteamID != 0 && attacker.TeamNum != victim.TeamNum)
            {
                int vicEquip = GetLiveEquipValue(victim);
                int attEquip = GetLiveEquipValue(attacker);
                if (attEquip > 0) GetLegacyOppEcon(vs, attEquip).Deaths++;
                GetContextEcon(vs, vicEquip, attEquip).Deaths++;
            }

            var vp = victim.PlayerPawn;
            if (vp != null && isLive && ownAliveBefore >= 2)
            {
                double bestMate = double.MaxValue;
                foreach (var mate in parser.Players)
                {
                    if (mate == null || mate.SteamID == 0 || mate.SteamID == victim.SteamID) continue;
                    if ((int)mate.TeamNum != vTeam || !mate.PawnIsAlive) continue;
                    var dist = GetDistanceMeters(vp, mate.PlayerPawn);
                    if (dist.HasValue && dist.Value < bestMate) bestMate = dist.Value;
                }
                if (bestMate < double.MaxValue && bestMate < 200.0)
                {
                    vs.DeathTeammateDistSum += bestMate;
                    vs.DeathTeammateDistCount++;
                    deathMateDist = bestMate;
                }
            }

            if (isLive)
            {
                var (utilCount, utilValue) = CountUnusedUtility(parser, vp);
                vs.UnusedUtilOnDeath += utilCount;
                vs.UnusedUtilValueOnDeath += utilValue;
                deathUtilCount = utilCount;
                deathUtilValue = utilValue;
                if (teamDeathOrder <= 2 && ownAliveBefore >= 4)
                    vs.EarlyUnusedUtilOnDeath += utilCount;
            }

            // Record interactive radar death point with concrete diagnosis + advice + killer position
            if (vp != null)
            {
                var vpos = vp.Origin;
                var ap = attacker?.PlayerPawn;
                float? ax = ap != null ? ap.Origin.X : null;
                float? ay = ap != null ? ap.Origin.Y : null;
                var dM = GetDistanceMeters(vp, ap);
                int? distInt = dM.HasValue ? (int)Math.Round(dM.Value) : null;
                var killWpn = NormalizeWeapon(rawWeapon);
                string? vicHeld = null;
                try
                {
                    var active = vp.ActiveWeapon?.ServerClass?.Name;
                    if (!string.IsNullOrWhiteSpace(active)) vicHeld = NormalizeWeapon(active);
                }
                catch { }
                var (reason, tip) = BuildDeathAnalysis(
                    killWpn, headshot, distInt, deathCaughtItem, deathBadReloadClip, deathSelfBlind,
                    deathGreedyRepeek, distinctCount, deathUtilCount, deathUtilValue, deathMateDist,
                    deathManUp, deathPostPlantT, deathB1HitLost, deathSwungAfterKill, ownAliveBefore, oppAliveBefore);
                AddHeatPoint(vs, vpos.X, vpos.Y, "d", vTeam, _roundNum, killWpn, headshot, ax, ay, distInt, reason, tip, vicHeld, vpos.Z, tick);
            }
        }

        if (assister != null && assister.SteamID != 0 && victim != null && assister.SteamID != victim.SteamID && assister.TeamNum != victim.TeamNum)
        {
            var ass = GetOrCreate(assister.SteamID, assister.PlayerName);
            ass.Assists++;
            if (assistedFlash) ass.FlashAssists++;
            if ((int)assister.TeamNum is 2 or 3) GetSide(ass, (int)assister.TeamNum).Assists++;
            if (isLive) _roundKast.Add(assister.SteamID);
        }

        if (attacker == null || victim == null || attacker.SteamID == 0 || attacker.SteamID == victim.SteamID)
            return;
        if (attacker.TeamNum == victim.TeamNum) return;

        var asid = attacker.SteamID;
        var aTeam = (int)attacker.TeamNum;
        var a = GetOrCreate(asid, attacker.PlayerName);
        a.Kills++;
        if (isLive) _lastKillTick[asid] = tick;
        if (isLive) _aim.AddKill(asid, victim.SteamID, tick);
        if (isLive && attacker.PlayerPawn != null)
        {
            var kpos = attacker.PlayerPawn.Origin;
            var kvel = attacker.PlayerPawn.Velocity;
            float kYaw = attacker.PlayerPawn.EyeAngles.Yaw;
            double kSpeed = Math.Sqrt(kvel.X * kvel.X + kvel.Y * kvel.Y);
            bool recentBurstMove = _bursts.TryGetValue(asid, out var kb) && tick - kb.LastTick <= (int)Math.Ceiling(0.6 * Math.Max(1, tickRate)) && !kb.LastProperStrafe;
            _lastKillCtx[asid] = (tick, kpos.X, kpos.Y, kYaw, NormalizeWeapon(rawWeapon), kSpeed > 65.0 || recentBurstMove, false, false);
        }

        if (isLive)
        {
            var aDisc = GetDisc(a);
            if (_roundNum is >= 1 and <= 12) aDisc.H1Kills++;
            else if (_roundNum is >= 13 and <= 24) aDisc.H2Kills++;
        }
        if (headshot) a.Headshots++;
        if (aTeam is 2 or 3)
        {
            var side = GetSide(a, aTeam);
            side.Kills++;
            if (headshot) side.Headshots++;
        }

        int aEq = GetLiveEquipValue(attacker);
        int vEq = GetLiveEquipValue(victim);
        if (vEq > 0) GetLegacyOppEcon(a, vEq).Kills++;
        GetContextEcon(a, aEq, vEq).Kills++;

        if (attacker.PlayerPawn != null)
        {
            var apos = attacker.PlayerPawn.Origin;
            var vp2 = victim.PlayerPawn;
            float? vx = vp2 != null ? vp2.Origin.X : null;
            float? vy = vp2 != null ? vp2.Origin.Y : null;
            var kdM = GetDistanceMeters(attacker.PlayerPawn, vp2);
            int? kDist = kdM.HasValue ? (int)Math.Round(kdM.Value) : null;
            AddHeatPoint(a, apos.X, apos.Y, "k", aTeam, _roundNum, NormalizeWeapon(rawWeapon), headshot, vx, vy, kDist, z: apos.Z, tick: tick);
        }
        if (isLive) _roundKast.Add(asid);

        var w = NormalizeWeapon(rawWeapon);
        int hurtWin = Math.Max(1, (int)(tickRate * 0.25));
        if (_bursts.TryGetValue(asid, out var ab) && tick - ab.LastTick <= hurtWin)
        {
            if (IsAltWeaponAlias(w, ab.Weapon)) w = ab.Weapon;
            if (ab.Weapon == w && !ab.InCombat)
            {
                ab.InCombat = true;
                FlushBurst(asid, ab);
            }
        }

        if (IsTrackedFirearm(w))
        {
            var ws = GetWeapon(asid, w);
            ws.Kills++;
            if (headshot) ws.Headshots++;
            if (ab != null && ab.Weapon == w && ab.BulletIndex >= 4 && tick - ab.LastTick <= hurtWin)
                a.SprayKills++;
        }

        // Opening duel: ONLY during live play (never post-round exit kills!)
        if (isLive && !_roundOpeningRecorded && victim.SteamID != 0)
        {
            _roundOpeningRecorded = true;
            a.OpeningWins++;
            if (aTeam is 2 or 3) GetSide(a, aTeam).OpeningWins++;
            var vs = GetOrCreate(victim.SteamID, victim.PlayerName);
            vs.OpeningLosses++;
            if ((int)victim.TeamNum is 2 or 3) GetSide(vs, (int)victim.TeamNum).OpeningLosses++;
        }

        // Trade kill: attacker killed someone who killed a teammate (not self!) within TradeWindowS
        if (isLive)
        {
            int tradeTicks = (int)Math.Ceiling(TradeWindowS * Math.Max(1, tickRate));
            var tradedDeath = _roundDeaths.LastOrDefault(d => d.Killer == victim.SteamID && d.Team == aTeam && d.Victim != asid && tick - d.Tick <= tradeTicks);
            if (tradedDeath.Victim != 0)
            {
                a.TradeKills++;
                a.TradeTimeMsSum += Math.Max(0, tick - tradedDeath.Tick) * 1000.0 / Math.Max(1, tickRate);
                a.TradeTimeCount++;
            }
        }

        // Range band kills/deaths
        var distM = GetDistanceMeters(attacker.PlayerPawn, victim.PlayerPawn);
        if (distM.HasValue)
        {
            if (distM.Value < 10.0) { a.RangeClose.Kills++; if (victim.SteamID != 0) GetOrCreate(victim.SteamID).RangeClose.Deaths++; }
            else if (distM.Value <= 22.0) { a.RangeMid.Kills++; if (victim.SteamID != 0) GetOrCreate(victim.SteamID).RangeMid.Deaths++; }
            else { a.RangeLong.Kills++; if (victim.SteamID != 0) GetOrCreate(victim.SteamID).RangeLong.Deaths++; }
        }
    }

    public List<PlayerMatchStats> Finalize(
        string matchId,
        string mapName,
        string mapDisplay,
        long playedAtUtc,
        IReadOnlyList<ParsedRound> parsedRounds)
    {
        FlushAllBursts();
        _aim.EndRound();

        // Merge clutch counts + per-tier breakdown (1v1 / 1v2 / 1v3 / 1v4+) including smart 1vX saves
        foreach (var r in parsedRounds)
        {
            foreach (var (sid, opp) in r.Clutch1vXBySteamId)
            {
                if (opp < 1 || sid == 0) continue;
                var s = GetOrCreate(sid);
                s.ClutchesAttempted++;
                bool won = r.ClutchWonBySteamId.TryGetValue(sid, out var w) && w;
                bool saved = !won && r.SurvivedSteamIds != null && r.SurvivedSteamIds.Contains(sid);
                if (won) s.ClutchesWon++;
                var tier = opp switch
                {
                    1 => s.Clutch1v1 ??= new ClutchTierStats(),
                    2 => s.Clutch1v2 ??= new ClutchTierStats(),
                    3 => s.Clutch1v3 ??= new ClutchTierStats(),
                    _ => s.Clutch1v4Plus ??= new ClutchTierStats(),
                };
                tier.Attempts++;
                if (won) tier.Wins++;
                else if (saved) tier.Saves++;
            }
        }

        var result = new List<PlayerMatchStats>(_stats.Count);
        foreach (var (sid, s) in _stats)
        {
            if (s.RoundsPlayed == 0 && s.Kills == 0 && s.Deaths == 0) continue;
            s.MatchId = matchId;
            s.Map = mapName;
            s.MapDisplay = mapDisplay;
            s.PlayedAtUtc = playedAtUtc;
            s.WonMatch = s.RoundsWon > (s.RoundsPlayed - s.RoundsWon);
            if (_weapons.TryGetValue(sid, out var wd))
                s.Weapons = wd.Values
                    .Where(w => w.Shots > 0 || w.Kills > 0 || w.Damage > 0)
                    .OrderByDescending(w => w.Kills)
                    .ThenByDescending(w => w.Shots)
                    .ToList();
            s.AimFights = _aim.GetFights(sid);
            s.Rating = CoachingEngine.ComputeLocalRating(s);
            result.Add(s);
        }
        return result;
    }

    /// <summary>Eye position; uses the crouch amount because the ducked flag flips by 18 units at once.</summary>
    private static AimPoint EyePoint(CCSPlayerPawn pawn)
    {
        var o = pawn.Origin;
        return new AimPoint(o.X, o.Y, o.Z + 64.0 - 18.0 * (pawn.MovementServices?.DuckAmount ?? 0f));
    }

    private static AimPoint ChestPoint(CCSPlayerPawn pawn)
    {
        var o = pawn.Origin;
        return new AimPoint(o.X, o.Y, o.Z + 48.0 - 14.0 * (pawn.MovementServices?.DuckAmount ?? 0f));
    }

    private static List<(ulong Sid, AimPoint Chest)> LivingEnemies(CCSPlayerController shooter, IReadOnlyList<CCSPlayerController> players)
    {
        var enemies = new List<(ulong, AimPoint)>(5);
        for (int i = 0; i < players.Count; i++)
        {
            var p = players[i];
            if (p != null && p.SteamID != 0 && p.PawnIsAlive && p.TeamNum != shooter.TeamNum && p.PlayerPawn is { } pawn)
                enemies.Add((p.SteamID, ChestPoint(pawn)));
        }
        return enemies;
    }

    /// <summary>The visible enemy closest to the crosshair (within 22 degrees) when a spray starts, or 0.</summary>
    private ulong PickSprayTarget(CCSPlayerController shooter, CCSPlayerPawn pawn, IReadOnlyList<CCSPlayerController> players)
    {
        ulong targetSid = 0;

        var shooterSid = shooter.SteamID;
        int vSlot = (int)shooter.EntityIndex.Value - 1;
        int word = vSlot >= 0 ? (vSlot >> 5) : -1;
        uint bit = vSlot >= 0 ? (1u << (vSlot & 31)) : 0u;

        var look = pawn.EyeAngles;
        var eye = EyePoint(pawn);
        double bestErr = 22.0;

        for (int i = 0; i < players.Count; i++)
        {
            var p = players[i];
            if (p == null || p.SteamID == 0 || p.SteamID == shooterSid || !p.PawnIsAlive || p.TeamNum == shooter.TeamNum)
                continue;

            var vp = p.PlayerPawn;
            if (vp == null) continue;

            var mask = vp.EntitySpottedState?.SpottedByMask;
            bool liveSpotted = mask != null && word >= 0 && word < mask.Length && (mask[word] & bit) != 0;
            if (!liveSpotted && !_spottedStartTick.ContainsKey((shooterSid, p.SteamID)))
                continue;

            if (!SprayTrack.TryAngles(eye, ChestPoint(vp), out var pitch, out var yaw))
                continue;

            double dYaw = NormalizeAngle(look.Yaw - yaw);
            double dPitch = NormalizeAngle(look.Pitch - pitch);
            double err = Math.Sqrt(dYaw * dYaw + dPitch * dPitch);
            if (err < bestErr)
            {
                bestErr = err;
                targetSid = p.SteamID;
            }
        }
        return targetSid;
    }

    private void SampleOpeningShotTelemetry(CCSPlayerController shooter, CCSPlayerPawn pawn, IReadOnlyList<CCSPlayerController> players, int tick)
    {
        var shooterSid = shooter.SteamID;
        int vSlot = (int)shooter.EntityIndex.Value - 1;
        int word = vSlot >= 0 ? (vSlot >> 5) : -1;
        uint bit = vSlot >= 0 ? (1u << (vSlot & 31)) : 0u;

        var eye = pawn.EyeAngles;
        var orig = pawn.Origin;
        double eyeZ = orig.Z + (pawn.MovementServices?.Ducked == true ? 46.0 : 64.0);

        for (int i = 0; i < players.Count; i++)
        {
            var p = players[i];
            if (p == null || p.SteamID == 0 || p.SteamID == shooterSid || !p.PawnIsAlive || p.TeamNum == shooter.TeamNum) continue;

            var vp = p.PlayerPawn;
            if (vp == null) continue;

            // Require actual visibility (live SpottedByMask or recent visibility sample) — never measure pre-aim through solid walls!
            var mask = vp.EntitySpottedState?.SpottedByMask;
            bool liveSpotted = mask != null && word >= 0 && word < mask.Length && (mask[word] & bit) != 0;
            if (!liveSpotted && !_spottedStartTick.ContainsKey((shooterSid, p.SteamID)))
                continue;

            var vo = vp.Origin;
            double dx = vo.X - orig.X;
            double dy = vo.Y - orig.Y;
            double targetHeadZ = vo.Z + (vp.MovementServices?.Ducked == true ? 44.0 : 62.0);
            double dz = targetHeadZ - eyeZ;
            double horiz = Math.Sqrt(dx * dx + dy * dy);
            if (horiz < 10.0) continue;

            double targetYaw = Math.Atan2(dy, dx) * (180.0 / Math.PI);
            double targetPitch = -Math.Atan2(dz, horiz) * (180.0 / Math.PI);
            float dYaw = (float)Math.Abs(NormalizeAngle(eye.Yaw - targetYaw));
            float dPitch = (float)NormalizeAngle(targetPitch - eye.Pitch); // negative = aiming below head
            float total = (float)Math.Sqrt(dYaw * dYaw + dPitch * dPitch);

            // Cap at 32 deg so 140 deg rear-ambush spin flicks do not pollute passive pre-aim error
            if (total <= 32f)
                _lastShotAimByPair[(shooterSid, p.SteamID)] = (tick, total, dPitch);
        }
    }

    private static (string Reason, string Tip) BuildDeathAnalysis(
        string killWeapon,
        bool headshot,
        int? distM,
        string caughtItem,
        int badReloadClip,
        bool selfBlind,
        bool greedyRepeek,
        int distinctAttackers,
        int unusedUtilCount,
        int unusedUtilValue,
        double? mateDistM,
        bool manUp,
        bool postPlantT,
        bool b1HitLost,
        bool swungAfterKill,
        int ownAlive,
        int oppAlive)
    {
        var tags = new List<string>(3);
        string? tip = null;

        if (!string.IsNullOrEmpty(caughtItem))
        {
            tags.Add($"Caught holding {caughtItem}");
            tip ??= "Check angles or get behind cover before you switch off your gun.";
        }
        if (badReloadClip >= BadReloadMinClip)
        {
            tags.Add($"Died mid-reload ({badReloadClip} bullets left)");
            tip ??= "Ten bullets is enough for two kills. Get behind cover before you reload.";
        }
        if (selfBlind)
        {
            tags.Add("Died blinded by your own flash");
            tip ??= "Throw flashes out of your own view, or bounce them further past the corner.";
        }
        if (greedyRepeek)
        {
            tags.Add("Re-peeked the same angle after a kill");
            tip ??= "After your first kill, fall back and move instead of swinging the same line.";
        }
        if (distinctAttackers >= 2)
        {
            tags.Add($"Shot by {distinctAttackers} enemies within 2.5s");
            tip ??= "Clear one angle at a time, or smoke one off, so you only fight one enemy.";
        }
        if (unusedUtilCount >= 2)
        {
            tags.Add($"{unusedUtilCount} unused grenades (${unusedUtilValue})");
            tip ??= "Throw your grenades before you take a fight.";
        }
        if (mateDistM is >= 16.0)
        {
            tags.Add($"Isolated (nearest teammate {mateDistM.Value:0} m away)");
            tip ??= "Stay 8 to 12 m from a teammate so they can trade you.";
        }
        if (manUp)
        {
            tags.Add($"Died a player up ({ownAlive}v{oppAlive})");
            tip ??= "When you're a player up, hold a crossfire and let them walk into two guns.";
        }
        else if (postPlantT)
        {
            tags.Add("Died as T after the plant");
            tip ??= "After the plant, play time. Peek when they tap the bomb, or with a teammate.";
        }
        if (b1HitLost)
        {
            tags.Add("Hit first but lost the fight");
            tip ??= "Pull down sooner, or strafe out after a missed burst.";
        }
        else if (swungAfterKill)
        {
            tags.Add("Swung immediately after getting a kill");
            tip ??= "Expect a trade after your kill. Get behind cover first.";
        }

        if (tags.Count == 0)
        {
            var distTxt = distM.HasValue ? $" at {distM.Value}m" : "";
            tags.Add($"Lost a 1v1{(headshot ? " (HS)" : "")}{distTxt}");
            tip = killWeapon is "awp" or "ssg08"
                ? "Don't peek a sniper dry. Jump-spot, smoke or flash first."
                : distM is <= 9
                    ? "Flash or molotov close corners before you swing."
                    : "Stay closer to cover, or swing off a teammate's flash.";
        }

        if (tags.Count > 3) tags.RemoveRange(3, tags.Count - 3);
        return (string.Join(" · ", tags), tip ?? "Stay close to cover, and fight with a grenade or a teammate.");
    }

    private static (double X, double Y, double Z) AngleToForward(float pitchDeg, float yawDeg)
    {
        double pitchRad = -pitchDeg * (Math.PI / 180.0);
        double yawRad = yawDeg * (Math.PI / 180.0);
        double cp = Math.Cos(pitchRad);
        return (cp * Math.Cos(yawRad), cp * Math.Sin(yawRad), Math.Sin(pitchRad));
    }

    private static (int Count, int Value) CountUnusedUtility(CsDemoParser parser, CCSPlayerPawn? pawn)
    {
        if (pawn?.WeaponServices?.MyWeapons == null) return (0, 0);
        int count = 0, value = 0;
        foreach (var wh in pawn.WeaponServices.MyWeapons)
        {
            var wep = wh.Get(parser);
            if (wep == null) continue;
            var cls = wep.ServerClass?.Name ?? "";
            if (cls.Contains("Flashbang", StringComparison.OrdinalIgnoreCase)) { count++; value += 200; }
            else if (cls.Contains("SmokeGrenade", StringComparison.OrdinalIgnoreCase)) { count++; value += 300; }
            else if (cls.Contains("HEGrenade", StringComparison.OrdinalIgnoreCase)) { count++; value += 300; }
            else if (cls.Contains("Molotov", StringComparison.OrdinalIgnoreCase)) { count++; value += 400; }
            else if (cls.Contains("Incendiary", StringComparison.OrdinalIgnoreCase)) { count++; value += 500; }
        }
        return (count, value);
    }

    private static double? GetDistanceMeters(CCSPlayerPawn? a, CCSPlayerPawn? b)
    {
        if (a == null || b == null) return null;
        var ao = a.Origin;
        var bo = b.Origin;
        double dx = ao.X - bo.X, dy = ao.Y - bo.Y, dz = ao.Z - bo.Z;
        return Math.Sqrt(dx * dx + dy * dy + dz * dz) / UnitsPerMeter;
    }

    internal static double NormalizeAngle(double deg)
    {
        while (deg > 180.0) deg -= 360.0;
        while (deg < -180.0) deg += 360.0;
        return deg;
    }

    private static string NormalizeWeapon(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var w = raw.Trim().ToLowerInvariant();
        if (w.StartsWith("weapon_", StringComparison.Ordinal)) w = w[7..];
        return w;
    }

    internal static bool IsTrackedFirearm(string w) => w is
        "ak47" or "m4a1" or "m4a1_silencer" or "aug" or "sg556" or "famas" or "galilar" or
        "awp" or "ssg08" or "scar20" or "g3sg1" or
        "deagle" or "usp_silencer" or "hkp2000" or "glock" or "p250" or "fiveseven" or "tec9" or "cz75a" or "elite" or "revolver" or
        "mp9" or "mac10" or "mp7" or "mp5sd" or "ump45" or "p90" or "bizon" or
        "nova" or "xm1014" or "mag7" or "sawedoff" or
        "m249" or "negev" or "taser";

    internal static bool IsBodyTargetWeapon(string w) => w is
        "awp" or "scar20" or "g3sg1" or "nova" or "xm1014" or "mag7" or "sawedoff" or "taser";

    internal static bool IsAltWeaponAlias(string hurtWeapon, string firedWeapon) => (hurtWeapon, firedWeapon) switch
    {
        ("m4a1", "m4a1_silencer") => true,
        ("hkp2000", "usp_silencer") => true,
        ("mp7", "mp5sd") => true,
        ("deagle", "revolver") => true,
        _ => false,
    };

    private static bool IsSprayPatternWeapon(string w) => w is
        "ak47" or "m4a1" or "m4a1_silencer" or "aug" or "sg556" or "famas" or "galilar" or
        "mp9" or "mac10" or "mp7" or "mp5sd" or "ump45" or "p90" or "bizon" or "m249";

    private static bool IsPrecisionStrafeWeapon(string w) => w is
        "ak47" or "m4a1" or "m4a1_silencer" or "aug" or "sg556" or "famas" or "galilar" or
        "awp" or "ssg08" or "scar20" or "g3sg1" or
        "deagle" or "revolver" or "usp_silencer" or "hkp2000" or "p250" or "cz75a";

    private static bool IsPrimaryRifleOrSniper(string w) => w is
        "ak47" or "m4a1" or "m4a1_silencer" or "aug" or "sg556" or "famas" or "galilar" or
        "awp" or "ssg08" or "scar20" or "g3sg1";

    internal static double GetStrafeSpeedThreshold(string w, bool isScoped = false) => w switch
    {
        "awp" or "scar20" or "g3sg1" => isScoped ? 34.0 : 68.0,
        "aug" => isScoped ? 51.0 : 74.8,
        "sg556" => isScoped ? 51.0 : 71.4,
        "ak47" or "galilar" => 73.1,
        "m4a1" or "famas" => 76.5,
        "m4a1_silencer" or "ssg08" or "deagle" => 78.2,
        "revolver" => 61.2,
        _ => 81.6,
    };
}

internal readonly record struct AimPoint(double X, double Y, double Z);

/// <summary>
/// One spray, bullet by bullet. Recoil compensation is measured relative to the enemy being sprayed, so
/// tracking a moving enemy or switching to another one is not mistaken for recoil control.
/// Hits decide which enemy that is; see <see cref="Resolve"/>.
/// </summary>
internal sealed class SprayTrack(ulong startTarget)
{
    /// <param name="Enemies">Last known position of every enemy seen since the spray started; the dead keep theirs.</param>
    private sealed record Bullet(int Index, AimPoint Eye, double Pitch, double Yaw, Dictionary<ulong, AimPoint> Enemies)
    {
        public List<ulong> Hits { get; } = [];
    }

    private readonly List<Bullet> _bullets = [];

    public void AddBullet(int index, AimPoint eye, double pitch, double yaw, IEnumerable<(ulong Sid, AimPoint Chest)> livingEnemies)
    {
        var enemies = _bullets.Count > 0 ? new Dictionary<ulong, AimPoint>(_bullets[^1].Enemies) : [];
        foreach (var (sid, chest) in livingEnemies)
            enemies[sid] = chest;
        _bullets.Add(new Bullet(index, eye, pitch, yaw, enemies));
    }

    public void AddHit(int bulletIndex, ulong victim)
    {
        if (_bullets.Count > 0 && _bullets[^1].Index == bulletIndex)
            _bullets[^1].Hits.Add(victim);
    }

    /// <summary>
    /// Pull-down and sideways compensation per bullet, relative to the first bullet. After a switch the new
    /// enemy is measured with the same aim offset (such as head height) the spray started with.
    /// </summary>
    public IEnumerable<(int BulletIndex, double DPitch, double DYaw)> Resolve()
    {
        if (_bullets.Count == 0) yield break;
        var first = _bullets[0];
        if (startTarget == 0 || !first.Enemies.ContainsKey(startTarget))
        {
            // Nobody in sight at the start (wallbang, smoke): plain mouse movement.
            foreach (var b in _bullets)
                yield return (b.Index,
                    CoachingTelemetryAccumulator.NormalizeAngle(b.Pitch - first.Pitch),
                    -CoachingTelemetryAccumulator.NormalizeAngle(b.Yaw - first.Yaw));
            yield break;
        }

        var (anchorPitch, anchorYaw) = AimOffset(first, startTarget);
        var targets = ResolveTargets(anchorYaw);
        double pitch = 0, yaw = 0;
        for (int i = 0; i < _bullets.Count; i++)
        {
            var b = _bullets[i];
            // On top of the enemy there is no meaningful direction, so the previous value carries on.
            if (i > 0 && TryAngles(b.Eye, b.Enemies[targets[i]], out _, out _))
            {
                var (offPitch, offYaw) = AimOffset(b, targets[i]);
                pitch = CoachingTelemetryAccumulator.NormalizeAngle(offPitch - anchorPitch);
                yaw = -CoachingTelemetryAccumulator.NormalizeAngle(offYaw - anchorYaw);
            }
            yield return (b.Index, pitch, yaw);
        }
    }

    /// <summary>
    /// The enemy each bullet was meant for. A hit on someone else proves a switch; the bullets between the
    /// last hit on the old enemy and that hit are split where the aim moved from one to the other.
    /// </summary>
    private ulong[] ResolveTargets(double anchorYaw)
    {
        var targets = new ulong[_bullets.Count];
        ulong current = startTarget;
        int lastConfirmed = 0;
        for (int i = 0; i < _bullets.Count; i++)
        {
            targets[i] = current;
            var hits = _bullets[i].Hits;
            if (hits.Contains(current)) lastConfirmed = i;
            else if (hits.Find(_bullets[i].Enemies.ContainsKey) is var next and not 0)
            {
                for (int k = FindSwitch(lastConfirmed + 1, i, current, next, anchorYaw); k <= i; k++)
                    targets[k] = next;
                current = next;
                lastConfirmed = i;
            }
        }
        return targets;
    }

    private int FindSwitch(int from, int hit, ulong oldEnemy, ulong newEnemy, double anchorYaw)
    {
        double Miss(int i, ulong enemy) => _bullets[i].Enemies.ContainsKey(enemy)
            ? Math.Abs(CoachingTelemetryAccumulator.NormalizeAngle(AimOffset(_bullets[i], enemy).Yaw - anchorYaw))
            : 180.0;

        // Start with every bullet on the new enemy, then hand them to the old one while that fits better.
        int best = from;
        double cost = 0, bestCost = 0;
        for (int i = from; i < hit; i++)
        {
            cost += Miss(i, oldEnemy) - Miss(i, newEnemy);
            if (cost < bestCost) (bestCost, best) = (cost, i + 1);
        }
        return best;
    }

    private static (double Pitch, double Yaw) AimOffset(Bullet b, ulong enemy)
    {
        TryAngles(b.Eye, b.Enemies[enemy], out var pitch, out var yaw);
        return (CoachingTelemetryAccumulator.NormalizeAngle(b.Pitch - pitch), CoachingTelemetryAccumulator.NormalizeAngle(b.Yaw - yaw));
    }

    /// <summary>Source 2 view angles from one point to another; false when they are too close to have a direction.</summary>
    internal static bool TryAngles(AimPoint from, AimPoint to, out double pitch, out double yaw)
    {
        double dx = to.X - from.X, dy = to.Y - from.Y;
        double horiz = Math.Sqrt(dx * dx + dy * dy);
        pitch = -Math.Atan2(to.Z - from.Z, horiz) * (180.0 / Math.PI);
        yaw = Math.Atan2(dy, dx) * (180.0 / Math.PI);
        return horiz >= 10.0;
    }
}

/// <summary>
/// Collects, per player and enemy, which bullets hit where, how the others missed, and which hits came back.
/// The server judges a shot by what the shooter's screen showed, so enemies are put back to that moment.
/// Without it the aim line of a hit on a running enemy is off by about a body width.
/// </summary>
internal sealed class AimReviewTracker
{
    internal const int MaxFightsPerPlayer = 120;
    private const int MaxShotsPerFight = 40;
    private const int PoseTicks = 128;           // 2 s; far more than any playable delay
    private const int FightGapTicks = 192;       // 3 s without a shot ends a fight
    private const int EvidenceTicks = 48;        // 0.75 s
    private const double MaxAimErrorDeg = 12.0;  // further off than this is not a shot at that enemy
    internal const double StandingHeight = 72.0;
    private const double CrouchDrop = 18.0;
    private const double BodyHalfWidth = 14.0;
    private const double HeadHalfWidth = 6.0;
    private const double NeckHeight = 60.0;
    private const double UnitsPerMeter = 39.37;

    private readonly record struct Pose(int Tick, AimPoint Feet, double Duck);
    private readonly record struct Bullet(int GameTick, AimPoint Origin, double Pitch, double Yaw, double RenderTick);
    /// <param name="X">Units right of the enemy's middle.</param>
    /// <param name="Y">Height above the feet on a standing body.</param>
    internal readonly record struct Offset(double X, double Y, double ErrorDeg, double DistM);

    private sealed class Shot
    {
        public int Tick, BulletIndex, HitGroup, Damage;
        public bool Seen, Moving;
        public Offset Aim;
        public Bullet Line;
    }

    private sealed class Fight
    {
        public required AimFight Data;
        public ulong Owner;
        public int LastTick;
        public readonly List<Shot> Shots = [];
        public readonly List<int> HitTakenTicks = [];
    }

    private readonly Dictionary<ulong, Pose[]> _poses = [];
    private readonly Dictionary<uint, Bullet> _bullets = [];
    private readonly Dictionary<(ulong Owner, ulong Enemy), Fight> _open = [];
    private readonly Dictionary<ulong, (int Tick, ulong Target, Shot Shot)> _lastShot = [];
    private readonly Dictionary<ulong, List<AimFight>> _done = [];

    public void Reset()
    {
        _open.Clear();
        _done.Clear();
        _poses.Clear();
        _bullets.Clear();
        _lastShot.Clear();
    }

    public void AddPose(ulong sid, int gameTick, AimPoint feet, double duck)
    {
        if (gameTick < 0) return;
        if (!_poses.TryGetValue(sid, out var ring))
        {
            _poses[sid] = ring = new Pose[PoseTicks];
            Array.Fill(ring, new Pose(-1, default, 0));
        }
        ring[gameTick % PoseTicks] = new Pose(gameTick, feet, duck);
    }

    public void AddBullet(uint pawnIndex, int gameTick, AimPoint origin, double pitch, double yaw, double renderTick) =>
        _bullets[pawnIndex] = new Bullet(gameTick, origin, pitch, yaw, renderTick);

    /// <summary>Must be called in the tick of the matching <see cref="AddBullet"/>; shots without one are not judged.</summary>
    public void AddShot(ulong shooter, int side, uint pawnIndex, int round, int tick, string weapon, int bulletIndex, bool moving,
        IReadOnlyList<(ulong Sid, string Name, bool Seen)> enemies)
    {
        _lastShot.Remove(shooter);
        if (!_bullets.Remove(pawnIndex, out var line)) return;

        (ulong Sid, string Name, bool Seen) target = (0, "", false);
        Offset aim = default;
        double best = MaxAimErrorDeg;
        foreach (var e in enemies)
        {
            if (!TryAim(line, e.Sid, out var o)) continue;
            // Someone on screen is a more likely target than someone behind a wall
            double score = e.Seen ? o.ErrorDeg : o.ErrorDeg * 1.5 + 1.0;
            if (score >= best) continue;
            (best, target, aim) = (score, e, o);
        }
        var shot = new Shot { Tick = tick, BulletIndex = bulletIndex, Moving = moving, Seen = target.Seen, Aim = aim, Line = line };
        _lastShot[shooter] = (tick, target.Sid, shot);
        if (target.Sid == 0) return;
        var fight = GetFight(shooter, target.Sid, target.Name, side, round, tick);
        if (fight.Shots.Count == 0) fight.Data.DistM = (int)Math.Round(aim.DistM);
        fight.Data.Weapon = weapon;
        fight.Shots.Add(shot);
    }

    public void AddHit(ulong attacker, string attackerName, int attackerSide, ulong victim, string victimName, string weapon,
        int hitGroup, int damage, int round, int tick)
    {
        var taken = GetFight(victim, attacker, attackerName, attackerSide == 3 ? 2 : 3, round, tick);
        taken.Data.HitsTaken.Add(new AimHitTaken(hitGroup, damage));
        taken.Data.EnemyWeapon = weapon;
        taken.HitTakenTicks.Add(tick);

        if (!_lastShot.TryGetValue(attacker, out var last) || last.Tick != tick) return;
        var shot = last.Shot;
        if (last.Target != victim)
        {
            if (shot.HitGroup != 0 || !TryAim(shot.Line, victim, out var aim)) return; // went through the first enemy
            string firedWith = weapon;
            if (last.Target != 0 && _open.TryGetValue((attacker, last.Target), out var wrong))
            {
                wrong.Shots.Remove(shot);
                if (wrong.Data.Weapon.Length > 0) firedWith = wrong.Data.Weapon;
            }
            var right = GetFight(attacker, victim, victimName, attackerSide, round, tick);
            if (right.Shots.Count == 0) right.Data.DistM = (int)Math.Round(aim.DistM);
            right.Data.Weapon = firedWith;
            shot.Aim = aim;
            right.Shots.Add(shot);
            _lastShot[attacker] = (tick, victim, shot);
        }
        // Shotguns report several hits for one shell: keep the head if it was hit
        shot.Damage += damage;
        if (shot.HitGroup != 1) shot.HitGroup = hitGroup is >= 1 and <= 8 ? hitGroup : Math.Max(2, shot.HitGroup);
    }

    public void AddKill(ulong attacker, ulong victim, int tick)
    {
        if (_open.TryGetValue((attacker, victim), out var won) && tick - won.LastTick <= FightGapTicks) won.Data.Killed = true;
        if (_open.TryGetValue((victim, attacker), out var lost) && tick - lost.LastTick <= FightGapTicks) lost.Data.Died = true;
    }

    public void EndRound()
    {
        foreach (var f in _open.Values) Close(f);
        _open.Clear();
        _bullets.Clear();
        _lastShot.Clear();
    }

    public List<AimFight> GetFights(ulong sid) =>
        _done.TryGetValue(sid, out var list) ? [.. list.OrderBy(f => f.Tick).Take(MaxFightsPerPlayer)] : [];

    private Fight GetFight(ulong owner, ulong enemy, string enemyName, int side, int round, int tick)
    {
        if (_open.TryGetValue((owner, enemy), out var f))
        {
            if (tick - f.LastTick <= FightGapTicks)
            {
                f.LastTick = tick;
                return f;
            }
            Close(f);
        }
        f = new Fight { Data = new AimFight { Round = round, Tick = tick, Side = side, Enemy = enemyName }, Owner = owner, LastTick = tick };
        _open[(owner, enemy)] = f;
        return f;
    }

    private void Close(Fight f)
    {
        // Shots count only near proof that the two could see each other; the rest is spam through walls and smoke
        var proof = f.Shots.Where(s => s.Seen || s.HitGroup != 0).Select(s => s.Tick).Concat(f.HitTakenTicks).ToList();
        foreach (var s in f.Shots)
        {
            if (f.Data.Shots.Count >= MaxShotsPerFight) break;
            if (!proof.Exists(t => Math.Abs(t - s.Tick) <= EvidenceTicks)) continue;
            f.Data.Shots.Add(new AimShot(s.BulletIndex, s.HitGroup, Math.Min(100, s.Damage),
                (int)Math.Round(s.Aim.X), (int)Math.Round(s.Aim.Y), s.HitGroup != 0 ? null : MissCause(s.Aim, s.BulletIndex, s.Moving)));
        }
        if (f.Data.Shots.Count == 0 && f.Data.HitsTaken.Count == 0) return;
        if (!_done.TryGetValue(f.Owner, out var list)) _done[f.Owner] = list = [];
        list.Add(f.Data);
    }

    /// <summary>Whether the aim line crossed the body itself.</summary>
    internal static bool IsOnBody(double x, double y) =>
        y >= 0 && y <= StandingHeight && Math.Abs(x) <= HalfWidthAt(y);

    internal static double HalfWidthAt(double y) => y > NeckHeight ? HeadHalfWidth : BodyHalfWidth;

    internal static string MissCause(Offset aim, int bulletIndex, bool moving) =>
        IsOnBody(aim.X, aim.Y) ? (moving ? "m" : "s") : bulletIndex >= 4 ? "r" : "a";

    private bool TryAim(Bullet b, ulong enemy, out Offset offset)
    {
        offset = default;
        // Poses are stored after the tick they belong to, so the screen of tick t shows the pose of t - 1
        if (!TryPose(enemy, b.RenderTick - 1, out var pose) && !TryPose(enemy, b.GameTick - 1, out pose)) return false;
        return TryOffset(b.Origin, b.Pitch, b.Yaw, pose.Feet, pose.Duck, out offset);
    }

    /// <summary>Where an aim line passes an enemy; false when it points away or the two are on top of each other.</summary>
    internal static bool TryOffset(AimPoint origin, double pitch, double yaw, AimPoint feet, double duck, out Offset offset)
    {
        offset = default;
        double dx = feet.X - origin.X, dy = feet.Y - origin.Y;
        double dist = Math.Sqrt(dx * dx + dy * dy);
        if (dist < 20.0) return false;
        double turn = CoachingTelemetryAccumulator.NormalizeAngle(yaw - Math.Atan2(dy, dx) * (180.0 / Math.PI));
        if (Math.Abs(turn) > 60.0 || Math.Abs(pitch) > 85.0) return false;
        double rad = turn * (Math.PI / 180.0);
        double x = -dist * Math.Tan(rad);
        double y = origin.Z - Math.Tan(pitch * (Math.PI / 180.0)) * dist / Math.Cos(rad) - feet.Z;
        double height = StandingHeight - CrouchDrop * Math.Clamp(duck, 0, 1);
        double offX = Math.Max(0, Math.Abs(x) - BodyHalfWidth), offY = y < 0 ? -y : Math.Max(0, y - height);
        double error = Math.Atan2(Math.Sqrt(offX * offX + offY * offY), dist) * (180.0 / Math.PI);
        offset = new Offset(x, y * StandingHeight / height, error, dist / UnitsPerMeter);
        return double.IsFinite(offset.X) && double.IsFinite(offset.Y);
    }

    private bool TryPose(ulong sid, double tick, out Pose pose)
    {
        pose = default;
        int t0 = (int)Math.Floor(tick);
        if (t0 < 0 || !_poses.TryGetValue(sid, out var ring)) return false;
        var a = ring[t0 % PoseTicks];
        if (a.Tick != t0) return false;
        var b = ring[(t0 + 1) % PoseTicks];
        if (b.Tick != t0 + 1) b = a;
        double f = tick - t0;
        pose = new Pose(t0, new AimPoint(
            a.Feet.X + (b.Feet.X - a.Feet.X) * f, a.Feet.Y + (b.Feet.Y - a.Feet.Y) * f, a.Feet.Z + (b.Feet.Z - a.Feet.Z) * f),
            a.Duck + (b.Duck - a.Duck) * f);
        return true;
    }
}
