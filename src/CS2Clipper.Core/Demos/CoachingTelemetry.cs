using DemoFile;
using DemoFile.Game.Cs;

namespace CS2Clipper.Core.Demos;

/// <summary>
/// Single-pass Tier 1 + Tier 2 telemetry accumulator attached inside <see cref="DemoAnalyzer.ParseAsync"/>.
/// Collects core impact, utility, trade/opening duels, counter-strafing velocity, burst vs spray
/// accuracy, time-to-damage, hitgroup distribution, range bands, and pre-aim crosshair error.
/// </summary>
internal sealed class CoachingTelemetryAccumulator
{
    private const double TradeWindowS = 5.0;
    private const double BurstGapS = 0.28;
    private const double TtdWindowS = 1.6;
    private const double UnitsPerMeter = 39.37;

    private readonly Dictionary<ulong, PlayerMatchStats> _stats = new();
    private readonly Dictionary<ulong, Dictionary<string, WeaponCoachingStats>> _weapons = new();
    private readonly Dictionary<ulong, int> _playerTeam = new();
    private const int MaxSprayBullets = 15;
    private readonly Dictionary<ulong, (int LastTick, int BulletIndex, string Weapon, bool ProperStrafe, float AnchorPitch, float AnchorYaw)> _burst = new();
    private readonly Dictionary<ulong, (int Tick, float ErrDeg, float PitchDeg)> _lastShotAim = new();
    private readonly Dictionary<(ulong Attacker, ulong Victim), int> _firstFireTick = new();
    private readonly Dictionary<(ulong Viewer, ulong Enemy), int> _spottedStartTick = new();
    private readonly Dictionary<(ulong Attacker, ulong Victim), int> _lastHitTick = new();
    private bool _roundInFreezeTime;
    private int _lastVisSampleTick = -100;
    private const double TtdMinMs = 40.0;
    private const double TtdMaxMs = 2000.0;
    private const double TtdMaxDistM = 65.0;
    private const float TtdMaxFovDeg = 55f;

    // Per-round transient state
    private int _roundNum;
    private bool _roundOpeningRecorded;
    private readonly HashSet<ulong> _roundParticipants = new();
    private readonly HashSet<ulong> _roundAlive = new();
    private readonly HashSet<ulong> _roundKast = new();
    private readonly List<(ulong Victim, ulong Killer, int Team, int Tick)> _roundDeaths = new();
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
    private const int MaxHeatPointsPerPlayer = 80;
    private const int BadReloadMinClip = 10;

    private static DisciplineStats GetDisc(PlayerMatchStats s) => s.Discipline ??= new DisciplineStats();

    private static SideMatchStats GetSide(PlayerMatchStats s, int team)
    {
        if (team == 3) return s.SideCt ??= new SideMatchStats();
        return s.SideT ??= new SideMatchStats();
    }

    private static EconBandStats GetEcon(PlayerMatchStats s, int equipValue)
    {
        if (equipValue < 2000) return s.EconEco ??= new EconBandStats();
        if (equipValue < 3900) return s.EconForce ??= new EconBandStats();
        return s.EconFull ??= new EconBandStats();
    }

    private static void AddHeatPoint(PlayerMatchStats s, float x, float y, string kind, int side)
    {
        if (!float.IsFinite(x) || !float.IsFinite(y)) return;
        var list = s.HeatPoints ??= new List<MapHeatPoint>(32);
        if (list.Count >= MaxHeatPointsPerPlayer) return;
        list.Add(new MapHeatPoint((int)Math.Round(x), (int)Math.Round(y), kind, side));
    }

    private static int GetEquipValue(CCSPlayerController? p)
    {
        if (p == null) return 0;
        try { return p.ActionTrackingServices?.MatchStats?.EquipmentValue ?? 0; }
        catch { return 0; }
    }

    private PlayerMatchStats GetOrCreate(ulong sid, string? name = null)
    {
        if (!_stats.TryGetValue(sid, out var s))
        {
            s = new PlayerMatchStats { SteamId64 = sid, PlayerName = name ?? "" };
            _stats[sid] = s;
        }
        else if (!string.IsNullOrWhiteSpace(name))
        {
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
        _burst.Clear();
        _lastShotAim.Clear();
        _firstFireTick.Clear();
        _spottedStartTick.Clear();
        _lastHitTick.Clear();
        _roundInFreezeTime = false;
        _lastVisSampleTick = -100;
        _roundNum = 0;
        _lastTotalRounds = 0;
        ResetRoundState();
    }

    private void ResetRoundState()
    {
        _roundOpeningRecorded = false;
        _roundParticipants.Clear();
        _roundAlive.Clear();
        _roundKast.Clear();
        _roundDeaths.Clear();
        _deathTickByVictim.Clear();
        _recentDamagers.Clear();
        _lastKillTick.Clear();
        _lastKillCtx.Clear();
        _lastFireAfterKillTick.Clear();
        _lastReload.Clear();
        _selfBlindUntilTick.Clear();
        _anyBlindUntilTick.Clear();
        _roundBombPlanted = false;
        _roundInFreezeTime = true;
        _lastVisSampleTick = -100;
        _spottedStartTick.Clear();
        _firstFireTick.Clear();
        _lastHitTick.Clear();
        _burst.Clear();
    }

    public void OnRoundStart()
    {
        _roundNum++;
        ResetRoundState();
    }

    /// <summary>
    /// Samples server-reported line-of-sight visibility (<c>EntitySpottedState.SpottedByMask</c>)
    /// every ~4 ticks during active play for true Leetify-style visibility-to-first-damage TTD.
    /// </summary>
    public void OnVisibilityTick(IEnumerable<CCSPlayerController> playersEnum, int tick, double tickRate)
    {
        if (_roundInFreezeTime || tick - _lastVisSampleTick < 4) return;
        _lastVisSampleTick = tick;
        var players = playersEnum as IReadOnlyList<CCSPlayerController> ?? playersEnum.ToList();

        int maxVisTicks = (int)Math.Ceiling(TtdMaxMs * Math.Max(1, tickRate) / 1000.0);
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
            double vEyeZ = vOrig.Z + 64.0;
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

                // Require reasonable distance and forward FOV so radar spots behind you never start a fake TTD clock
                var eOrig = ep.Origin;
                double dx = eOrig.X - vOrig.X;
                double dy = eOrig.Y - vOrig.Y;
                double dz = (eOrig.Z + 58.0) - vEyeZ;
                double horiz = Math.Sqrt(dx * dx + dy * dy);
                double distM = horiz / UnitsPerMeter;
                if (distM > TtdMaxDistM || horiz < 10.0)
                {
                    _spottedStartTick.Remove(pair);
                    continue;
                }

                double targetYaw = Math.Atan2(dy, dx) * (180.0 / Math.PI);
                double targetPitch = -Math.Atan2(dz, horiz) * (180.0 / Math.PI);
                double dYaw = Math.Abs(NormalizeAngle(vEye.Yaw - targetYaw));
                double dPitch = NormalizeAngle(targetPitch - vEye.Pitch);
                float angle = (float)Math.Sqrt(dYaw * dYaw + dPitch * dPitch);
                if (angle > TtdMaxFovDeg)
                {
                    _spottedStartTick.Remove(pair);
                    continue;
                }

                if (!_spottedStartTick.TryGetValue(pair, out var existing) || tick - existing > maxVisTicks)
                    _spottedStartTick[pair] = tick;
            }
        }
    }

    public void OnRoundFreezeEnd(IEnumerable<CCSPlayerController> players)
    {
        _roundInFreezeTime = false;
        _roundParticipants.Clear();
        _roundAlive.Clear();
        foreach (var p in players)
        {
            if (p.SteamID == 0) continue;
            var team = (int)p.TeamNum;
            if (team is not (2 or 3)) continue;
            _playerTeam[p.SteamID] = team;
            GetOrCreate(p.SteamID, p.PlayerName);
            _roundParticipants.Add(p.SteamID);
            if (p.PawnIsAlive) _roundAlive.Add(p.SteamID);
        }
    }

    public void OnPlayerSpawn(CCSPlayerController? p)
    {
        if (p == null || p.SteamID == 0) return;
        var team = (int)p.TeamNum;
        if (team is not (2 or 3)) return;
        _playerTeam[p.SteamID] = team;
        GetOrCreate(p.SteamID, p.PlayerName);
        _roundParticipants.Add(p.SteamID);
        _roundAlive.Add(p.SteamID);
    }

    public void OnRoundEnd(int winnerTeam, double tickRate)
    {
        _lastTotalRounds = Math.Max(_lastTotalRounds, _roundNum);
        int tradeTicks = (int)Math.Ceiling(TradeWindowS * Math.Max(1, tickRate));

        // Credit traded deaths for anyone whose killer died within TradeWindowS
        for (int i = 0; i < _roundDeaths.Count; i++)
        {
            var d = _roundDeaths[i];
            if (d.Killer == 0) continue;
            bool traded = _roundDeaths.Any(later =>
                later.Victim == d.Killer &&
                later.Tick >= d.Tick &&
                later.Tick - d.Tick <= tradeTicks);
            if (traded)
            {
                var vs = GetOrCreate(d.Victim);
                vs.DeathsTraded++;
                var later = _roundDeaths.First(l => l.Victim == d.Killer && l.Tick >= d.Tick && l.Tick - d.Tick <= tradeTicks);
                vs.DeathTradedMsSum += (later.Tick - d.Tick) * 1000.0 / Math.Max(1, tickRate);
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

            // Save discipline: survived a lost round when heavily outnumbered (<=2 alive vs >=3 enemies)
            if (hasTeam && team != winnerTeam && _roundAlive.Contains(sid))
            {
                int ownAlive = _roundAlive.Count(id => _playerTeam.TryGetValue(id, out var tm) && tm == team);
                int oppAlive = _roundAlive.Count(id => _playerTeam.TryGetValue(id, out var tm) && tm != team);
                if (ownAlive <= 2 && oppAlive >= 3) disc.Saves++;
            }
        }

        ResetRoundState();
    }

    public void OnWeaponFire(CCSPlayerController? shooter, string? rawWeapon, int tick, double tickRate, IEnumerable<CCSPlayerController> players)
    {
        if (shooter == null || shooter.SteamID == 0) return;
        var w = NormalizeWeapon(rawWeapon);
        if (string.IsNullOrEmpty(w)) return;

        var sid = shooter.SteamID;
        var s = GetOrCreate(sid, shooter.PlayerName);

        if (w == "flashbang") { s.FlashesThrown++; return; }
        if (w == "smokegrenade") { s.SmokesThrown++; return; }
        if (w == "hegrenade") { s.HesThrown++; return; }
        if (w is "molotov" or "incgrenade") { s.MolotovsThrown++; return; }
        if (!IsTrackedFirearm(w)) return;

        var ws = GetWeapon(sid, w);
        s.ShotsFired++;
        ws.Shots++;
        if (_lastKillTick.TryGetValue(sid, out var lkTick) && tick > lkTick)
            _lastFireAfterKillTick[sid] = tick;

        // Burst vs spray tracking
        int gapMax = (int)Math.Ceiling(BurstGapS * Math.Max(1, tickRate));
        var pawn = shooter.PlayerPawn;
        float eyePitch = pawn?.EyeAngles.Pitch ?? 0f;
        float eyeYaw = pawn?.EyeAngles.Yaw ?? 0f;
        int bulletIdx = 1;
        float anchorPitch = eyePitch;
        float anchorYaw = eyeYaw;
        if (_burst.TryGetValue(sid, out var prev) && prev.Weapon == w && tick - prev.LastTick <= gapMax)
        {
            bulletIdx = prev.BulletIndex + 1;
            anchorPitch = prev.AnchorPitch;
            anchorYaw = prev.AnchorYaw;
        }

        bool isBlind = _anyBlindUntilTick.TryGetValue(sid, out var bUntil) && tick <= bUntil;
        bool isSpray = bulletIdx >= 4;
        if (!isBlind)
        {
            if (isSpray) s.SprayShots++;
            else s.BurstShots++;
            if (isSpray) ws.SprayShots++;
        }

        // Spray pattern compensation relative to bullet 1 (Source +pitch is down; negate yaw so +X is right)
        if (pawn != null && bulletIdx <= MaxSprayBullets && IsSprayPatternWeapon(w))
        {
            double dPitch = bulletIdx == 1 ? 0.0 : NormalizeAngle(eyePitch - anchorPitch);
            double dYaw = bulletIdx == 1 ? 0.0 : -NormalizeAngle(eyeYaw - anchorYaw);
            if (Math.Abs(dPitch) <= 22.0 && Math.Abs(dYaw) <= 22.0)
            {
                var bucket = GetSprayBucket(ws, bulletIdx);
                bucket.Samples++;
                bucket.DPitchSum += dPitch;
                bucket.DYawSum += dYaw;
            }
        }

        // Counter-strafe velocity check (34% of standing max speed threshold); skip panic shots fired while blinded
        bool properStrafe = false;
        if (pawn != null && !isBlind && IsStrafeEligible(w))
        {
            var vel = pawn.Velocity;
            double speed = Math.Sqrt(vel.X * vel.X + vel.Y * vel.Y);
            double threshold = GetStrafeSpeedThreshold(w);
            properStrafe = speed <= threshold;

            s.StrafeEligibleShots++;
            ws.StrafeEligibleShots++;
            if (properStrafe)
            {
                s.ProperStrafeShots++;
                ws.ProperStrafeShots++;
            }

            if (IsPrimaryRifleOrSniper(w))
            {
                s.RifleStrafeShots++;
                if (properStrafe) s.RifleProperStrafeShots++;
                if (bulletIdx <= 2)
                {
                    var d = GetDisc(s);
                    d.EarlyRifleShots++;
                    bool crouched = pawn.MovementServices?.Ducked == true;
                    if (crouched) d.EarlyCrouchShots++;
                }
            }

            // Record nearest enemy pre-aim angle error & TTD window in one single pass over players
            if (bulletIdx == 1)
                SampleOpeningShotTelemetry(shooter, pawn, players, tick, tickRate);
        }

        _burst[sid] = (tick, bulletIdx, w, properStrafe, anchorPitch, anchorYaw);
    }

    public void OnPlayerHurt(CCSPlayerController? attacker, CCSPlayerController? victim, string? rawWeapon, int dmgHealth, int hitgroup, int tick, double tickRate)
    {
        if (attacker == null || victim == null || attacker.SteamID == 0 || victim.SteamID == 0) return;
        if (attacker.SteamID == victim.SteamID) return;
        if (attacker.TeamNum == victim.TeamNum) return; // ignore friendly fire for damage/accuracy

        var sid = attacker.SteamID;
        var s = GetOrCreate(sid, attacker.PlayerName);
        var clampedDmg = Math.Clamp(dmgHealth, 0, 100);
        s.TotalDamage += clampedDmg;
        var hDisc = GetDisc(s);
        if (_roundNum is >= 1 and <= 12) hDisc.H1Damage += clampedDmg;
        else if (_roundNum is >= 13 and <= 24) hDisc.H2Damage += clampedDmg;
        if ((int)attacker.TeamNum is 2 or 3)
            GetSide(s, (int)attacker.TeamNum).Damage += clampedDmg;
        var vicEquip = GetEquipValue(victim);
        if (vicEquip > 0) GetEcon(s, vicEquip).Damage += clampedDmg;

        // Track recent distinct attackers for crossfire detection (2.5s window)
        if (!_recentDamagers.TryGetValue(victim.SteamID, out var dmgrs))
        {
            dmgrs = new List<(ulong, int)>(4);
            _recentDamagers[victim.SteamID] = dmgrs;
        }
        dmgrs.Add((sid, tick));

        var w = NormalizeWeapon(rawWeapon);
        if (w == "hegrenade") { s.HeDamage += clampedDmg; return; }
        if (w is "inferno" or "molotov" or "incgrenade") { s.FireDamage += clampedDmg; return; }
        if (!IsTrackedFirearm(w)) return;

        // CS2 player_hurt reports base item names for shared-slot alt weapons (m4a1 for m4a1_silencer,
        // hkp2000 for usp_silencer, mp7 for mp5sd, deagle for revolver). Re-attribute when the
        // attacker's most recent weapon_fire burst matches that alt weapon.
        int hurtBurstWindow = Math.Max(1, (int)(tickRate * 0.25));
        bool hasRecentBurst = _burst.TryGetValue(sid, out var b) && tick - b.LastTick <= hurtBurstWindow;
        if (hasRecentBurst && IsAltWeaponAlias(w, b.Weapon))
            w = b.Weapon;

        var ws = GetWeapon(sid, w);
        s.ShotsHit++;
        ws.Hits++;
        ws.Damage += clampedDmg;

        // Hitgroup mapping: 1=head, 2=chest, 3=stomach, 4-7=arms/legs
        if (hitgroup == 1) s.HeadHits++;
        else if (hitgroup == 2) s.ChestHits++;
        else if (hitgroup == 3) s.StomachHits++;
        else if (hitgroup is >= 4 and <= 7) s.LimbHits++;

        if (hasRecentBurst && b.Weapon == w)
        {
            if (b.BulletIndex >= 4) { s.SprayHits++; ws.SprayHits++; }
            else s.BurstHits++;
            if (b.BulletIndex is >= 1 and <= MaxSprayBullets && IsSprayPatternWeapon(w))
                GetSprayBucket(ws, b.BulletIndex).Hits++;
        }

        // Engagement TTD & pre-aim sample (once per engagement pair)
        var pair = (sid, victim.SteamID);
        int ttdMaxTicks = (int)Math.Ceiling(TtdWindowS * Math.Max(1, tickRate));
        bool freshEngagement = !_lastHitTick.TryGetValue(pair, out var lastHit) || (tick - lastHit) > ttdMaxTicks;
        _lastHitTick[pair] = tick;

        bool attBlind = _anyBlindUntilTick.TryGetValue(sid, out var attBlindUntil) && tick <= attBlindUntil;
        if (freshEngagement && !attBlind)
        {
            // True Leetify-style TTD: server-reported visibility (SpottedByMask within FOV/range) -> first damage
            if (_spottedStartTick.TryGetValue(pair, out var visTick) && tick >= visTick)
            {
                double ttdMs = (tick - visTick) * 1000.0 / Math.Max(1, tickRate);
                if (ttdMs >= TtdMinMs && ttdMs <= TtdMaxMs)
                {
                    s.TtdMsSum += ttdMs;
                    s.TtdCount++;
                }
                _spottedStartTick.Remove(pair);
            }
            if (_lastShotAim.TryGetValue(sid, out var aim) && tick >= aim.Tick && (tick - aim.Tick) <= ttdMaxTicks)
            {
                s.CrosshairErrDegSum += aim.ErrDeg;
                s.CrosshairPitchErrDegSum += aim.PitchDeg;
                s.CrosshairErrCount++;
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
        if (attacker == null || victim == null || attacker.SteamID == 0 || victim.SteamID == 0) return;
        if (blindDuration <= 0.1f) return;

        if (attacker.SteamID == victim.SteamID)
        {
            if (blindDuration >= 0.5f)
            {
                var sd = GetDisc(GetOrCreate(attacker.SteamID, attacker.PlayerName));
                sd.SelfFlashes++;
                if (tick > 0)
                {
                    int until = tick + (int)Math.Ceiling(Math.Clamp(blindDuration, 0f, 6f) * Math.Max(1, tickRate));
                    _selfBlindUntilTick[attacker.SteamID] = until;
                    _anyBlindUntilTick[attacker.SteamID] = Math.Max(_anyBlindUntilTick.GetValueOrDefault(attacker.SteamID), until);
                }
            }
            return;
        }

        if (tick > 0 && blindDuration >= 0.8f)
        {
            int until = tick + (int)Math.Ceiling(Math.Clamp(blindDuration, 0f, 6f) * Math.Max(1, tickRate));
            _anyBlindUntilTick[victim.SteamID] = Math.Max(_anyBlindUntilTick.GetValueOrDefault(victim.SteamID), until);
        }

        var s = GetOrCreate(attacker.SteamID, attacker.PlayerName);
        double dur = Math.Clamp(blindDuration, 0f, 8f);
        if (attacker.TeamNum == victim.TeamNum)
        {
            s.TeamFlashes++;
            s.TeamFlashS += dur;
        }
        else
        {
            s.EnemiesFlashed++;
            s.EnemyFlashS += dur;
        }
    }

    public void OnBombPlanted() => _roundBombPlanted = true;

    public void OnWeaponReload(CCSPlayerController? player, int tick)
    {
        if (player == null || player.SteamID == 0) return;
        int clip = 0;
        try { clip = player.PlayerPawn?.ActiveWeapon?.Clip1 ?? 0; }
        catch { clip = 0; }
        _lastReload[player.SteamID] = (tick, clip);
    }

    public void OnGrenadeDetonate(CCSPlayerController? player, float x, float y, string kind)
    {
        if (player == null || player.SteamID == 0) return;
        var s = GetOrCreate(player.SteamID, player.PlayerName);
        AddHeatPoint(s, x, y, kind, (int)player.TeamNum);
    }

    public void OnPlayerDeath(CsDemoParser parser, CCSPlayerController? attacker, CCSPlayerController? victim, CCSPlayerController? assister, string? rawWeapon, bool headshot, int tick, double tickRate, bool assistedFlash = false)
    {
        if (victim != null && victim.SteamID != 0)
        {
            var vs = GetOrCreate(victim.SteamID, victim.PlayerName);
            vs.Deaths++;
            var vTeam = (int)victim.TeamNum;
            var vDisc = GetDisc(vs);
            if (_roundNum is >= 1 and <= 12) vDisc.H1Deaths++;
            else if (_roundNum is >= 13 and <= 24) vDisc.H2Deaths++;
            if (vTeam is 2 or 3) GetSide(vs, vTeam).Deaths++;

            // Player-advantage check BEFORE removing victim from _roundAlive
            int ownAliveBefore = _roundAlive.Count(id => _playerTeam.TryGetValue(id, out var tm) && tm == vTeam);
            int oppAliveBefore = _roundAlive.Count(id => _playerTeam.TryGetValue(id, out var tm) && tm != vTeam);
            if (ownAliveBefore > oppAliveBefore) vDisc.ManUpDeaths++;
            if (_roundBombPlanted && vTeam == 2 && ownAliveBefore >= 2) vDisc.PostPlantTDeaths++;

            _roundAlive.Remove(victim.SteamID);
            _deathTickByVictim[victim.SteamID] = tick;
            _roundDeaths.Add((victim.SteamID, attacker?.SteamID ?? 0, vTeam, tick));

            // Self-flash blind death
            if (_selfBlindUntilTick.TryGetValue(victim.SteamID, out var sbUntil) && tick <= sbUntil)
                vDisc.SelfBlindDeaths++;

            // Bad reload death: reloaded within 2.5s before dying with >= 10 bullets still in mag
            if (_lastReload.TryGetValue(victim.SteamID, out var rl) && tick - rl.Tick <= (int)Math.Ceiling(2.5 * Math.Max(1, tickRate)) && rl.Clip >= BadReloadMinClip)
                vDisc.BadReloadDeaths++;

            // Caught holding utility, knife, or C4
            try
            {
                var aw = NormalizeWeapon(victim.PlayerPawn?.ActiveWeapon?.ServerClass?.Name);
                if (aw is "flashbang" or "smokegrenade" or "hegrenade" or "molotov" or "incgrenade" or "decoy")
                    vDisc.CaughtUtilDeaths++;
                else if (aw.Contains("knife", StringComparison.Ordinal) || aw.Contains("bayonet", StringComparison.Ordinal))
                    vDisc.CaughtKnifeDeaths++;
                else if (aw is "c4")
                    vDisc.CaughtC4Deaths++;
            }
            catch { }

            // Bullet-1 hit-but-lost: victim had hit this killer within 1.6s before dying to them
            if (attacker != null && attacker.SteamID != 0 && _lastHitTick.TryGetValue((victim.SteamID, attacker.SteamID), out var vht) && tick - vht <= (int)Math.Ceiling(TtdWindowS * Math.Max(1, tickRate)))
                vDisc.Bullet1HitLost++;

            // Crossfire vs Greedy re-peek separation (distinct attackers within 2.5s)
            int distinctCount = 0;
            if (_recentDamagers.TryGetValue(victim.SteamID, out var dmgrs))
            {
                int cfWindow = (int)Math.Ceiling(2.5 * Math.Max(1, tickRate));
                var distinct = new HashSet<ulong>();
                for (int i = 0; i < dmgrs.Count; i++)
                    if (tick - dmgrs[i].Tick <= cfWindow) distinct.Add(dmgrs[i].Attacker);
                distinctCount = distinct.Count;
                if (distinctCount >= 2) vs.CrossfireDeaths++;
            }
            if (_lastKillTick.TryGetValue(victim.SteamID, out var vKillTick) && tick - vKillTick <= (int)Math.Ceiling(3.0 * Math.Max(1, tickRate)))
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

                // Multi-layer re-peek classifier:
                // 1) 2+ distinct attackers within 2.5s -> SwungAfterKill (unwinnable trade/push)
                // 2) Forced CT post-plant retake -> SwungAfterKill (must challenge bomb)
                // 3) Flanked / fighting a different angle (>35 deg; >25 deg for snipers) -> SwungAfterKill
                // 4) Last-alive clutch -> only punish explicit disengage + re-peek of exact same angle
                // 5) Otherwise 1 attacker + same angle + (re-peeked OR peek->kill->fired OR man-up) -> GreedyRepeek
                if (distinctCount >= 2 || forcedCtRetake || !sameAngle)
                    vDisc.SwungAfterKill++;
                else if (forcedClutch)
                {
                    if (repeekedBack && sameAngle) vDisc.GreedyRepeeks++;
                    else vDisc.SwungAfterKill++;
                }
                else if (isSniper)
                {
                    if (repeekedBack || firedBack) vDisc.GreedyRepeeks++;
                    else vDisc.SwungAfterKill++;
                }
                else if (repeekedBack || (wasPeeking && firedBack) || (ownAliveBefore > oppAliveBefore && firedBack))
                    vDisc.GreedyRepeeks++;
                else
                    vDisc.SwungAfterKill++;
            }

            if (attacker != null && attacker.SteamID != 0 && attacker.TeamNum != victim.TeamNum)
            {
                var attEquip = GetEquipValue(attacker);
                if (attEquip > 0) GetEcon(vs, attEquip).Deaths++;
            }

            // Heatmap death coordinate
            var vp = victim.PlayerPawn;
            if (vp != null)
            {
                var vpos = vp.Origin;
                AddHeatPoint(vs, vpos.X, vpos.Y, "d", vTeam);

                // Positioning: distance to nearest alive teammate when dying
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
                }
            }

            // Crossfire detection already counted above

            // Count unused utility left on the player when dying
            var (utilCount, utilValue) = CountUnusedUtility(parser, vp);
            vs.UnusedUtilOnDeath += utilCount;
            vs.UnusedUtilValueOnDeath += utilValue;
        }

        if (assister != null && assister.SteamID != 0 && victim != null && assister.SteamID != victim.SteamID && assister.TeamNum != victim.TeamNum)
        {
            var ass = GetOrCreate(assister.SteamID, assister.PlayerName);
            ass.Assists++;
            if (assistedFlash) ass.FlashAssists++;
            if ((int)assister.TeamNum is 2 or 3) GetSide(ass, (int)assister.TeamNum).Assists++;
            _roundKast.Add(assister.SteamID);
        }

        if (attacker == null || victim == null || attacker.SteamID == 0 || attacker.SteamID == victim.SteamID)
            return;
        if (attacker.TeamNum == victim.TeamNum) return;

        var asid = attacker.SteamID;
        var aTeam = (int)attacker.TeamNum;
        var a = GetOrCreate(asid, attacker.PlayerName);
        a.Kills++;
        _lastKillTick[asid] = tick;
        if (attacker.PlayerPawn != null)
        {
            var kpos = attacker.PlayerPawn.Origin;
            var kvel = attacker.PlayerPawn.Velocity;
            float kYaw = attacker.PlayerPawn.EyeAngles.Yaw;
            double kSpeed = Math.Sqrt(kvel.X * kvel.X + kvel.Y * kvel.Y);
            // Was moving/peeking if speed > 65 u/s at kill OR last rifle shot was a peek/counter-strafe within 0.6s
            bool recentBurstMove = _burst.TryGetValue(asid, out var kb) && tick - kb.LastTick <= (int)Math.Ceiling(0.6 * Math.Max(1, tickRate)) && !kb.ProperStrafe;
            _lastKillCtx[asid] = (tick, kpos.X, kpos.Y, kYaw, NormalizeWeapon(rawWeapon), kSpeed > 65.0 || recentBurstMove, false, false);
        }
        var aDisc = GetDisc(a);
        if (_roundNum is >= 1 and <= 12) aDisc.H1Kills++;
        else if (_roundNum is >= 13 and <= 24) aDisc.H2Kills++;
        if (headshot) a.Headshots++;
        if (aTeam is 2 or 3)
        {
            var side = GetSide(a, aTeam);
            side.Kills++;
            if (headshot) side.Headshots++;
        }
        var vEq = GetEquipValue(victim);
        if (vEq > 0) GetEcon(a, vEq).Kills++;
        if (attacker.PlayerPawn != null)
        {
            var apos = attacker.PlayerPawn.Origin;
            AddHeatPoint(a, apos.X, apos.Y, "k", aTeam);
        }
        _roundKast.Add(asid);

        var w = NormalizeWeapon(rawWeapon);
        if (IsTrackedFirearm(w))
        {
            var ws = GetWeapon(asid, w);
            ws.Kills++;
            if (headshot) ws.Headshots++;
            if (_burst.TryGetValue(asid, out var b) && b.Weapon == w && b.BulletIndex >= 4 && tick - b.LastTick <= Math.Max(1, (int)(tickRate * 0.25)))
                a.SprayKills++;
        }

        // Opening duel (first non-teamkill of round)
        if (!_roundOpeningRecorded && victim.SteamID != 0)
        {
            _roundOpeningRecorded = true;
            a.OpeningWins++;
            if (aTeam is 2 or 3) GetSide(a, aTeam).OpeningWins++;
            var vs = GetOrCreate(victim.SteamID, victim.PlayerName);
            vs.OpeningLosses++;
            if ((int)victim.TeamNum is 2 or 3) GetSide(vs, (int)victim.TeamNum).OpeningLosses++;
        }

        // Trade kill: attacker killed someone who killed a teammate within TradeWindowS
        int tradeTicks = (int)Math.Ceiling(TradeWindowS * Math.Max(1, tickRate));
        var tradedDeath = _roundDeaths.LastOrDefault(d => d.Killer == victim.SteamID && d.Team == aTeam && tick - d.Tick <= tradeTicks);
        if (tradedDeath.Victim != 0)
        {
            a.TradeKills++;
            a.TradeTimeMsSum += Math.Max(0, tick - tradedDeath.Tick) * 1000.0 / Math.Max(1, tickRate);
            a.TradeTimeCount++;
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
        // Merge clutch counts + per-tier breakdown (1v1 / 1v2 / 1v3 / 1v4+)
        foreach (var r in parsedRounds)
        {
            foreach (var (sid, opp) in r.Clutch1vXBySteamId)
            {
                if (opp < 1 || sid == 0) continue;
                var s = GetOrCreate(sid);
                s.ClutchesAttempted++;
                bool won = r.ClutchWonBySteamId.TryGetValue(sid, out var w) && w;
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
                s.Weapons = wd.Values.OrderByDescending(w => w.Kills).ThenByDescending(w => w.Shots).ToList();
            s.Rating = CoachingEngine.ComputeLocalRating(s);
            result.Add(s);
        }
        return result;
    }

    private void SampleOpeningShotTelemetry(CCSPlayerController shooter, CCSPlayerPawn pawn, IEnumerable<CCSPlayerController> players, int tick, double tickRate)
    {
        var shooterSid = shooter.SteamID;
        int ttl = (int)Math.Ceiling(TtdWindowS * Math.Max(1, tickRate));
        var eye = pawn.EyeAngles;
        var orig = pawn.Origin;
        double eyeZ = orig.Z + 64.0;
        float bestTotal = 180f;
        float bestPitch = 0f;
        bool found = false;

        foreach (var p in players)
        {
            if (p.SteamID == 0 || p.SteamID == shooterSid || !p.PawnIsAlive || p.TeamNum == shooter.TeamNum) continue;

            // Prefer enemies that are actually spotted (prevents pre-aiming someone hidden behind cover)
            bool hasAnySpot = _spottedStartTick.Keys.Any(k => k.Viewer == shooterSid);
            if (hasAnySpot && !_spottedStartTick.ContainsKey((shooterSid, p.SteamID)))
                continue;

            var vp = p.PlayerPawn;
            if (vp == null) continue;
            var vo = vp.Origin;
            double dx = vo.X - orig.X;
            double dy = vo.Y - orig.Y;
            double dz = (vo.Z + 58.0) - eyeZ;
            double horiz = Math.Sqrt(dx * dx + dy * dy);
            if (horiz < 10.0) continue;

            double targetYaw = Math.Atan2(dy, dx) * (180.0 / Math.PI);
            double targetPitch = -Math.Atan2(dz, horiz) * (180.0 / Math.PI);
            float dYaw = (float)Math.Abs(NormalizeAngle(eye.Yaw - targetYaw));
            float dPitch = (float)NormalizeAngle(targetPitch - eye.Pitch); // negative = aiming low
            float total = (float)Math.Sqrt(dYaw * dYaw + dPitch * dPitch);

            if (total <= 22f)
            {
                var pair = (shooterSid, p.SteamID);
                if (!_firstFireTick.TryGetValue(pair, out var existing) || tick - existing > ttl)
                    _firstFireTick[pair] = tick;
            }

            if (total < bestTotal)
            {
                bestTotal = total;
                bestPitch = dPitch;
                found = true;
            }
        }

        if (found && bestTotal <= 45f)
            _lastShotAim[shooterSid] = (tick, bestTotal, bestPitch);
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

    private static double NormalizeAngle(double deg)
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

    private static bool IsTrackedFirearm(string w) => w is
        "ak47" or "m4a1" or "m4a1_silencer" or "aug" or "sg556" or "famas" or "galilar" or
        "awp" or "ssg08" or "scar20" or "g3sg1" or
        "deagle" or "usp_silencer" or "hkp2000" or "glock" or "p250" or "fiveseven" or "tec9" or "cz75a" or "elite" or "revolver" or
        "mp9" or "mac10" or "mp7" or "mp5sd" or "ump45" or "p90" or "bizon";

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
        "mp9" or "mac10" or "mp7" or "mp5sd" or "ump45" or "p90" or "bizon";

    private static bool IsStrafeEligible(string w) => IsTrackedFirearm(w);

    private static bool IsPrimaryRifleOrSniper(string w) => w is
        "ak47" or "m4a1" or "m4a1_silencer" or "aug" or "sg556" or "famas" or "galilar" or
        "awp" or "ssg08" or "scar20" or "g3sg1";

    private static double GetStrafeSpeedThreshold(string w) => w switch
    {
        "awp" or "scar20" or "g3sg1" => 68.0,
        "ak47" or "aug" or "galilar" => 73.0,
        "m4a1" or "m4a1_silencer" or "famas" => 77.0,
        "sg556" => 71.0,
        "ssg08" or "deagle" or "revolver" => 78.0,
        _ => 82.0,
    };
}
