using ChordDetection.Core.Models;
using ChordDetection.Core.Signal;

namespace ChordDetection.Core.Beats;

/// <summary>One unit (beat, half beat or bar) after aggregation.</summary>
/// <param name="Chroma">12 strengths summing to 1 (all 0 when nothing sounded).</param>
/// <param name="Bass">12 strengths of the bass range summing to 1 (all 0 when none).</param>
public sealed record BeatFeature(double Start, double End, double[] Chroma, double[] Bass, bool IsSilent, bool IsBrushing)
{
    /// <summary>Median strength of the low range (D1, <see cref="BeatChordOptions.BassGateFrom"/>–<see cref="BeatChordOptions.BassGateTo"/>); NaN = unknown.</summary>
    public double LowEnergy { get; init; } = double.NaN;

    /// <summary>Median strength of all pitches (D1); NaN = unknown.</summary>
    public double TotalEnergy { get; init; } = double.NaN;

    /// <summary>Share of the beat's energy in the low range; NaN when unknown.</summary>
    public double LowShare => TotalEnergy > 0 ? LowEnergy / TotalEnergy : double.NaN;

    /// <summary>Mean weight of the beat's frames (<see cref="BeatAggregator.AggregateWeighted"/>); 1 when they were not weighted.</summary>
    public double FrameWeight { get; init; } = 1;
}

/// <summary>
/// Stage C: per unit, the median of every pitch class over its frames (a single loud noisy frame cannot pull it),
/// leaving out the frames right after strong onsets (the attack noise of each strum).
/// </summary>
public static class BeatAggregator
{
    private const int Sr = BasicPitchConstants.SampleRate;

    /// <param name="audio">Preprocessed audio for the silence and brush-stroke tests; empty = judged from the chroma only.</param>
    /// <param name="activations">Model output for the brush-stroke test; may be null.</param>
    /// <param name="strokes">Brush-stroke detector; null = no brush-stroke marks.</param>
    public static List<BeatFeature> Aggregate(ChromaFrames frames, IReadOnlyList<(double Start, double End)> units,
        OnsetEnvelope? onsets, float[] audio, NoteActivations? activations, StrokeQuality? strokes, BeatChordOptions o) =>
        // Brush strokes are judged at every clear onset (a noisy brush stroke has more spectral flux than a strum, so the
        // strongest onsets alone would miss the strums) and last until the next onset of any strength.
        Aggregate(frames, units, onsets, audio, BrushStrokes(onsets, audio, activations, strokes, units.Count > 0 ? units[^1].End : 0, o), o);

    /// <summary>Same as the other overload with the brush strokes already found (<see cref="BrushStrokes"/>).</summary>
    public static List<BeatFeature> Aggregate(ChromaFrames frames, IReadOnlyList<(double Start, double End)> units,
        OnsetEnvelope? onsets, float[] audio, List<(double Start, double End)> brushes, BeatChordOptions o) =>
        AggregateWeighted(frames, units, onsets, audio, brushes, null, o);

    /// <summary>Same with every frame counting <paramref name="frameWeights"/> times in the medians; null = all the same.</summary>
    public static List<BeatFeature> AggregateWeighted(ChromaFrames frames, IReadOnlyList<(double Start, double End)> units,
        OnsetEnvelope? onsets, float[] audio, List<(double Start, double End)> brushes, double[]? frameWeights, BeatChordOptions o)
    {
        if (frameWeights is not null && frameWeights.Length != frames.Count)
            throw new ArgumentException("One weight per frame is needed.", nameof(frameWeights));
        var strong = onsets?.Peaks(o.StrongOnsetQuantile) ?? [];
        // Frames after strong onsets are skipped with AttackMode.Skip, and for the Cqt chroma (no onset probabilities to multiply by).
        double skip = o.Attack == AttackMode.Skip || o.Chroma == ChromaSource.Cqt ? o.OnsetSkipSeconds : 0;

        var result = new List<BeatFeature>(units.Count);
        int f0 = 0;
        var chromaValues = new List<double>[12];
        var bassValues = new List<double>[12];
        for (int pc = 0; pc < 12; pc++) { chromaValues[pc] = []; bassValues[pc] = []; }
        int onsetIndex = 0;

        foreach (var (start, end) in units)
        {
            while (f0 < frames.Count && frames.Times[f0] < start) f0++;
            for (int pc = 0; pc < 12; pc++) { chromaValues[pc].Clear(); bassValues[pc].Clear(); }

            // Frames of the unit, without those just after a strong onset (all of them if nothing else is left).
            var inUnit = new List<int>();
            for (int f = f0; f < frames.Count && frames.Times[f] < end; f++) inUnit.Add(f);
            while (onsetIndex < strong.Count && strong[onsetIndex] < start - skip) onsetIndex++;
            // Frames during brush strokes are left out too, so a bar with two strums and two brush strokes is judged from the strums.
            var kept = inUnit.Where(f => !AfterOnset(strong, onsetIndex, frames.Times[f], skip) && !Inside(brushes, frames.Times[f])).ToList();
            if (kept.Count == 0) kept = inUnit.Where(f => !AfterOnset(strong, onsetIndex, frames.Times[f], skip)).ToList();
            if (kept.Count == 0) kept = inUnit;

            foreach (int f in kept)
                for (int pc = 0; pc < 12; pc++)
                {
                    chromaValues[pc].Add(frames.Chroma[f * 12 + pc]);
                    bassValues[pc].Add(frames.Bass[f * 12 + pc]);
                }
            double Middle(List<double> v) => frameWeights is null ? Median(v) : WeightedMedian([.. v.Select((x, i) => (x, frameWeights[kept[i]]))]);
            var chroma = Normalise(chromaValues.Select(Middle).ToArray(), out double rawSum);
            var bass = Normalise(bassValues.Select(Middle).ToArray(), out _);
            double lowEnergy = double.NaN, totalEnergy = double.NaN;
            if (frames.LowEnergy is { } le && frames.TotalEnergy is { } te)
            {
                lowEnergy = Middle([.. kept.Select(f => le[f])]);
                totalEnergy = Middle([.. kept.Select(f => te[f])]);
            }

            // A unit taken up by brush strokes is marked as such (the context decides it); otherwise it is silent when quiet,
            // or when little energy is left once the floor, the attacks and the brush strokes are taken out.
            double brushed = brushes.Sum(b => Math.Max(0, Math.Min(b.End, end) - Math.Max(b.Start, start)));
            bool brushing = end > start && brushed / (end - start) > o.BrushingMajority;
            bool silent = !brushing && ((audio.Length > 0 && DbOutside(audio, start, end, brushes) < o.SilenceDb) || rawSum < o.SilentEnergy);
            result.Add(new BeatFeature(start, end, chroma, bass, silent, brushing)
            {
                LowEnergy = lowEnergy, TotalEnergy = totalEnergy,
                FrameWeight = frameWeights is null || kept.Count == 0 ? 1 : kept.Average(f => frameWeights[f]),
            });
        }
        return result;
    }

    private static bool Inside(List<(double Start, double End)> spans, double t) => spans.Any(s => s.Start <= t && t < s.End);

    private static bool AfterOnset(List<double> onsets, int from, double t, double skip)
    {
        if (skip <= 0) return false;
        for (int i = from; i < onsets.Count && onsets[i] <= t; i++)
            if (t - onsets[i] < skip) return true;
        return false;
    }

    /// <summary>
    /// Time spans taken up by brush strokes: from each clear onset judged as one to the next onset
    /// (at least 0.1 s later, at most <see cref="BeatChordOptions.MaxBrushSeconds"/>).
    /// </summary>
    public static List<(double Start, double End)> BrushStrokes(OnsetEnvelope? onsets, float[] audio, NoteActivations? activations,
        StrokeQuality? strokes, double end, BeatChordOptions o) =>
        onsets is null ? [] : BrushSpans(onsets.Peaks(o.BrushOnsetQuantile), onsets.Peaks(0.5), audio, activations, strokes, end, o);

    private static List<(double Start, double End)> BrushSpans(List<double> measured, List<double> all, float[] audio,
        NoteActivations? activations, StrokeQuality? strokes, double end, BeatChordOptions o)
    {
        var spans = new List<(double, double)>();
        if (strokes is null || (audio.Length == 0 && activations is null)) return spans;
        foreach (double t in measured)
        {
            double next = all.FirstOrDefault(x => x > t + 0.1, end);
            next = Math.Min(Math.Min(next, end), t + o.MaxBrushSeconds);
            if (next > t && strokes.Measure(t, next, audio, 0, activations).IsBrushing) spans.Add((t, next));
        }
        return spans;
    }

    public static double Median(List<double> values)
    {
        if (values.Count == 0) return 0;
        values.Sort();
        int m = values.Count / 2;
        return values.Count % 2 == 1 ? values[m] : (values[m - 1] + values[m]) / 2;
    }

    /// <summary>The median of values with weights; equal weights (also all 0) give <see cref="Median"/>.</summary>
    public static double WeightedMedian(List<(double Value, double Weight)> x)
    {
        if (x.Count == 0) return 0;
        double total = x.Sum(p => p.Weight);
        if (total <= 0) return Median([.. x.Select(p => p.Value)]);
        x.Sort((p, q) => p.Value.CompareTo(q.Value));
        double sum = 0, half = total / 2;
        for (int i = 0; i < x.Count; i++)
        {
            sum += x[i].Weight;
            if (Math.Abs(sum - half) <= 1e-9 * total && i + 1 < x.Count)
                return (x[i].Value + x.Skip(i + 1).First(p => p.Weight > 0).Value) / 2;
            if (sum > half) return x[i].Value;
        }
        return x[^1].Value;
    }

    private static double[] Normalise(double[] v, out double sum)
    {
        sum = v.Sum();
        if (sum <= 0) return new double[12];
        double s = sum;
        return [.. v.Select(x => x / s)];
    }

    /// <summary>Level of the unit without its brush strokes (the pitch model hears faint notes even in silence, so the level decides).</summary>
    private static double DbOutside(float[] audio, double start, double end, List<(double Start, double End)> brushes)
    {
        int a = Math.Clamp((int)(start * Sr), 0, audio.Length), b = Math.Clamp((int)(end * Sr), 0, audio.Length);
        double sum = 0;
        int count = 0;
        int k = 0;
        var inUnit = brushes.Where(x => x.End > start && x.Start < end).OrderBy(x => x.Start).ToList();
        for (int i = a; i < b; i++)
        {
            double t = (double)i / Sr;
            while (k < inUnit.Count && inUnit[k].End <= t) k++;
            if (k < inUnit.Count && inUnit[k].Start <= t) continue;
            sum += audio[i] * audio[i];
            count++;
        }
        if (count == 0) return Db(audio, start, end);
        double r = Math.Sqrt(sum / count);
        return r > 0 ? 20 * Math.Log10(r) : -120;
    }

    private static double Db(float[] audio, double start, double end)
    {
        int a = Math.Clamp((int)(start * Sr), 0, audio.Length), b = Math.Clamp((int)(end * Sr), 0, audio.Length);
        if (b <= a) return -120;
        double r = StrokeQuality.Rms(audio.AsSpan(a, b - a));
        return r > 0 ? 20 * Math.Log10(r) : -120;
    }
}
