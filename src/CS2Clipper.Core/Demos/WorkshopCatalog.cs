namespace CS2Clipper.Core.Demos;

public sealed record WorkshopDrill(
    string Id,
    string Name,
    string Url,
    string ConsoleCmd,
    string Focus);

/// <summary>
/// Curated, verified CS2 Steam Workshop training maps linked directly to diagnosed weak spots.
/// Every ID points to an active CS2 Workshop item.
/// </summary>
public static class WorkshopCatalog
{
    public static readonly WorkshopDrill AimBotz = new(
        "aim_botz",
        "Aim Botz - Aim Training",
        "https://steamcommunity.com/sharedfiles/filedetails/?id=3070244462",
        "map_workshop 3070244462 aim_botz",
        "Raw aim, taps, flicks & head-level crosshair height");

    public static readonly WorkshopDrill RecoilMaster = new(
        "recoil_master",
        "Recoil Master - Spray Training",
        "https://steamcommunity.com/sharedfiles/filedetails/?id=3100869952",
        "map_workshop 3100869952 recoil_master",
        "AK/M4 spray patterns with ghost crosshair guide");

    public static readonly WorkshopDrill FastAimReflex = new(
        "fast_aim_reflex",
        "Fast Aim / Reflex Training",
        "https://steamcommunity.com/sharedfiles/filedetails/?id=3070758981",
        "map_workshop 3070758981",
        "Reaction speed & time-to-damage on rushing targets");

    public static readonly WorkshopDrill CsStatsTraining = new(
        "csstats_hub",
        "CSStats Training Map (CSGOHUB)",
        "https://steamcommunity.com/sharedfiles/filedetails/?id=3070389038",
        "map_workshop 3070389038",
        "Counter-strafe shuffle bots, prefire, range & movement");

    public static readonly WorkshopDrill YpracHub = new(
        "yprac_hub",
        "Yprac Hub",
        "https://steamcommunity.com/sharedfiles/filedetails/?id=3070715607",
        "map_workshop 3070715607",
        "64+ prefire routes & 1,400+ smoke/flash/molly lineups");

    public static readonly WorkshopDrill AimRush = new(
        "aim_rush",
        "Aim_Rush",
        "https://steamcommunity.com/sharedfiles/filedetails/?id=3105821815",
        "map_workshop 3105821815",
        "Realistic peeking duels, opening shots & spray transfers");

    public static readonly WorkshopDrill FiveEAimHub = new(
        "5e_aimhub",
        "5E Aim Hub",
        "https://steamcommunity.com/sharedfiles/filedetails/?id=3086023598",
        "map_workshop 3086023598",
        "Daily warm-up routines & structured aim drills");

    public static WorkshopDrill MapUtilitySearch(string mapName)
    {
        var pretty = DemoAnalyzer.PrettyMapName(mapName);
        var query = Uri.EscapeDataString($"{pretty} utility prefire");
        return new WorkshopDrill(
            $"map_{mapName.ToLowerInvariant()}",
            $"{pretty} Utility & Prefire (Workshop)",
            $"https://steamcommunity.com/workshop/browse/?appid=730&searchtext={query}",
            "map_workshop 3070715607",
            $"Smokes, pop-flashes & prefire routes on {pretty}");
    }
}
