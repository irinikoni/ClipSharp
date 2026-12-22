namespace ClipSharp.Core.Demos;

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
        "Aim, taps, flicks and head height");

    public static readonly WorkshopDrill RecoilMaster = new(
        "recoil_master",
        "Recoil Master - Spray Training",
        "https://steamcommunity.com/sharedfiles/filedetails/?id=3100869952",
        "map_workshop 3100869952 recoil_master",
        "AK and M4 spray with a guide crosshair");

    public static readonly WorkshopDrill FastAimReflex = new(
        "fast_aim_reflex",
        "Fast Aim / Reflex Training",
        "https://steamcommunity.com/sharedfiles/filedetails/?id=3070758981",
        "map_workshop 3070758981",
        "Reaction time on rushing targets");

    public static readonly WorkshopDrill CsStatsTraining = new(
        "csstats_hub",
        "CSStats Training Map (CSGOHUB)",
        "https://steamcommunity.com/sharedfiles/filedetails/?id=3070389038",
        "map_workshop 3070389038",
        "Counter-strafing, prefire, range and movement");

    public static readonly WorkshopDrill YpracHub = new(
        "yprac_hub",
        "Yprac Hub",
        "https://steamcommunity.com/sharedfiles/filedetails/?id=3070715607",
        "map_workshop 3070715607",
        "64+ prefire routes and 1,400+ grenade lineups");

    public static readonly WorkshopDrill AimRush = new(
        "aim_rush",
        "Aim_Rush",
        "https://steamcommunity.com/sharedfiles/filedetails/?id=3105821815",
        "map_workshop 3105821815",
        "Peek duels, opening shots and spray transfers");

    public static readonly WorkshopDrill FiveEAimHub = new(
        "5e_aimhub",
        "5E Aim Hub",
        "https://steamcommunity.com/sharedfiles/filedetails/?id=3086023598",
        "map_workshop 3086023598",
        "Warm-up routines and aim drills");

    public static WorkshopDrill MapUtilitySearch(string mapName)
    {
        var pretty = DemoAnalyzer.PrettyMapName(mapName);
        var query = Uri.EscapeDataString($"{pretty} utility prefire");
        return new WorkshopDrill(
            $"map_{mapName.ToLowerInvariant()}",
            $"{pretty} grenades and prefire (Workshop)",
            $"https://steamcommunity.com/workshop/browse/?appid=730&searchtext={query}",
            "map_workshop 3070715607",
            $"Smokes, pop flashes and prefire on {pretty}");
    }
}
