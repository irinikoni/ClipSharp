using System.Globalization;
using System.Text.RegularExpressions;
using DemoFile;
using DemoFile.Game.Cs;

namespace ClipSharp.Core.Demos;

public sealed class DemoAnalyzer
{
    public async Task<ParsedMatch> ParseAsync(string demoPath, bool includeWarmup = false, CancellationToken ct = default)
    {
        var fi = new FileInfo(demoPath);
        if (!fi.Exists)
            throw new FileNotFoundException($"Demo file not found: {demoPath}");

        int? networkProtocol = ReadNetworkProtocolFast(demoPath);
        var matchId = ExtractMatchId(demoPath);

        var parser = new CsDemoParser();
        var playersBySteamId = new Dictionary<ulong, PlayerInfo>();
        var aliasesBySteamId = new Dictionary<ulong, HashSet<string>>();
        var rounds = new List<ParsedRound>();

        // Per-round mutable tracking
        int roundNum = 0;
        int prestartTick = 0;
        int? freezeEndTick = null;
        int? endTick = null;
        int? winnerTeam = null;
        var kills = new List<KillInfo>();
        var actions = new List<ActionTick>();
        var aliveTeamBySteam = new Dictionary<ulong, int>();
        var clutchMaxBySteam = new Dictionary<ulong, int>();
        var clutchWonBySteam = new Dictionary<ulong, bool>();
        int? lastKillTick = null;
        double tickRate = CsDemoParser.TickRate > 0 ? CsDemoParser.TickRate : 64.0;
        var coach = new CoachingTelemetryAccumulator();

        var hasVoice = false;
        parser.PacketEvents.SvcVoiceData += _ => hasVoice = true;

        parser.PacketEvents.SvcServerInfo += e =>
        {
            if (e.HasTickInterval && e.TickInterval > 0.001f && e.TickInterval < 0.1f)
                tickRate = 1.0 / e.TickInterval;
        };

        void RecordAction(int weight, ulong actorSid = 0)
        {
            actions.Add(new ActionTick(parser.CurrentDemoTick.Value, weight, actorSid));
        }

        void SnapshotClutches()
        {
            var tAlive = aliveTeamBySteam.Where(kv => kv.Value == 2).Select(kv => kv.Key).ToList();
            var ctAlive = aliveTeamBySteam.Where(kv => kv.Value == 3).Select(kv => kv.Key).ToList();

            if (tAlive.Count == 1 && ctAlive.Count >= 1)
            {
                var sid = tAlive[0];
                if (!clutchMaxBySteam.TryGetValue(sid, out var prev) || ctAlive.Count > prev)
                    clutchMaxBySteam[sid] = ctAlive.Count;
            }
            if (ctAlive.Count == 1 && tAlive.Count >= 1)
            {
                var sid = ctAlive[0];
                if (!clutchMaxBySteam.TryGetValue(sid, out var prev) || tAlive.Count > prev)
                    clutchMaxBySteam[sid] = tAlive.Count;
            }
        }

        void FlushRound()
        {
            if (roundNum <= 0 && kills.Count == 0)
                return;

            foreach (var (sid, oppCount) in clutchMaxBySteam)
            {
                if (oppCount < 1) continue;
                bool won = winnerTeam.HasValue &&
                           aliveTeamBySteam.TryGetValue(sid, out var team) &&
                           team == winnerTeam.Value;
                clutchWonBySteam[sid] = won;
            }

            rounds.Add(new ParsedRound(
                roundNum,
                prestartTick,
                freezeEndTick,
                endTick,
                winnerTeam,
                kills.ToList(),
                new Dictionary<ulong, int>(clutchMaxBySteam),
                new Dictionary<ulong, bool>(clutchWonBySteam),
                actions.ToList(),
                new HashSet<ulong>(aliveTeamBySteam.Keys)));
        }

        void CapturePlayer(CCSPlayerController? ctrl)
        {
            if (ctrl == null) return;
            var sid = ctrl.SteamID;
            bool isBot = sid == 0;
            var slot = Math.Max(0, ctrl.EntityIndex.Value > 0 ? (int)ctrl.EntityIndex.Value - 1 : 0);
            var key = sid != 0 ? sid : (ulong)(1_000_000 + slot);
            var name = string.IsNullOrWhiteSpace(ctrl.PlayerName) ? $"slot_{slot}" : ctrl.PlayerName;
            if (!aliasesBySteamId.TryGetValue(key, out var aliasSet))
            {
                aliasSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                aliasesBySteamId[key] = aliasSet;
            }
            if (!string.IsNullOrWhiteSpace(ctrl.PlayerName))
                aliasSet.Add(ctrl.PlayerName.Trim());

            playersBySteamId[key] = new PlayerInfo(
                Slot: slot,
                SpecSlot: slot + 1,
                Name: name,
                SteamId64: sid,
                AccountId: sid > 76561197960265728UL ? (uint)(sid - 76561197960265728UL) : 0,
                IsBot: isBot,
                Aliases: aliasSet.OrderBy(a => a, StringComparer.OrdinalIgnoreCase).ToList());
        }

        parser.Source1GameEvents.RoundPrestart += e =>
        {
            FlushRound();
            roundNum = rounds.Count + 1;
            prestartTick = parser.CurrentDemoTick.Value;
            freezeEndTick = null;
            endTick = null;
            winnerTeam = null;
            kills.Clear();
            actions.Clear();
            aliveTeamBySteam.Clear();
            clutchMaxBySteam.Clear();
            clutchWonBySteam.Clear();
            lastKillTick = null;
            coach.OnRoundStart();
        };

        parser.Source1GameEvents.RoundAnnounceMatchStart += e =>
        {
            if (includeWarmup) return;
            rounds.Clear();
            roundNum = 1;
            kills.Clear();
            actions.Clear();
            clutchMaxBySteam.Clear();
            clutchWonBySteam.Clear();
            lastKillTick = null;
            coach.ResetMatch();
            // CS2 sends this right after round 1's freeze time ended, so put the players back in the round.
            // Without it the first pistol round was missing from every match.
            if (freezeEndTick != null) coach.OnRoundFreezeEnd(parser.Players);
        };

        parser.Source1GameEvents.RoundFreezeEnd += e =>
        {
            freezeEndTick = parser.CurrentDemoTick.Value;
            aliveTeamBySteam.Clear();
            foreach (var p in parser.Players)
            {
                CapturePlayer(p);
                var team = (int)p.TeamNum;
                if (p.SteamID != 0 && team is 2 or 3 && p.PawnIsAlive)
                    aliveTeamBySteam[p.SteamID] = team;
            }
            coach.OnRoundFreezeEnd(parser.Players);
        };

        parser.Source1GameEvents.PlayerSpawn += e =>
        {
            var p = e.Player;
            if (p == null) return;
            CapturePlayer(p);
            var team = (int)p.TeamNum;
            if (p.SteamID != 0 && team is 2 or 3)
                aliveTeamBySteam[p.SteamID] = team;
            coach.OnPlayerSpawn(p);
        };

        parser.Source1GameEvents.PlayerDisconnect += e =>
        {
            var p = e.Player;
            if (p != null && p.SteamID != 0 && aliveTeamBySteam.Remove(p.SteamID))
                SnapshotClutches();
        };

        // Arrives before weapon_fire in the same tick, so OnWeaponFire can use it.
        parser.GameEvents.FireBullets += e =>
        {
            if (e.Extra is { HasInaccuracyMove: true, HasInaccuracyAir: true } x)
            {
                coach.OnFireBullets(e.Player & 0x3FFF, parser.CurrentDemoTick.Value, x.InaccuracyMove, x.InaccuracyAir);
                if (e.Origin is { } from && e.Angles is { } look)
                    coach.OnBulletAim(e.Player & 0x3FFF, (int)parser.CurrentGameTick.Value, new AimPoint(from.X, from.Y, from.Z), look.X, look.Y,
                        x.RenderTickCount + (double)x.RenderTickFrac);
            }
        };
        parser.Source1GameEvents.WeaponFire += e =>
        {
            var sid = e.Player?.SteamID ?? 0;
            var w = e.Weapon ?? "";
            coach.OnWeaponFire(e.Player, w, parser.CurrentDemoTick.Value, tickRate, parser.Players);
            if (w.Contains("knife", StringComparison.OrdinalIgnoreCase)) return;
            RecordAction(1, sid);
        };
        parser.Source1GameEvents.PlayerHurt += e =>
        {
            RecordAction(3, e.Attacker?.SteamID ?? e.Player?.SteamID ?? 0);
            coach.OnPlayerHurt(e.Attacker, e.Player, e.Weapon, e.DmgHealth, e.Hitgroup, parser.CurrentDemoTick.Value, tickRate);
        };
        parser.Source1GameEvents.PlayerBlind += e =>
        {
            RecordAction(2, e.Player?.SteamID ?? 0);
            coach.OnPlayerBlind(e.Attacker, e.Player, e.BlindDuration, parser.CurrentDemoTick.Value, tickRate);
        };
        parser.Source1GameEvents.SmokegrenadeDetonate += e => { RecordAction(2, e.Player?.SteamID ?? 0); coach.OnGrenadeDetonate(e.Player, e.X, e.Y, "s", e.Z, parser.CurrentDemoTick.Value); };
        parser.Source1GameEvents.FlashbangDetonate += e => { RecordAction(2, e.Player?.SteamID ?? 0); coach.OnGrenadeDetonate(e.Player, e.X, e.Y, "f", e.Z, parser.CurrentDemoTick.Value); };
        parser.Source1GameEvents.HegrenadeDetonate += e => RecordAction(2, e.Player?.SteamID ?? 0);
        parser.Source1GameEvents.BombBeginplant += e => RecordAction(4, e.Player?.SteamID ?? 0);
        parser.Source1GameEvents.BombPlanted += e => { RecordAction(4, e.Player?.SteamID ?? 0); coach.OnBombPlanted(); };
        parser.Source1GameEvents.WeaponReload += e => coach.OnWeaponReload(e.Player, parser.CurrentDemoTick.Value);
        parser.Source1GameEvents.BombBegindefuse += e => RecordAction(4, e.Player?.SteamID ?? 0);
        parser.Source1GameEvents.BombDefused += e => RecordAction(4, e.Player?.SteamID ?? 0);

        parser.Source1GameEvents.RoundEnd += e =>
        {
            endTick = parser.CurrentDemoTick.Value;
            winnerTeam = e.Winner;
            coach.OnRoundEnd(e.Winner, tickRate);
        };

        parser.Source1GameEvents.RoundOfficiallyEnded += e =>
        {
            endTick ??= parser.CurrentDemoTick.Value;
        };

        parser.Source1GameEvents.PlayerDeath += e =>
        {
            var att = e.Attacker;
            var vic = e.Player;
            CapturePlayer(att);
            CapturePlayer(vic);

            var tick = parser.CurrentDemoTick.Value;
            double gap = lastKillTick.HasValue ? Math.Round((tick - lastKillTick.Value) / tickRate, 2) : 0.0;
            lastKillTick = tick;
            RecordAction(4, att?.SteamID ?? 0);

            var ktags = new List<string>();
            if (e.Headshot) ktags.Add("HS");
            if (e.Thrusmoke) ktags.Add("SMOKE");
            if (e.Noscope) ktags.Add("NOSCOPE");
            if (e.Attackerblind) ktags.Add("BLIND");
            if (e.Penetrated > 0) ktags.Add("WALL");
            if (e.Attackerinair) ktags.Add("AIR");

            kills.Add(new KillInfo(
                Tick: tick,
                TimeS: Math.Round(tick / tickRate, 2),
                GapS: gap,
                AttackerSlot: att != null ? Math.Max(0, (int)att.EntityIndex.Value - 1) : null,
                AttackerSteamId64: att?.SteamID ?? 0,
                Attacker: att?.PlayerName ?? "world",
                VictimSlot: vic != null ? Math.Max(0, (int)vic.EntityIndex.Value - 1) : null,
                Victim: vic?.PlayerName ?? "unknown",
                Weapon: e.Weapon ?? "",
                Headshot: e.Headshot,
                ThruSmoke: e.Thrusmoke,
                NoScope: e.Noscope,
                AttackerBlind: e.Attackerblind,
                Penetrated: e.Penetrated,
                AttackerInAir: e.Attackerinair,
                Tags: ktags));

            if (vic != null && vic.SteamID != 0)
            {
                aliveTeamBySteam.Remove(vic.SteamID);
                SnapshotClutches();
            }
            coach.OnPlayerDeath(parser, att, vic, e.Assister, e.Weapon, e.Headshot, tick, tickRate, e.Assistedflash);
        };

        await using var fs = new FileStream(demoPath, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 128 * 1024, FileOptions.SequentialScan);
        var reader = DemoFileReader.Create(parser, fs);
        await reader.StartReadingAsync(ct);
        while (await reader.MoveNextAsync(ct))
        {
            var curTick = parser.CurrentDemoTick.Value;
            coach.OnPoseTick(parser.Players, (int)parser.CurrentGameTick.Value);
            if (curTick % 2 == 0)
                coach.OnVisibilityTick(parser.Players, curTick, tickRate);
        }

        FlushRound();

        var mapName = parser.FileHeader?.MapName ?? "unknown";
        var playbackTicks = parser.CurrentDemoTick.Value;
        double playbackTimeS = playbackTicks / tickRate;
        var mtime = fi.LastWriteTime;

        var mtimeUnix = fi.LastWriteTimeUtc is var dt ? new DateTimeOffset(dt).ToUnixTimeSeconds() : 0;
        var mapDisplay = PrettyMapName(mapName);
        // The demo file can be copied/archived long after the match; prefer the time embedded in its ID.
        var playedAtUnix = TryGetMatchUnixTime(matchId) ?? mtimeUnix;
        var playerStats = coach.Finalize(matchId, mapName, mapDisplay, playedAtUnix, rounds);

        return new ParsedMatch(
            DemoPath: fi.FullName,
            MatchId: matchId,
            MapName: mapName,
            MapDisplay: mapDisplay,
            TickRate: Math.Round(tickRate, 2),
            PlaybackTicks: playbackTicks,
            PlaybackTimeS: Math.Round(playbackTimeS, 2),
            NetworkProtocol: networkProtocol,
            MtimeUnix: mtimeUnix,
            MtimeStr: mtime.ToString("yyyy-MM-dd HH:mm"),
            Players: playersBySteamId.Values.OrderBy(p => p.SpecSlot).ToList(),
            Rounds: rounds,
            PlayerStats: playerStats,
            HasVoice: hasVoice);
    }

    /// <summary>The last of the five player cards is up 3.8 s after the match ends; the rest is time to read them.</summary>
    private const double EndOfMatchSec = 7.0;

    public static List<HighlightItem> ExtractHighlights(
        ParsedMatch match,
        IReadOnlyCollection<ulong>? targetSteamIds,
        int minKills = 3,
        double leadSec = 6.5,
        double tailSec = 5.0,
        string protocolStatus = "unknown",
        bool smartTrim = true,
        bool autoCutDeadTime = true)
    {
        var list = new List<HighlightItem>();
        double tr = match.TickRate > 0 ? match.TickRate : 64.0;
        var playerBySid = match.Players.Where(p => p.SteamId64 != 0).ToDictionary(p => p.SteamId64);

        int? matchEndTick = match.Rounds.Count > 0 ? match.Rounds.Max(x => x.EndTick) : null;

        foreach (var r in match.Rounds)
        {
            var byAtt = r.Kills
                .Where(k => k.AttackerSteamId64 != 0 && k.AttackerSlot != k.VictimSlot)
                .GroupBy(k => k.AttackerSteamId64);

            foreach (var grp in byAtt)
            {
                var sid = grp.Key;
                if (targetSteamIds != null && targetSteamIds.Count > 0 && !targetSteamIds.Contains(sid))
                    continue;

                var klist = grp.OrderBy(k => k.Tick).ToList();
                int clutchOpp = r.Clutch1vXBySteamId.TryGetValue(sid, out var co) ? co : 0;
                bool clutchWon = r.ClutchWonBySteamId.TryGetValue(sid, out var cw) && cw;

                if (klist.Count < minKills && !(clutchWon && clutchOpp >= 2))
                    continue;

                var pInfo = playerBySid.GetValueOrDefault(sid);
                int hsCount = klist.Count(k => k.Headshot);
                int smokeCount = klist.Count(k => k.ThruSmoke);
                int wallCount = klist.Count(k => k.Penetrated > 0);
                int blindCount = klist.Count(k => k.AttackerBlind);
                int noscopeCount = klist.Count(k => k.NoScope);
                int airCount = klist.Count(k => k.AttackerInAir);

                var tags = new List<string>();
                if (clutchOpp >= 2 && clutchWon) tags.Add($"1v{clutchOpp} CLUTCH");
                if (smokeCount > 0) tags.Add(smokeCount > 1 ? $"SMOKE x{smokeCount}" : "SMOKE");
                if (wallCount > 0) tags.Add(wallCount > 1 ? $"WALL x{wallCount}" : "WALL");
                if (blindCount > 0) tags.Add("BLIND");
                if (noscopeCount > 0) tags.Add("NOSCOPE");
                if (airCount > 0) tags.Add("AIR");

                var suggested = new List<string> { "live" };
                if (smokeCount > 0 || wallCount > 0 || (clutchWon && clutchOpp >= 2)) suggested.Add("xray");
                if (blindCount > 0) suggested.Add("lowflash_xray");

                int firstTick = klist[0].Tick;
                int lastTick = klist[^1].Tick;
                double spanS = Math.Round((lastTick - firstTick) / tr, 1);
                if (klist.Count >= 4 || (klist.Count >= 3 && hsCount == klist.Count)) suggested.Add("fragmovie");
                if (klist.Count >= 5 || (clutchWon && clutchOpp >= 3)) suggested.Add("cinematic");
                if ((klist.Count >= 3 && spanS <= 8.5) || noscopeCount > 0 || airCount > 0) suggested.Add("slowmo");

                int floorTick = r.FreezeEndTick ?? r.PrestartTick;
                var roundActions = r.Actions ?? [];

                // Smart action-based dynamic lead/tail + dead-time cluster segmentation
                var (startTick, endTick, segments, hasCut) = ComputeSmartBounds(
                    klist, roundActions, sid, floorTick, r.EndTick, tr, leadSec, tailSec, smartTrim, autoCutDeadTime);
                if (matchEndTick is { } matchEnd && endTick >= matchEnd)
                {
                    // The clip already runs into the end-of-match screen, so show all of it.
                    endTick = Math.Max(endTick, Math.Min(matchEnd + (int)(EndOfMatchSec * tr), match.PlaybackTicks));
                    segments[^1] = segments[^1] with { EndTick = endTick };
                }
                double estDur = Math.Round(segments.Sum(seg => (seg.EndTick - seg.StartTick) / tr), 1);

                int specialWeapons = klist.Count(k =>
                    k.Weapon.Contains("deagle", StringComparison.OrdinalIgnoreCase) ||
                    k.Weapon.Contains("knife", StringComparison.OrdinalIgnoreCase) ||
                    k.Weapon.Contains("taser", StringComparison.OrdinalIgnoreCase));

                int score = klist.Count * 20
                            + hsCount * 5
                            + (clutchWon && clutchOpp >= 2 ? clutchOpp * 15 : 0)
                            + smokeCount * 12
                            + wallCount * 12
                            + blindCount * 12
                            + noscopeCount * 15
                            + airCount * 12
                            + specialWeapons * 6
                            + (spanS <= 10.0 && klist.Count >= 3 ? 10 : 0);

                var label = klist.Count >= 5 ? "ACE" : string.Create(CultureInfo.InvariantCulture, $"{klist.Count}K");
                var withGaps = klist.Select((k, idx) =>
                    idx == 0 ? k with { GapS = 0 } : k with { GapS = Math.Round((k.Tick - klist[idx - 1].Tick) / tr, 1) }).ToList();

                list.Add(new HighlightItem
                {
                    Id = string.Create(CultureInfo.InvariantCulture, $"{match.MatchId}_r{r.Round}_{sid}"),
                    MatchId = match.MatchId,
                    DemoPath = match.DemoPath,
                    Map = match.MapName,
                    MapDisplay = match.MapDisplay,
                    NetworkProtocol = match.NetworkProtocol,
                    HasVoice = match.HasVoice,
                    ProtocolStatus = protocolStatus,
                    Mtime = match.MtimeUnix,
                    MtimeStr = match.MtimeStr,
                    Round = r.Round,
                    Label = label,
                    PlayerName = pInfo?.Name ?? klist[0].Attacker,
                    PlayerSteamId64 = sid,
                    PlayerAccountId = pInfo?.AccountId ?? 0,
                    PlayerSpecSlot = pInfo?.SpecSlot ?? ((klist[0].AttackerSlot ?? 0) + 1),
                    KillsCount = klist.Count,
                    HsCount = hsCount,
                    Clutch1vX = clutchOpp,
                    ClutchWon = clutchWon,
                    HasSmoke = smokeCount > 0,
                    HasWall = wallCount > 0,
                    HasBlind = blindCount > 0,
                    HasNoScope = noscopeCount > 0,
                    HasAir = airCount > 0,
                    SmokeCount = smokeCount,
                    WallCount = wallCount,
                    BlindCount = blindCount,
                    NoScopeCount = noscopeCount,
                    AirCount = airCount,
                    Weapons = klist.Select(k => PrettyWeapon(k.Weapon)).Distinct().ToList(),
                    Tags = tags,
                    SuggestedVariants = suggested.Distinct().ToList(),
                    FirstKillTick = firstTick,
                    LastKillTick = lastTick,
                    StartTick = startTick,
                    EndTick = endTick,
                    SpanS = spanS,
                    EstDurationS = estDur,
                    TickRate = tr,
                    Score = score,
                    Kills = withGaps,
                    Segments = segments,
                    HasDeadTimeCut = hasCut,
                });
            }
        }

        return list.OrderByDescending(h => h.Score).ThenByDescending(h => h.KillsCount).ToList();
    }

    /// <summary>
    /// Computes action-aware lead/tail padding around kills (tight when quiet, wider during fights/utility)
    /// and optionally splits long dead gaps (>18s) into tight kill-cluster segments.
    /// </summary>
    public static (int StartTick, int EndTick, List<ClipSegment> Segments, bool HasDeadTimeCut) ComputeSmartBounds(
        IReadOnlyList<KillInfo> kills,
        IReadOnlyList<ActionTick> actions,
        ulong targetSteamId,
        int floorTick,
        int? roundEndTick,
        double tickRate,
        double maxLeadSec,
        double maxTailSec,
        bool smartTrim,
        bool autoCutDeadTime,
        double deadGapThresholdSec = 18.0)
    {
        double minLeadSec = smartTrim ? 2.2 : maxLeadSec;
        double minTailSec = smartTrim ? 2.0 : maxTailSec;

        int CalcLeadTick(int killTick, int lowerBound)
        {
            if (!smartTrim)
                return Math.Max(lowerBound, (int)(killTick - maxLeadSec * tickRate));

            int chosen = (int)(killTick - minLeadSec * tickRate);
            int maxStart = Math.Max(lowerBound, (int)(killTick - maxLeadSec * tickRate));
            int anchor = chosen;

            // Walk backward in 1-second buckets while there is meaningful nearby action (weight >= 2 or target firing)
            while (anchor > maxStart)
            {
                int winStart = Math.Max(maxStart, anchor - (int)(2.0 * tickRate));
                int score = 0;
                foreach (var a in actions)
                {
                    if (a.Tick >= winStart && a.Tick < anchor)
                        score += a.PlayerSteamId64 == targetSteamId ? a.Weight * 2 : a.Weight;
                }
                if (score >= 3)
                {
                    chosen = winStart;
                    anchor = winStart;
                }
                else break;
            }
            return Math.Max(lowerBound, chosen);
        }

        int CalcTailTick(int killTick, int? upperBound)
        {
            int cap = (int)(killTick + maxTailSec * tickRate);
            if (!smartTrim)
            {
                if (upperBound.HasValue && cap > upperBound.Value - 40)
                    cap = Math.Max(killTick + (int)(2.0 * tickRate), upperBound.Value - 60);
                return cap;
            }

            int chosen = (int)(killTick + minTailSec * tickRate);
            int anchor = chosen;
            while (anchor < cap)
            {
                int winEnd = Math.Min(cap, anchor + (int)(1.5 * tickRate));
                int score = 0;
                foreach (var a in actions)
                {
                    if (a.Tick > anchor && a.Tick <= winEnd)
                        score += a.PlayerSteamId64 == targetSteamId ? a.Weight * 2 : a.Weight;
                }
                if (score >= 3)
                {
                    chosen = winEnd;
                    anchor = winEnd;
                }
                else break;
            }

            if (upperBound.HasValue && chosen > upperBound.Value - 40)
                chosen = Math.Max(killTick + (int)(1.8 * tickRate), upperBound.Value - 60);
            return Math.Max(killTick + (int)(1.2 * tickRate), chosen);
        }

        // Group kills into active clusters if autoCutDeadTime is enabled
        var clusters = new List<List<KillInfo>>();
        foreach (var k in kills)
        {
            if (clusters.Count == 0 || !autoCutDeadTime)
            {
                if (clusters.Count == 0) clusters.Add([k]);
                else clusters[^1].Add(k);
                continue;
            }

            double gapS = (k.Tick - clusters[^1][^1].Tick) / tickRate;
            if (gapS > deadGapThresholdSec)
                clusters.Add([k]);
            else
                clusters[^1].Add(k);
        }

        var segments = new List<ClipSegment>();
        for (int i = 0; i < clusters.Count; i++)
        {
            var cl = clusters[i];
            int segFloor = i == 0 ? floorTick : Math.Max(floorTick, segments[^1].EndTick + 1);
            int? segCeil = i == clusters.Count - 1 ? roundEndTick : null;
            int st = CalcLeadTick(cl[0].Tick, segFloor);
            int et = CalcTailTick(cl[^1].Tick, segCeil);
            if (i < clusters.Count - 1)
                et = Math.Min(et, clusters[i + 1][0].Tick - (int)(1.0 * tickRate));
            if (et > st)
                segments.Add(new ClipSegment(st, et));
        }

        bool hasCut = segments.Count > 1;
        return (segments[0].StartTick, segments[^1].EndTick, segments, hasCut);
    }

    /// <summary>
    /// Pure helper that applies per-clip lead/tail nudges (clamped to [-10.0, +15.0] s,
    /// positive extends outward, negative trims inward) without mutating <paramref name="h"/>.
    /// Multi-segment highlights adjust only the outer start/end while keeping interior cuts intact.
    /// </summary>
    public static HighlightItem ApplyHighlightNudge(HighlightItem h, double preDeltaS, double postDeltaS, int maxTick)
    {
        ArgumentNullException.ThrowIfNull(h);

        double tr = double.IsFinite(h.TickRate) && h.TickRate > 0 ? h.TickRate : 64.0;
        double clampedPre = double.IsFinite(preDeltaS) ? Math.Clamp(preDeltaS, -10.0, 15.0) : 0.0;
        double clampedPost = double.IsFinite(postDeltaS) ? Math.Clamp(postDeltaS, -10.0, 15.0) : 0.0;
        int preTickDelta = (int)Math.Round(clampedPre * tr);
        int postTickDelta = (int)Math.Round(clampedPost * tr);
        int safeMax = Math.Max(1, maxTick);

        List<ClipSegment> segs;
        if (h.Segments is { Count: > 1 })
        {
            segs = new List<ClipSegment>(h.Segments.Count);
            for (int i = 0; i < h.Segments.Count; i++)
            {
                var cur = h.Segments[i];
                if (i == 0)
                {
                    int segEnd = Math.Clamp(cur.EndTick, 1, safeMax);
                    int segStart = Math.Clamp(cur.StartTick - preTickDelta, 0, segEnd - 1);
                    segs.Add(new ClipSegment(segStart, segEnd));
                }
                else if (i == h.Segments.Count - 1)
                {
                    int segStart = Math.Clamp(cur.StartTick, 0, safeMax - 1);
                    int segEnd = Math.Clamp(cur.EndTick + postTickDelta, segStart + 1, safeMax);
                    segs.Add(new ClipSegment(segStart, segEnd));
                }
                else
                {
                    int midStart = Math.Clamp(cur.StartTick, 0, safeMax - 1);
                    int midEnd = Math.Clamp(cur.EndTick, midStart + 1, safeMax);
                    segs.Add(midStart == cur.StartTick && midEnd == cur.EndTick ? cur : new ClipSegment(midStart, midEnd));
                }
            }
        }
        else
        {
            int origStart = h.Segments is { Count: 1 } ? h.Segments[0].StartTick : h.StartTick;
            int origEnd = h.Segments is { Count: 1 } ? h.Segments[0].EndTick : h.EndTick;
            int baseStart = Math.Clamp(origStart, 0, safeMax - 1);
            int baseEnd = Math.Clamp(origEnd, baseStart + 1, safeMax);
            long rawStart = Math.Clamp((long)baseStart - preTickDelta, 0, safeMax);
            long rawEnd = Math.Clamp((long)baseEnd + postTickDelta, 0, safeMax);

            int newStart, newEnd;
            if (rawStart < rawEnd)
            {
                newStart = (int)rawStart;
                newEnd = (int)rawEnd;
            }
            else if (rawStart > baseEnd && rawEnd < baseStart)
            {
                int mid = Math.Clamp((int)(((long)baseStart + baseEnd) / 2), 0, safeMax - 1);
                newStart = mid;
                newEnd = mid + 1;
            }
            else if (rawStart >= baseEnd)
            {
                newEnd = (int)Math.Clamp(rawEnd, 1, safeMax);
                newStart = Math.Max(0, newEnd - 1);
            }
            else
            {
                newStart = (int)Math.Clamp(rawStart, 0, safeMax - 1);
                newEnd = Math.Min(safeMax, newStart + 1);
            }
            segs = [new ClipSegment(newStart, newEnd)];
        }

        double estDur = Math.Round(segs.Sum(seg => (seg.EndTick - seg.StartTick) / tr), 1);
        return new HighlightItem
        {
            Id = h.Id,
            MatchId = h.MatchId,
            DemoPath = h.DemoPath,
            Map = h.Map,
            MapDisplay = h.MapDisplay,
            NetworkProtocol = h.NetworkProtocol,
            HasVoice = h.HasVoice,
            ProtocolStatus = h.ProtocolStatus,
            Mtime = h.Mtime,
            MtimeStr = h.MtimeStr,
            Round = h.Round,
            Label = h.Label,
            PlayerName = h.PlayerName,
            PlayerSteamId64 = h.PlayerSteamId64,
            PlayerAccountId = h.PlayerAccountId,
            PlayerSpecSlot = h.PlayerSpecSlot,
            KillsCount = h.KillsCount,
            HsCount = h.HsCount,
            Clutch1vX = h.Clutch1vX,
            ClutchWon = h.ClutchWon,
            HasSmoke = h.HasSmoke,
            HasWall = h.HasWall,
            HasBlind = h.HasBlind,
            HasNoScope = h.HasNoScope,
            HasAir = h.HasAir,
            SmokeCount = h.SmokeCount,
            WallCount = h.WallCount,
            BlindCount = h.BlindCount,
            NoScopeCount = h.NoScopeCount,
            AirCount = h.AirCount,
            Weapons = h.Weapons.ToList(),
            Tags = h.Tags.ToList(),
            SuggestedVariants = h.SuggestedVariants.ToList(),
            FirstKillTick = h.FirstKillTick,
            LastKillTick = h.LastKillTick,
            StartTick = segs[0].StartTick,
            EndTick = segs[^1].EndTick,
            SpanS = h.SpanS,
            EstDurationS = estDur,
            TickRate = tr,
            Score = h.Score,
            Kills = h.Kills.ToList(),
            Segments = segs,
            HasDeadTimeCut = segs.Count > 1,
            IsRendered = h.IsRendered,
            ExportedVariants = h.ExportedVariants.ToList(),
        };
    }

    public static int? ReadNetworkProtocolFast(string demoPath)
    {
        try
        {
            using var fs = File.OpenRead(demoPath);
            var buf = new byte[Math.Min(4096, (int)Math.Min(fs.Length, 4096))];
            var read = fs.Read(buf, 0, buf.Length);
            if (read < 20) return null;
            if (System.Text.Encoding.ASCII.GetString(buf, 0, 7) != "PBDEMS2") return null;

            int pos = 16;
            ReadVarint(buf, ref pos, read); // cmd
            ReadVarint(buf, ref pos, read); // tick
            var size = (int)ReadVarint(buf, ref pos, read);
            int end = Math.Min(read, pos + size);

            while (pos < end)
            {
                var tag = ReadVarint(buf, ref pos, end);
                var fn = (int)(tag >> 3);
                var wt = (int)(tag & 7);
                if (wt == 0)
                {
                    var val = ReadVarint(buf, ref pos, end);
                    if (fn == 2) return (int)val;
                }
                else if (wt == 2)
                {
                    var len = (int)ReadVarint(buf, ref pos, end);
                    pos += len;
                }
                else if (wt == 5) pos += 4;
                else if (wt == 1) pos += 8;
                else break;
            }
        }
        catch { }
        return null;
    }

    private static ulong ReadVarint(byte[] buf, ref int pos, int limit)
    {
        ulong result = 0;
        int shift = 0;
        while (pos < limit && shift < 64)
        {
            byte b = buf[pos++];
            result |= (ulong)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) break;
            shift += 7;
        }
        return result;
    }

    /// <summary>
    /// Builds the same match identity used by CSDM/Valve local demo names. The filename stores
    /// only the low 32 bits of the share-code outcome/reservation id, padded to ten digits.
    /// </summary>
    public static string CreateMatchId(ulong matchId, ulong outcomeId, uint token) =>
        string.Create(CultureInfo.InvariantCulture, $"{matchId:D21}_{outcomeId & 0xFFFFFFFF:D10}_{token}");

    public static string CreateDemoFileName(ulong matchId, ulong outcomeId, uint token) =>
        $"match730_{CreateMatchId(matchId, outcomeId, token)}.dem";

    /// <summary>
    /// CS2 match and outcome IDs are (unix seconds &lt;&lt; 31) | small counter. Returns the unix time
    /// carried by the leading numeric segment of a match ID or replay name, or null when it is not
    /// such an ID (custom demo names, POV recordings).
    /// </summary>
    public static long? TryGetMatchUnixTime(string? matchId)
    {
        if (string.IsNullOrEmpty(matchId)) return null;
        var m = Regex.Match(matchId, @"(?:^|match730_)(\d{15,21})(?:_|$)");
        if (!m.Success || !ulong.TryParse(m.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var id))
            return null;
        var ts = (long)(id >> 31);
        // CS2 matchmaking launched in 2023 (CS:GO-era IDs share the layout); reject anything implausible.
        var max = DateTimeOffset.UtcNow.ToUnixTimeSeconds() + 2 * 86400;
        return ts is >= 1_340_000_000 && ts <= max ? ts : null;
    }

    public static string ExtractMatchId(string demoPath)
    {
        var name = Path.GetFileNameWithoutExtension(demoPath);
        var m = Regex.Match(name, @"match730_(\d+_\d+_\d+)");
        return m.Success ? m.Groups[1].Value : name;
    }

    public static string PrettyMapName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "Unknown";
        var s = raw.StartsWith("de_", StringComparison.OrdinalIgnoreCase) ||
                raw.StartsWith("cs_", StringComparison.OrdinalIgnoreCase)
            ? raw[3..]
            : raw;
        return char.ToUpperInvariant(s[0]) + s[1..];
    }

    public static string PrettyWeapon(string w)
    {
        var key = w.Trim().ToLowerInvariant();
        if (key.StartsWith("weapon_", StringComparison.Ordinal)) key = key[7..];
        return key switch
        {
            "ak47" => "AK-47",
            "m4a1_silencer" or "m4a1_silencer_off" => "M4A1-S",
            "m4a1" => "M4A4",
            "awp" => "AWP",
            "ssg08" => "SSG 08",
            "famas" => "FAMAS",
            "galilar" => "Galil AR",
            "aug" => "AUG",
            "sg556" => "SG 553",
            "g3sg1" => "G3SG1",
            "scar20" => "SCAR-20",
            "deagle" => "Desert Eagle",
            "glock" => "Glock-18",
            "usp_silencer" or "usp_silencer_off" => "USP-S",
            "hkp2000" or "p2000" => "P2000",
            "p250" => "P250",
            "fiveseven" => "Five-SeveN",
            "tec9" => "Tec-9",
            "cz75a" => "CZ75-Auto",
            "elite" => "Dual Berettas",
            "revolver" => "R8 Revolver",
            "mp9" => "MP9",
            "mac10" => "MAC-10",
            "mp7" => "MP7",
            "mp5sd" => "MP5-SD",
            "ump45" => "UMP-45",
            "p90" => "P90",
            "bizon" => "PP-Bizon",
            "mag7" => "MAG-7",
            "nova" => "Nova",
            "xm1014" => "XM1014",
            "sawedoff" => "Sawed-Off",
            "m249" => "M249",
            "negev" => "Negev",
            "taser" => "Zeus x27",
            "hegrenade" => "HE Grenade",
            "flashbang" => "Flashbang",
            "smokegrenade" => "Smoke Grenade",
            "molotov" => "Molotov",
            "incgrenade" => "Incendiary",
            "inferno" => "Fire",
            "decoy" => "Decoy",
            "c4" or "planted_c4" => "C4",
            var k when k.Contains("knife", StringComparison.Ordinal) || k.Contains("bayonet", StringComparison.Ordinal) || k.Contains("karambit", StringComparison.Ordinal) => "Knife",
            _ => w,
        };
    }
}
