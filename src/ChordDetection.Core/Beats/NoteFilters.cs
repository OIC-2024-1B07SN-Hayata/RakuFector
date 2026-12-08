using ChordDetection.Core.Models;

namespace ChordDetection.Core.Beats;

/// <summary>The five filters against notes taken too readily (ブラッシング・倍音・残り音).</summary>
public enum NoteFilter
{
    /// <summary>Short notes: a median over time per pitch (real notes ring on).</summary>
    F1,
    /// <summary>At most a few pitches per frame, and none far below the strongest (a guitar sounds at most 6).</summary>
    F2,
    /// <summary>Blurry frames (spread over many pitches, high entropy) count less.</summary>
    F3,
    /// <summary>Overtones: each pitch minus weighted values of the pitches an octave / 12th / … below.</summary>
    F4,
    /// <summary>Ringing notes of the previous strum: in a strummed beat, pitches without an onset count less.</summary>
    F5,
}

/// <summary>Settings of <see cref="NoteFilters"/>. All filters are off by default (the result is then unchanged).</summary>
public sealed record NoteFilterOptions
{
    public bool F1 { get; init; }
    /// <summary>Length of the median (frames, odd; 9 ≈ 105 ms).</summary>
    public int F1Frames { get; init; } = 9;

    public bool F4 { get; init; }
    /// <summary>Multiplies every overtone weight.</summary>
    public double F4Scale { get; init; } = 1.0;
    /// <summary>Semitones above a lower pitch where its overtones lie, with the weight subtracted.</summary>
    public IReadOnlyList<(int Semitones, double Weight)> F4Harmonics { get; init; } = [(12, 0.5), (19, 0.4), (24, 0.3), (28, 0.25)];

    public bool F2 { get; init; }
    public int F2MaxPoly { get; init; } = 6;
    /// <summary>Pitches below this × the frame's maximum are set to 0.</summary>
    public double F2Rel { get; init; } = 0.3;

    public bool F3 { get; init; }
    /// <summary>Frame weight = (1 − normalised entropy) ^ this.</summary>
    public double F3Gamma { get; init; } = 1.0;

    public bool F5 { get; init; }
    /// <summary>An onset probability above this counts as a struck pitch.</summary>
    public double F5OnsetThreshold { get; init; } = 0.3;
    /// <summary>A beat with at least this many struck pitches is a strummed beat.</summary>
    public int F5MinOnsets { get; init; } = 2;
    /// <summary>Weight of pitches without an onset in a strummed beat.</summary>
    public double F5Weight { get; init; } = 0.5;

    /// <summary>Order in which the enabled filters run.</summary>
    public IReadOnlyList<NoteFilter> Order { get; init; } = [NoteFilter.F1, NoteFilter.F4, NoteFilter.F2, NoteFilter.F3, NoteFilter.F5];

    public bool IsEnabled(NoteFilter f) => f switch
    {
        NoteFilter.F1 => F1, NoteFilter.F2 => F2, NoteFilter.F3 => F3, NoteFilter.F4 => F4, NoteFilter.F5 => F5, _ => false,
    };

    public bool AnyEnabled => F1 || F2 || F3 || F4 || F5;

    /// <summary>Every filter on (with the current parameters).</summary>
    public NoteFilterOptions AllOn() => this with { F1 = true, F2 = true, F3 = true, F4 = true, F5 = true };

    public NoteFilterOptions With(NoteFilter f, bool on) => f switch
    {
        NoteFilter.F1 => this with { F1 = on }, NoteFilter.F2 => this with { F2 = on }, NoteFilter.F3 => this with { F3 = on },
        NoteFilter.F4 => this with { F4 = on }, _ => this with { F5 = on },
    };

    public override string ToString()
    {
        var on = Order.Where(IsEnabled).Select(f => f switch
        {
            NoteFilter.F1 => $"F1({F1Frames})",
            NoteFilter.F4 => $"F4({F4Scale:0.##})",
            NoteFilter.F2 => $"F2({F2MaxPoly},{F2Rel:0.##})",
            NoteFilter.F3 => $"F3({F3Gamma:0.##})",
            _ => $"F5({F5Weight:0.##})",
        }).ToList();
        return on.Count == 0 ? "なし" : string.Join(" ", on);
    }
}

/// <summary>What the filters did, for the debug CSV (only filled when asked for).</summary>
public sealed class NoteFilterTrace
{
    /// <summary>The note matrix before the first filter and after each enabled one, in order (name, frames × 88).</summary>
    public List<(string Step, double[] Matrix)> Steps { get; } = [];

    /// <summary>Normalised entropy per frame (F3 only; null otherwise).</summary>
    public double[]? Entropy { get; set; }

    /// <summary>Strummed beat per unit (F5 only; null otherwise).</summary>
    public bool[]? Strummed { get; set; }
}

/// <summary>
/// Filters on the note matrix (frames × 88, after floor, pitch range and attack suppression), before folding to 12 tones.
/// Every filter keeps values continuous and never raises one.
/// </summary>
public static class NoteFilters
{
    private const int Bins = BasicPitchConstants.NoteBins;

    /// <param name="m">Note matrix, changed in place.</param>
    /// <param name="activations">Model output (onsets for F5).</param>
    /// <param name="units">Beat units (for F5).</param>
    public static void Apply(double[] m, NoteActivations activations, IReadOnlyList<(double Start, double End)> units,
        NoteFilterOptions o, NoteFilterTrace? trace = null)
    {
        ArgumentNullException.ThrowIfNull(m);
        ArgumentNullException.ThrowIfNull(o);
        int frames = m.Length / Bins;
        trace?.Steps.Add(("before", (double[])m.Clone()));
        foreach (var f in o.Order.Distinct())
        {
            if (!o.IsEnabled(f)) continue;
            switch (f)
            {
                case NoteFilter.F1: MedianOverTime(m, frames, o.F1Frames); break;
                case NoteFilter.F4: SubtractOvertones(m, frames, o); break;
                case NoteFilter.F2: LimitPolyphony(m, frames, o.F2MaxPoly, o.F2Rel); break;
                case NoteFilter.F3:
                    var ent = WeightByEntropy(m, frames, o.F3Gamma);
                    if (trace is not null) trace.Entropy = ent;
                    break;
                case NoteFilter.F5:
                    var strummed = WeakenRinging(m, frames, activations, units, o);
                    if (trace is not null) trace.Strummed = strummed;
                    break;
            }
            trace?.Steps.Add((f.ToString(), (double[])m.Clone()));
        }
    }

    /// <summary>F1: centred median of <paramref name="length"/> frames per pitch (shorter at the edges).</summary>
    public static void MedianOverTime(double[] m, int frames, int length)
    {
        int half = Math.Max(0, length / 2);
        if (half == 0 || frames == 0) return;
        var column = new double[frames];
        var window = new double[2 * half + 1];
        for (int b = 0; b < Bins; b++)
        {
            bool any = false;
            for (int t = 0; t < frames; t++) { column[t] = m[t * Bins + b]; any |= column[t] != 0; }
            if (!any) continue;
            for (int t = 0; t < frames; t++)
            {
                int a = Math.Max(0, t - half), e = Math.Min(frames - 1, t + half), n = e - a + 1;
                Array.Copy(column, a, window, 0, n);
                Array.Sort(window, 0, n);
                m[t * Bins + b] = n % 2 == 1 ? window[n / 2] : (window[n / 2 - 1] + window[n / 2]) / 2;
            }
        }
    }

    /// <summary>F4: each pitch minus Σ (value of the pitch h semitones below, before subtracting) × weight × scale, at least 0.</summary>
    public static void SubtractOvertones(double[] m, int frames, NoteFilterOptions o)
    {
        var original = new double[Bins];
        for (int t = 0; t < frames; t++)
        {
            int row = t * Bins;
            Array.Copy(m, row, original, 0, Bins);
            for (int b = 0; b < Bins; b++)
            {
                if (original[b] <= 0) continue;
                double sub = 0;
                foreach (var (h, w) in o.F4Harmonics)
                    if (b - h >= 0) sub += original[b - h] * w * o.F4Scale;
                m[row + b] = Math.Max(0, original[b] - sub);
            }
        }
    }

    /// <summary>F2: per frame only the <paramref name="maxPoly"/> strongest pitches, and none below <paramref name="rel"/> × the maximum.</summary>
    public static void LimitPolyphony(double[] m, int frames, int maxPoly, double rel)
    {
        var order = new int[Bins];
        for (int t = 0; t < frames; t++)
        {
            int row = t * Bins;
            for (int b = 0; b < Bins; b++) order[b] = b;
            Array.Sort(order, (x, y) => m[row + y].CompareTo(m[row + x]) is var c && c != 0 ? c : x.CompareTo(y));
            double max = m[row + order[0]];
            if (max <= 0) continue;
            for (int k = 0; k < Bins; k++)
            {
                int b = order[k];
                if (k >= maxPoly || m[row + b] < rel * max) m[row + b] = 0;
            }
        }
    }

    /// <summary>F3: frame × (1 − H/ln 88)^γ, H = entropy of the frame's values scaled to sum 1. Returns the normalised entropies.</summary>
    public static double[] WeightByEntropy(double[] m, int frames, double gamma)
    {
        var entropy = new double[frames];
        double norm = Math.Log(Bins);
        for (int t = 0; t < frames; t++)
        {
            int row = t * Bins;
            double sum = 0;
            for (int b = 0; b < Bins; b++) sum += m[row + b];
            if (sum <= 0) { entropy[t] = 1; continue; }
            double h = 0;
            for (int b = 0; b < Bins; b++)
            {
                double p = m[row + b] / sum;
                if (p > 0) h -= p * Math.Log(p);
            }
            double ent = Math.Clamp(h / norm, 0, 1);
            entropy[t] = ent;
            double w = Math.Pow(1 - ent, gamma);
            for (int b = 0; b < Bins; b++) m[row + b] *= w;
        }
        return entropy;
    }

    /// <summary>
    /// F5: a unit with at least <see cref="NoteFilterOptions.F5MinOnsets"/> pitches whose onset exceeds the threshold is strummed;
    /// there, pitches whose onset never exceeds it in the unit × <see cref="NoteFilterOptions.F5Weight"/>. Returns the strummed flags.
    /// </summary>
    public static bool[] WeakenRinging(double[] m, int frames, NoteActivations activations, IReadOnlyList<(double Start, double End)> units,
        NoteFilterOptions o)
    {
        var strummed = new bool[units.Count];
        var struck = new bool[Bins];
        int f0 = 0;
        for (int u = 0; u < units.Count; u++)
        {
            var (start, end) = units[u];
            while (f0 < frames && BasicPitchConstants.FrameToSeconds(f0) < start) f0++;
            int f1 = f0;
            while (f1 < frames && BasicPitchConstants.FrameToSeconds(f1) < end) f1++;
            Array.Clear(struck);
            for (int t = f0; t < f1 && t < activations.FrameCount; t++)
                for (int b = 0; b < Bins; b++)
                    if (activations.Onsets[t * Bins + b] > o.F5OnsetThreshold) struck[b] = true;
            int count = struck.Count(s => s);
            if (count < o.F5MinOnsets) continue;
            strummed[u] = true;
            for (int t = f0; t < f1; t++)
                for (int b = 0; b < Bins; b++)
                    if (!struck[b]) m[t * Bins + b] *= o.F5Weight;
        }
        return strummed;
    }

    /// <summary>Median over the frames of each unit, per pitch (88 values per unit): the notes the beat holds.</summary>
    public static double[][] MedianPerUnit(double[] m, IReadOnlyList<(double Start, double End)> units)
    {
        int frames = m.Length / Bins;
        var result = new double[units.Count][];
        var values = new List<double>();
        int f0 = 0;
        for (int u = 0; u < units.Count; u++)
        {
            var (start, end) = units[u];
            while (f0 < frames && BasicPitchConstants.FrameToSeconds(f0) < start) f0++;
            int f1 = f0;
            while (f1 < frames && BasicPitchConstants.FrameToSeconds(f1) < end) f1++;
            var row = new double[Bins];
            for (int b = 0; b < Bins; b++)
            {
                values.Clear();
                for (int t = f0; t < f1; t++) values.Add(m[t * Bins + b]);
                row[b] = BeatAggregator.Median(values);
            }
            result[u] = row;
        }
        return result;
    }
}
