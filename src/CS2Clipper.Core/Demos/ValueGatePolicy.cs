using System.Globalization;
using CS2Clipper.Core.Config;

namespace CS2Clipper.Core.Demos;

/// <summary>
/// Leanest default Value Gate: keep a demo only if at least one round for the target player(s)
/// meets 3K+, 1v2+ clutch win, or high-score special 2K+ threshold (specials must include at
/// least two kills so a single lucky highlight cannot pass on score alone).
/// </summary>
public sealed class ValueGatePolicy
{
    public int KeepMinKills { get; init; } = 3;
    public int KeepClutch1vX { get; init; } = 2;
    public int KeepMinScore { get; init; } = 60;

    public static ValueGatePolicy FromSettings(AppSettings s) => new()
    {
        KeepMinKills = Math.Max(1, s.KeepMinKills),
        KeepClutch1vX = Math.Max(1, s.KeepClutch1vX),
        KeepMinScore = Math.Max(1, s.KeepMinScore),
    };

    public ValueGateResult Evaluate(IEnumerable<HighlightItem> candidateHighlights)
    {
        var list = candidateHighlights.OrderByDescending(h => h.Score).ThenByDescending(h => h.KillsCount).ToList();
        if (list.Count == 0)
            return new ValueGateResult(false, "no_highlights", 0, 0, [], null);

        var best = list[0];

        // The result must describe the highlight that actually qualified, not the unrelated
        // highest-scoring highlight: list is score-ordered, so FirstOrDefault picks the
        // highest-scoring qualifier for each rule.
        var multikill = list.FirstOrDefault(h => h.KillsCount >= KeepMinKills);
        if (multikill != null)
            return new ValueGateResult(true, string.Create(CultureInfo.InvariantCulture, $"multikill_{multikill.KillsCount}k"), multikill.Score, multikill.KillsCount, multikill.Tags, multikill);

        var clutch = list.FirstOrDefault(h => h.ClutchWon && h.Clutch1vX >= KeepClutch1vX);
        if (clutch != null)
            return new ValueGateResult(true, string.Create(CultureInfo.InvariantCulture, $"clutch_1v{clutch.Clutch1vX}"), clutch.Score, clutch.KillsCount, clutch.Tags, clutch);

        // Special-score rule: requires at least two kills in addition to the score threshold and
        // a special flag, so 0K/1K rounds can no longer pass on score alone.
        var special = list.FirstOrDefault(h => h.KillsCount >= 2 && h.Score >= KeepMinScore &&
            (h.HasSmoke || h.HasWall || h.HasBlind || h.HasNoScope || h.HasAir));
        if (special != null)
            return new ValueGateResult(true, string.Create(CultureInfo.InvariantCulture, $"special_score_{special.Score}"), special.Score, special.KillsCount, special.Tags, special);

        return new ValueGateResult(false, string.Create(CultureInfo.InvariantCulture, $"below_threshold(best={best.KillsCount}K,score={best.Score})"), best.Score, best.KillsCount, best.Tags, best);
    }
}
