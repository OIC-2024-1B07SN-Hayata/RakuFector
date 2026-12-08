namespace ChordDetection.Evaluation.Suite;

/// <summary>Moves hand-drafted label boundaries onto detected beats.</summary>
public static class DraftSnap
{
    /// <summary>The nearest beat when one lies within <paramref name="maxDistance"/> seconds; otherwise the time itself (and false).</summary>
    public static (double Time, bool Snapped) Snap(IReadOnlyList<double> beats, double t, double maxDistance)
    {
        if (beats.Count == 0) return (t, false);
        double b = beats.MinBy(x => Math.Abs(x - t));
        return Math.Abs(b - t) <= maxDistance ? (b, true) : (t, false);
    }
}
