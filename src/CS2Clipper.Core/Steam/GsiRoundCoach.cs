using System.Text.Json;

namespace CS2Clipper.Core.Steam;

public sealed record GsiRoundFeedback(
    int Round,
    string MapName,
    string Team,
    bool? Won,
    int Kills,
    int Headshots,
    int Damage,
    bool Died,
    string Severity, // "ok", "warn", "err"
    string Headline,
    IReadOnlyList<string> Issues,
    string? Tip);

/// <summary>
/// Tracks live CS2 Game State Integration (GSI) payloads across a round and emits concise,
/// concrete end-of-round mistake feedback when <c>round.phase</c> transitions to <c>over</c>.
/// Works strictly from local-player GSI data (zero memory reading or game injection).
/// </summary>
public sealed class GsiRoundCoach
{
    private readonly object _gate = new();

    private string _mapName = "";
    private string _lastRoundPhase = "";
    private int _currentRound = -1;
    private int _lastProcessedOverRound = -1;
    private string _team = "";
    private int _consecutiveLosses;

    // Live-round peak/last-seen telemetry for the local player
    private bool _sawLiveThisRound;
    private bool _died;
    private int _buyMoney;
    private int _equipValue;
    private int _armor;
    private bool _helmet;
    private bool _defuseKit;
    private int _roundKills;
    private int _roundKillHs;
    private int _roundDmg;
    private int _lastMoney;
    private int _lastFlashed;
    private int _lastHealth = 100;
    private int _lastBurning;
    private string _activeWeaponName = "";
    private string _activeWeaponType = "";
    private string _activeWeaponState = "";
    private int _activeAmmoClip;
    private List<(string Name, int Cost)> _unusedUtil = [];
    private int _deathFlashed;
    private bool _deathReloading;
    private int _deathReloadClip;
    private string _deathHeldBadItem = "";
    private int _deathUnusedUtilCount;
    private int _deathUnusedUtilValue;
    private string _deathUnusedUtilNames = "";
    private bool _hasDeathSnapshot;

    public event Action<GsiRoundFeedback>? RoundEnded;
    public event Action? RoundStarted; // Fired on freezetime/live so overlays hide before buy menu

    public GsiRoundFeedback? LastFeedback { get; private set; }

    public void ProcessPayload(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return;

        string? mapName = null;
        string? mapPhase = null;
        int mapRound = -1;
        if (root.TryGetProperty("map", out var mapEl) && mapEl.ValueKind == JsonValueKind.Object)
        {
            mapName = GetString(mapEl, "name");
            mapPhase = GetString(mapEl, "phase")?.ToLowerInvariant();
            if (mapEl.TryGetProperty("round", out var rEl) && rEl.TryGetInt32(out var rNum))
                mapRound = rNum;
        }

        string? roundPhase = null;
        string? winTeam = null;
        if (root.TryGetProperty("round", out var roundEl) && roundEl.ValueKind == JsonValueKind.Object)
        {
            roundPhase = GetString(roundEl, "phase")?.ToLowerInvariant();
            winTeam = GetString(roundEl, "win_team")?.ToUpperInvariant();
        }

        GsiRoundFeedback? emitEnd = null;
        bool emitStart = false;

        lock (_gate)
        {
            if (!string.IsNullOrWhiteSpace(mapName)) _mapName = mapName;
            if (mapPhase is "warmup" or "gameover")
            {
                if (_lastRoundPhase == "over") emitStart = true;
                _lastRoundPhase = mapPhase;
                ResetRound();
                if (mapPhase == "gameover") _consecutiveLosses = 0;
            }
            else
            {
                // Detect round number change
                if (mapRound >= 0 && mapRound != _currentRound && roundPhase != "over")
                {
                    _currentRound = mapRound;
                    ResetRound();
                }

                // Update player telemetry when present
                if (root.TryGetProperty("player", out var pEl) && pEl.ValueKind == JsonValueKind.Object)
                {
                    var team = GetString(pEl, "team")?.ToUpperInvariant();
                    if (team is "CT" or "T") _team = team;

                    // Only inspect local/alive player stats if not in pure gameover
                    if (pEl.TryGetProperty("state", out var st) && st.ValueKind == JsonValueKind.Object)
                    {
                        int hp = GetInt(st, "health", _lastHealth);
                        int armor = GetInt(st, "armor", _armor);
                        bool helmet = GetBool(st, "helmet");
                        bool kit = GetBool(st, "defusekit");
                        int flashed = GetInt(st, "flashed", 0);
                        int burning = GetInt(st, "burning", 0);
                        int money = GetInt(st, "money", _lastMoney);
                        int eqVal = GetInt(st, "equip_value", _equipValue);
                        int rKills = GetInt(st, "round_kills", _roundKills);
                        int rKillHs = GetInt(st, "round_killhs", _roundKillHs);
                        int rDmg = GetInt(st, "round_totaldmg", _roundDmg);

                        if (roundPhase == "freezetime")
                        {
                            _buyMoney = Math.Max(_buyMoney, money);
                            _equipValue = Math.Max(_equipValue, eqVal);
                            _armor = armor;
                            _helmet = helmet;
                            _defuseKit = kit;
                        }
                        else if (roundPhase == "live")
                        {
                            if (!_sawLiveThisRound)
                            {
                                _sawLiveThisRound = true;
                                _buyMoney = Math.Max(_buyMoney, money);
                                _equipValue = Math.Max(_equipValue, eqVal);
                                _armor = armor;
                                _helmet = helmet;
                                _defuseKit = kit;
                            }
                            if (eqVal > _equipValue) _equipValue = eqVal;
                            if (armor > _armor) _armor = armor;
                            if (helmet) _helmet = true;
                            if (kit) _defuseKit = true;
                        }

                        if (rKills > _roundKills) _roundKills = rKills;
                        if (rKillHs > _roundKillHs) _roundKillHs = rKillHs;
                        if (rDmg > _roundDmg) _roundDmg = rDmg;
                        _lastMoney = money;

                        // Parse weapons BEFORE evaluating death snapshot, and NEVER wipe _unusedUtil on a 0-HP death packet
                        // (CS2 sends weapons: {} on the tick the player dies).
                        if (hp > 0 && pEl.TryGetProperty("weapons", out var wObj) && wObj.ValueKind == JsonValueKind.Object)
                            ParseWeapons(wObj);

                        // Capture death snapshot on transition to 0 HP during live play
                        if (hp <= 0 && _lastHealth > 0 && _sawLiveThisRound && !_hasDeathSnapshot)
                        {
                            _died = true;
                            _hasDeathSnapshot = true;
                            _deathFlashed = Math.Max(flashed, _lastFlashed);
                            _deathReloading = string.Equals(_activeWeaponState, "reloading", StringComparison.OrdinalIgnoreCase);
                            _deathReloadClip = _activeAmmoClip;
                            _deathHeldBadItem = ClassifyBadHeldItem(_activeWeaponType, _activeWeaponName);
                            _deathUnusedUtilCount = _unusedUtil.Count;
                            _deathUnusedUtilValue = _unusedUtil.Sum(u => u.Cost);
                            _deathUnusedUtilNames = string.Join(", ", _unusedUtil.Select(u => u.Name));
                        }

                        _lastHealth = hp;
                        _lastFlashed = flashed;
                        _lastBurning = burning;
                    }
                }

                // Transition: over -> freezetime or live (hide overlay so buy menu is NEVER blocked!)
                if ((roundPhase is "freezetime" or "live") && _lastRoundPhase == "over")
                {
                    emitStart = true;
                }

                // Transition: live -> over (emit end-of-round coaching card)
                if (roundPhase == "over" && _lastRoundPhase != "over" && _sawLiveThisRound)
                {
                    int displayRound = (mapRound >= 0 ? mapRound : Math.Max(0, _currentRound));
                    if (displayRound != _lastProcessedOverRound)
                    {
                        _lastProcessedOverRound = displayRound;
                        emitEnd = BuildFeedback(displayRound, winTeam);
                        LastFeedback = emitEnd;
                    }
                }

                if (!string.IsNullOrWhiteSpace(roundPhase))
                    _lastRoundPhase = roundPhase;
            }
        }

        if (emitStart)
        {
            try { RoundStarted?.Invoke(); } catch { }
        }
        if (emitEnd != null)
        {
            try { RoundEnded?.Invoke(emitEnd); } catch { }
        }
    }

    private void ParseWeapons(JsonElement wObj)
    {
        var util = new List<(string Name, int Cost)>(4);
        foreach (var prop in wObj.EnumerateObject())
        {
            var w = prop.Value;
            if (w.ValueKind != JsonValueKind.Object) continue;
            var name = GetString(w, "name") ?? "";
            var type = GetString(w, "type") ?? "";
            var state = GetString(w, "state") ?? "";
            int clip = GetInt(w, "ammo_clip", -1);

            if (string.Equals(state, "active", StringComparison.OrdinalIgnoreCase) ||
                string.Equals(state, "reloading", StringComparison.OrdinalIgnoreCase))
            {
                _activeWeaponName = name;
                _activeWeaponType = type;
                _activeWeaponState = state;
                if (clip >= 0) _activeAmmoClip = clip;
            }

            if (string.Equals(type, "Grenade", StringComparison.OrdinalIgnoreCase))
            {
                var low = name.ToLowerInvariant();
                if (low.Contains("flashbang")) util.Add(("Flash", 200));
                else if (low.Contains("smoke")) util.Add(("Smoke", 300));
                else if (low.Contains("hegrenade")) util.Add(("HE", 300));
                else if (low.Contains("molotov")) util.Add(("Molly", 400));
                else if (low.Contains("incgrenade")) util.Add(("Incendiary", 500));
            }
        }
        _unusedUtil = util;
    }

    private static string ClassifyBadHeldItem(string type, string name)
    {
        var low = name.ToLowerInvariant();
        if (string.Equals(type, "Grenade", StringComparison.OrdinalIgnoreCase)) return "utility";
        if (string.Equals(type, "Knife", StringComparison.OrdinalIgnoreCase) || low.Contains("knife") || low.Contains("bayonet")) return "knife";
        if (string.Equals(type, "C4", StringComparison.OrdinalIgnoreCase) || low.Contains("c4")) return "C4";
        return "";
    }

    private GsiRoundFeedback BuildFeedback(int roundNum, string? winTeam)
    {
        bool? won = null;
        if (winTeam is "CT" or "T" && _team is "CT" or "T")
        {
            won = string.Equals(winTeam, _team, StringComparison.OrdinalIgnoreCase);
            _consecutiveLosses = won.Value ? 0 : _consecutiveLosses + 1;
        }

        var issues = new List<string>(4);
        string? tip = null;

        if (_died)
        {
            if (!string.IsNullOrEmpty(_deathHeldBadItem))
            {
                issues.Add($"Caught holding {_deathHeldBadItem}");
                tip ??= "Clear angles or step behind cover before switching off your gun.";
            }

            if (_deathReloading && _deathReloadClip >= 10)
            {
                issues.Add($"Died mid-reload ({_deathReloadClip} bullets left)");
                tip ??= "Resist reloading with 10+ bullets left outside hard cover.";
            }

            if (_deathFlashed >= 120)
            {
                issues.Add("Died heavily blinded");
                tip ??= "Turn away on flash pop or tuck behind cover before re-peeking.";
            }

            if (_deathUnusedUtilCount >= 2)
            {
                issues.Add($"{_deathUnusedUtilCount} unused nades (${_deathUnusedUtilValue}): {_deathUnusedUtilNames}");
                tip ??= "Throw early info/delay util before taking dry duels.";
            }
            else if (_deathUnusedUtilCount == 1 && _roundKills == 0 && _roundDmg < 25)
            {
                issues.Add($"Left 1 nade unused ({_deathUnusedUtilNames})");
            }
        }

        // Gear checks
        if (won == false && _team == "CT" && !_defuseKit && _buyMoney >= 400 && _equipValue >= 2800)
        {
            issues.Add("No defuse kit on buy round");
            tip ??= "Buy a kit ($400) on CT gun rounds when affordable.";
        }
        if (won == false && _equipValue >= 2500 && _armor == 0)
        {
            issues.Add("Took a buy fight with no armor");
            tip ??= "Never buy a rifle without armor unless dropping for a teammate.";
        }

        // Impact & economy checks
        if (won == false && _roundKills == 0 && _roundDmg == 0)
        {
            issues.Add("0 damage dealt this round");
            tip ??= "Trade behind a teammate or open with chip HE/molly damage.";
        }
        if (won == false && _lastMoney >= 2900 && _equipValue < 2200)
        {
            issues.Add($"Lost eco/force with ${_lastMoney:N0} unspent");
        }
        if (_consecutiveLosses >= 3)
        {
            issues.Add($"{_consecutiveLosses} losses in a row — slow down");
        }

        // Keep overlay scannable: max 4 issues
        if (issues.Count > 4) issues.RemoveRange(4, issues.Count - 4);

        string severity;
        string headline;
        if (issues.Count == 0)
        {
            severity = "ok";
            if (!_died && won == false && _equipValue >= 3000)
                headline = "Saved rifle cleanly";
            else if (_roundKills >= 2)
                headline = $"Clean round — {_roundKills}K, {_roundDmg} dmg";
            else
                headline = won == true ? "Round won — clean play" : "Solid try — no obvious leak";
        }
        else
        {
            severity = _died && (!string.IsNullOrEmpty(_deathHeldBadItem) || (_deathReloading && _deathReloadClip >= 10) || _deathUnusedUtilCount >= 2)
                ? "err"
                : "warn";
            headline = issues[0];
        }

        return new GsiRoundFeedback(
            Round: Math.Max(1, roundNum),
            MapName: _mapName,
            Team: _team,
            Won: won,
            Kills: _roundKills,
            Headshots: _roundKillHs,
            Damage: _roundDmg,
            Died: _died,
            Severity: severity,
            Headline: headline,
            Issues: issues,
            Tip: tip);
    }

    private void ResetRound()
    {
        _sawLiveThisRound = false;
        _died = false;
        _buyMoney = 0;
        _equipValue = 0;
        _armor = 0;
        _helmet = false;
        _defuseKit = false;
        _roundKills = 0;
        _roundKillHs = 0;
        _roundDmg = 0;
        _lastMoney = 0;
        _lastFlashed = 0;
        _lastHealth = 100;
        _lastBurning = 0;
        _activeWeaponName = "";
        _activeWeaponType = "";
        _activeWeaponState = "";
        _activeAmmoClip = 0;
        _unusedUtil.Clear();
        _hasDeathSnapshot = false;
        _deathFlashed = 0;
        _deathReloading = false;
        _deathReloadClip = 0;
        _deathHeldBadItem = "";
        _deathUnusedUtilCount = 0;
        _deathUnusedUtilValue = 0;
        _deathUnusedUtilNames = "";
    }

    private static string? GetString(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static int GetInt(JsonElement el, string prop, int fallback) =>
        el.TryGetProperty(prop, out var v) && v.TryGetInt32(out var n) ? n : fallback;

    private static bool GetBool(JsonElement el, string prop) =>
        el.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.True;
}
