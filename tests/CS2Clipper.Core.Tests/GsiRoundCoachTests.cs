using System.Text.Json;
using CS2Clipper.Core.Steam;
using Xunit;

namespace CS2Clipper.Core.Tests;

public sealed class GsiRoundCoachTests
{
    private static void Feed(GsiRoundCoach coach, string json)
    {
        using var doc = JsonDocument.Parse(json);
        coach.ProcessPayload(doc.RootElement);
    }

    [Fact]
    public void EmitsEndOfRoundMistakes_AndHidesOnRoundStart()
    {
        var coach = new GsiRoundCoach();
        GsiRoundFeedback? received = null;
        int startCount = 0;
        coach.RoundEnded += fb => received = fb;
        coach.RoundStarted += () => startCount++;

        // Buy phase with plenty of money
        Feed(coach, """
        {
          "map": { "name": "de_mirage", "phase": "live", "round": 4 },
          "round": { "phase": "freezetime" },
          "player": {
            "team": "CT",
            "state": { "health": 100, "armor": 100, "helmet": true, "defusekit": false, "money": 4800, "equip_value": 4100, "round_kills": 0, "round_totaldmg": 0 },
            "weapons": {
              "weapon_0": { "name": "weapon_m4a1_silencer", "type": "Rifle", "state": "active", "ammo_clip": 20 },
              "weapon_1": { "name": "weapon_flashbang", "type": "Grenade", "state": "holstered" },
              "weapon_2": { "name": "weapon_smokegrenade", "type": "Grenade", "state": "holstered" }
            }
          }
        }
        """);

        // Live start
        Feed(coach, """
        {
          "map": { "name": "de_mirage", "phase": "live", "round": 4 },
          "round": { "phase": "live" },
          "player": {
            "team": "CT",
            "state": { "health": 100, "armor": 100, "helmet": true, "defusekit": false, "money": 400, "equip_value": 4100, "round_kills": 0, "round_totaldmg": 0 },
            "weapons": {
              "weapon_0": { "name": "weapon_m4a1_silencer", "type": "Rifle", "state": "reloading", "ammo_clip": 16 },
              "weapon_1": { "name": "weapon_flashbang", "type": "Grenade", "state": "holstered" },
              "weapon_2": { "name": "weapon_smokegrenade", "type": "Grenade", "state": "holstered" }
            }
          }
        }
        """);

        // Player dies mid-reload with 2 unused nades
        Feed(coach, """
        {
          "map": { "name": "de_mirage", "phase": "live", "round": 4 },
          "round": { "phase": "live" },
          "player": {
            "team": "CT",
            "state": { "health": 0, "armor": 0, "defusekit": false, "money": 400, "equip_value": 4100, "round_kills": 0, "round_totaldmg": 0 },
            "weapons": {}
          }
        }
        """);

        // Round ends (T wins)
        Feed(coach, """
        {
          "map": { "name": "de_mirage", "phase": "live", "round": 4 },
          "round": { "phase": "over", "win_team": "T" }
        }
        """);

        Assert.NotNull(received);
        Assert.Equal("err", received!.Severity);
        Assert.Equal(false, received.Won);
        Assert.True(received.Died);
        Assert.Contains(received.Issues, i => i.Contains("mid-reload"));
        Assert.Contains(received.Issues, i => i.Contains("2 unused nades"));
        Assert.Contains(received.Issues, i => i.Contains("defuse kit"));

        // Next round enters freezetime -> overlay must hide so buy menu is never covered
        Feed(coach, """
        {
          "map": { "name": "de_mirage", "phase": "live", "round": 5 },
          "round": { "phase": "freezetime" }
        }
        """);
        Assert.Equal(1, startCount);
    }

    [Fact]
    public void CleanWinningRound_ReturnsOkSeverity()
    {
        var coach = new GsiRoundCoach();
        GsiRoundFeedback? received = null;
        coach.RoundEnded += fb => received = fb;

        Feed(coach, """
        {
          "map": { "name": "de_dust2", "phase": "live", "round": 2 },
          "round": { "phase": "live" },
          "player": {
            "team": "T",
            "state": { "health": 68, "armor": 92, "helmet": true, "money": 1200, "equip_value": 3900, "round_kills": 2, "round_totaldmg": 154 },
            "weapons": { "weapon_0": { "name": "weapon_ak47", "type": "Rifle", "state": "active", "ammo_clip": 14 } }
          }
        }
        """);
        Feed(coach, """
        {
          "map": { "name": "de_dust2", "phase": "live", "round": 2 },
          "round": { "phase": "over", "win_team": "T" }
        }
        """);

        Assert.NotNull(received);
        Assert.Equal("ok", received!.Severity);
        Assert.Empty(received.Issues);
        Assert.Contains("2K", received.Headline);
    }
}
