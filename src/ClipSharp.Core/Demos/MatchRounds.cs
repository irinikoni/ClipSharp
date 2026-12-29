namespace ClipSharp.Core.Demos;

/// <summary>One round as the round picker shows it. Won and Side are null when the demo doesn't say.</summary>
public sealed record RoundLine(int Round, int Kills, bool Died, bool? Won, int? Side);

public static class MatchRounds
{
    /// <summary>
    /// The match without the coaching stats, which are large and already saved in the database.
    /// Only who won each round stays, because the round picker needs it.
    /// </summary>
    public static ParsedMatch KeepOnlyRoundLogs(ParsedMatch match) => match with
    {
        PlayerStats = match.PlayerStats?.Select(s => new PlayerMatchStats { SteamId64 = s.SteamId64, RoundLog = s.RoundLog }).ToList(),
    };

    /// <summary>Every round of the match in order, seen by one player.</summary>
    public static List<RoundLine> For(ParsedMatch match, ulong steamId64)
    {
        var log = match.PlayerStats?.FirstOrDefault(s => s.SteamId64 == steamId64)?.RoundLog ?? [];
        var results = log.GroupBy(r => r.Round).ToDictionary(g => g.Key, g => g.Last());
        var slots = match.Players.Where(p => p.SteamId64 == steamId64).Select(p => p.Slot).ToHashSet();
        return match.Rounds.OrderBy(r => r.Round).Select(r =>
        {
            results.TryGetValue(r.Round, out var result);
            return new RoundLine(
                r.Round,
                r.Kills.Count(k => k.AttackerSteamId64 == steamId64 && !(k.VictimSlot is { } own && slots.Contains(own))),
                r.Kills.Any(k => k.VictimSlot is { } v && slots.Contains(v)),
                result?.Won,
                result?.Side);
        }).ToList();
    }
}
