namespace ChordDetection.Core.Beats;

/// <summary>
/// <see cref="BeatChordOptions.BeatRegularize"/>: the estimated beats fitted with a straight line (equal spacing, least squares
/// over the beat index); when no beat is further from the line than <see cref="BeatChordOptions.BeatRegularizeMaxDeviation"/> of
/// the fitted beat length, the beats are replaced by the line. Otherwise (a tempo that moves) they are kept.
/// </summary>
public static class BeatRegularizer
{
    /// <summary>The regularised beats, or the same list when they are kept (fewer than 4 beats, or too far from the line).</summary>
    public static IReadOnlyList<double> Regularize(IReadOnlyList<double> beats, double maxDeviation, out double worst)
    {
        worst = double.NaN;
        int n = beats.Count;
        if (n < 4) return beats;
        double mx = (n - 1) / 2.0, my = beats.Average(), sxy = 0, sxx = 0;
        for (int i = 0; i < n; i++) { sxy += (i - mx) * (beats[i] - my); sxx += (i - mx) * (i - mx); }
        double slope = sxy / sxx;
        if (slope <= 0) return beats;
        double intercept = my - slope * mx;
        worst = Enumerable.Range(0, n).Max(i => Math.Abs(beats[i] - (intercept + slope * i))) / slope;
        if (worst > maxDeviation) return beats;
        return [.. Enumerable.Range(0, n).Select(i => intercept + slope * i)];
    }

    /// <summary>The timeline with regularised beats (tempo from the line) or unchanged.</summary>
    public static BeatTimeline Apply(BeatTimeline t, double maxDeviation)
    {
        var beats = Regularize(t.Beats, maxDeviation, out _);
        if (ReferenceEquals(beats, t.Beats)) return t;
        double step = (beats[^1] - beats[0]) / (beats.Count - 1);
        return t with { Beats = beats, Bpm = 60 / step };
    }
}
