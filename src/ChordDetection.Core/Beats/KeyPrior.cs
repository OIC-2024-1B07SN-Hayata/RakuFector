using ChordDetection.Core.Models;
using ChordDetection.Core.Keys;

namespace ChordDetection.Core.Beats;

/// <summary>
/// The weak key prior (<see cref="BeatChordOptions.UseKeyPrior"/>): the whole take's chroma (beats that are neither silent nor
/// brushing) correlated with the 24 Krumhansl–Kessler profiles; the two best keys mixed by their correlations; per state a
/// penalty of λ × (0 diatonic, ½ for ♭VII / iv / V/V / V/vi, 1 otherwise). N gets none.
/// In a minor key the diatonic chords are i, III, iv, v, V, VI, VII and the half-penalty ones IV, V/V and I.
/// </summary>
public static class KeyPrior
{
    /// <summary>Correlation of a 12-bin chroma with the profile of every key: index tonic (0–11) major, 12 + tonic minor.</summary>
    public static double[] KeyScores(double[] chroma)
    {
        var r = new double[24];
        for (int t = 0; t < 12; t++)
        {
            r[t] = Pearson(chroma, KeyEstimator.MajorProfileValues, t);
            r[12 + t] = Pearson(chroma, KeyEstimator.MinorProfileValues, t);
        }
        return r;
    }

    /// <summary>The two best keys and their weights (correlations below 0 count 0; the best alone when both are 0).</summary>
    public static (int Key, double Weight)[] TopKeys(double[] chroma)
    {
        var r = KeyScores(chroma);
        var order = Enumerable.Range(0, 24).OrderByDescending(i => r[i]).Take(2).ToArray();
        double a = Math.Max(0, r[order[0]]), b = Math.Max(0, r[order[1]]);
        if (a + b <= 0) return [(order[0], 1.0)];
        return [(order[0], a / (a + b)), (order[1], b / (a + b))];
    }

    /// <summary>0 (diatonic), 0.5 (near: ♭VII, iv, V/V, V/vi) or 1 for a major / minor chord in a key (index as <see cref="KeyScores"/>).</summary>
    public static double Level(int root, bool minor, int key)
    {
        int tonic = key % 12;
        bool minorKey = key >= 12;
        int d = PitchClasses.Of(root - tonic);
        (int, bool)[] diatonic = minorKey
            ? [(0, true), (3, false), (5, true), (7, true), (7, false), (8, false), (10, false)]
            : [(0, false), (2, true), (4, true), (5, false), (7, false), (9, true)];
        (int, bool)[] near = minorKey
            ? [(5, false), (2, false), (0, false)]
            : [(10, false), (5, true), (2, false), (4, false)];
        if (diatonic.Contains((d, minor))) return 0;
        if (near.Contains((d, minor))) return 0.5;
        return 1;
    }

    /// <summary>Per scorer state: λ × the weighted level over the two best keys of the take; null when nothing can be estimated.</summary>
    public static double[]? Penalties(IReadOnlyList<BeatFeature> features, BeatChordScorer scorer, double lambda)
    {
        var total = new double[12];
        foreach (var f in features)
            if (!f.IsSilent && !f.IsBrushing)
                for (int pc = 0; pc < 12; pc++) total[pc] += f.Chroma[pc];
        if (total.Sum() <= 0) return null;
        return Penalties(TopKeys(total), scorer, lambda);
    }

    public static double[] Penalties((int Key, double Weight)[] keys, BeatChordScorer scorer, double lambda)
    {
        var p = new double[scorer.States.Count];
        for (int s = 0; s < p.Length; s++)
        {
            var shown = scorer.OutputStates[scorer.States[s].OutputIndex];
            if (shown.IsNoChord) continue;
            var type = shown.Chord.Type!;
            bool minor = type.Contains(3) && !type.Contains(4);
            p[s] = lambda * keys.Sum(k => k.Weight * Level(shown.Chord.Root, minor, k.Key));
        }
        return p;
    }

    private static double Pearson(double[] x, IReadOnlyList<double> profile, int tonic)
    {
        double mx = x.Average(), my = profile.Average();
        double sxy = 0, sxx = 0, syy = 0;
        for (int i = 0; i < 12; i++)
        {
            double a = x[i] - mx, b = profile[PitchClasses.Of(i - tonic)] - my;
            sxy += a * b; sxx += a * a; syy += b * b;
        }
        return sxx > 0 && syy > 0 ? sxy / Math.Sqrt(sxx * syy) : 0;
    }
}
