namespace ChordDetection.Core.Chords;

/// <summary>Turns candidate probabilities into the confidence (確からしさ) shown for a chord.</summary>
public static class ChordConfidence
{
    /// <summary>Default lead (in probability) below which the winner counts as "torn" with the runner-up.</summary>
    public const double DefaultAmbiguousMargin = 0.15;

    /// <summary>From this confidence a chord is shown normally (no % or candidates under it).</summary>
    public const double High = 0.7;

    /// <summary>Below this confidence a chord is shown dashed with "?".</summary>
    public const double Low = 0.4;

    /// <summary>
    /// Probability of the first candidate, lowered when the second one is within <paramref name="margin"/>:
    /// down to 60 % of it at a tie, because a close runner-up means the classifier is unsure even when the
    /// winner's share looks fine.
    /// </summary>
    public static double Of(IReadOnlyList<ChordCandidate> candidates, double margin = DefaultAmbiguousMargin)
    {
        ArgumentNullException.ThrowIfNull(candidates);
        if (candidates.Count == 0) return 0;
        double p1 = candidates[0].Probability;
        double p2 = candidates.Count > 1 ? candidates[1].Probability : 0;
        double lead = p1 - p2;
        if (margin <= 0 || lead >= margin) return p1;
        return p1 * (0.6 + 0.4 * Math.Max(0, lead) / margin);
    }
}
