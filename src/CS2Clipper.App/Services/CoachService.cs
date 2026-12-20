using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using CS2Clipper.Core.Config;
using CS2Clipper.Core.Demos;
using CS2Clipper.Core.Win32;

namespace CS2Clipper.App;

/// <summary>Projects persisted Tier 1 + Tier 2 player coaching diagnostics from SQLite.</summary>
internal sealed class CoachService
{
    private readonly AppServiceRegistry _registry;

    internal CoachService(AppServiceRegistry registry) => _registry = registry;

    internal JsonObject GetOverview(JsonElement args)
    {
        var steamPath = SteamEnvironment.FindSteamPath();
        var localAccounts = SteamEnvironment.DetectSteamAccounts(steamPath);
        var localSids = localAccounts.Select(a => a.SteamId64).ToHashSet();

        var coachedPlayers = _registry.Ledger.ListCoachedPlayers();
        ulong targetSid = 0;
        if (args.ValueKind == JsonValueKind.Object && args.TryGetProperty("steamid64", out var sEl) &&
            ulong.TryParse(sEl.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedSid) && parsedSid > 0)
        {
            targetSid = parsedSid;
        }
        else if (_registry.Steam.SteamId64 is > 0 && coachedPlayers.Any(p => p.SteamId64 == _registry.Steam.SteamId64.Value))
        {
            targetSid = _registry.Steam.SteamId64.Value;
        }
        else
        {
            targetSid = coachedPlayers.FirstOrDefault(p => localSids.Contains(p.SteamId64)).SteamId64;
            if (targetSid == 0 && localAccounts.Count > 0) targetSid = localAccounts[0].SteamId64;
            if (targetSid == 0 && coachedPlayers.Count > 0) targetSid = coachedPlayers[0].SteamId64;
        }

        string? mapFilter = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("map", out var mEl) ? mEl.GetString() : null;
        if (string.IsNullOrWhiteSpace(mapFilter) || mapFilter == "__all__") mapFilter = null;
        int limit = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("limit", out var lEl) && lEl.TryGetInt32(out var lVal)
            ? Math.Clamp(lVal, 1, Core.Data.MatchLedgerStore.MaxCoachMatches)
            : 25;
        long? fromUnix = ReadUnix(args, "from");
        long? toUnix = ReadUnix(args, "to");
        if (fromUnix > toUnix) (fromUnix, toUnix) = (toUnix, fromUnix);

        // Map dropdown lists every map in the date range (ignoring the map filter) so it stays populated.
        var allForPlayer = targetSid > 0
            ? _registry.Ledger.ListPlayerMatchStats(targetSid, mapFilter: null, limit: Core.Data.MatchLedgerStore.MaxCoachMatches, fromUnix, toUnix)
            : [];
        var filtered = mapFilter != null
            ? allForPlayer.Where(m => string.Equals(m.Map, mapFilter, StringComparison.OrdinalIgnoreCase)).Take(limit).ToList()
            : allForPlayer.Take(limit).ToList();
        long? firstTs = filtered.Count > 0 ? filtered.Min(m => m.PlayedAtUtc) : null;
        long? lastTs = filtered.Count > 0 ? filtered.Max(m => m.PlayedAtUtc) : null;

        var report = CoachingEngine.BuildReport(filtered);

        var playersArr = new JsonArray();
        foreach (var p in coachedPlayers.OrderByDescending(x => localSids.Contains(x.SteamId64)).ThenByDescending(x => x.Matches))
        {
            IpcJson.AddObj(playersArr, new JsonObject
            {
                ["steamid64"] = p.SteamId64.ToString(CultureInfo.InvariantCulture),
                ["name"] = string.IsNullOrWhiteSpace(p.Name) ? p.SteamId64.ToString(CultureInfo.InvariantCulture) : p.Name,
                ["matches"] = p.Matches,
                ["is_local"] = localSids.Contains(p.SteamId64),
            });
        }

        var mapsArr = new JsonArray();
        foreach (var g in allForPlayer.GroupBy(m => m.Map, StringComparer.OrdinalIgnoreCase).OrderByDescending(g => g.Count()))
        {
            var code = g.First().Map;
            IpcJson.AddObj(mapsArr, new JsonObject
            {
                ["map"] = code,
                ["label"] = DemoAnalyzer.PrettyMapName(code),
                ["matches"] = g.Count(),
            });
        }

        return new JsonObject
        {
            ["steamid64"] = targetSid > 0 ? targetSid.ToString(CultureInfo.InvariantCulture) : "",
            ["map_filter"] = mapFilter ?? "__all__",
            ["limit"] = limit,
            ["from"] = fromUnix,
            ["to"] = toUnix,
            ["range_total"] = mapFilter != null
                ? allForPlayer.Count(m => string.Equals(m.Map, mapFilter, StringComparison.OrdinalIgnoreCase))
                : allForPlayer.Count,
            ["first_played_at"] = firstTs,
            ["last_played_at"] = lastTs,
            ["players"] = playersArr,
            ["available_maps"] = mapsArr,
            ["report"] = JsonSerializer.SerializeToNode(report, CoreJsonContext.Default.CoachReport),
        };
    }

    /// <summary>Reads an optional unix-seconds bound sent as a JSON number or numeric string.</summary>
    private static long? ReadUnix(JsonElement args, string name)
    {
        if (args.ValueKind != JsonValueKind.Object || !args.TryGetProperty(name, out var el)) return null;
        long v;
        if (el.ValueKind == JsonValueKind.Number && el.TryGetInt64(out v)) return v > 0 ? v : null;
        if (el.ValueKind == JsonValueKind.String &&
            long.TryParse(el.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out v)) return v > 0 ? v : null;
        return null;
    }
}
