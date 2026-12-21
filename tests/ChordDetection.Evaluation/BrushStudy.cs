using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Evaluation;
using ChordDetection.Core.Models;
using ChordDetection.Core.Signal;
using ChordDetection.Evaluation.Suite;
using ChordDetection.Infrastructure.Audio;
using ChordDetection.Infrastructure.BasicPitch;

/// <summary>
/// Fast playing with brush strokes: what could be gained, and the two candidates, measured without touching the app's code.
///   --brush-study synth          the mechanism only: how often brush strokes are missed / chord strokes left out per stroke interval
///                                (plucked strings + <see cref="Noisy.AddBrush"/>); never used to accept a candidate
///   --brush-study gs [--limit N] GuitarSet: approximate brush strokes from the annotation, the ceiling with them in
///                                <see cref="BeatContext.Brushes"/>, H2 and the flatness weighting in one table, F1–F5 per stroke interval
///   --brush-study dump --take NAME   curves of one take for looking at the approximation by eye (CSV)
/// Results in eval_results/brush/&lt;mode&gt;_NNN.
/// </summary>
public static partial class GuitarSetEval
{
    private const string BrushOut = "eval_results/brush";

    public static int RunBrushStudy(string[] args, DetectionSensitivity sensitivity) => ArgOf(args, "--brush-study") switch
    {
        "synth" => BrushSynth(sensitivity),
        "gs" => BrushGuitarSet(args, sensitivity),
        "dump" => BrushDump(args, sensitivity),
        _ => throw new ArgumentException("--brush-study synth | gs | dump"),
    };

    // ------------------------------------------------------------------ approximate brush strokes of GuitarSet

    /// <param name="Threshold">Lowest onset probability of the pitch model that counts as a stroke.</param>
    /// <param name="MaxSounding">Largest share of the span in which an annotated note may sound.</param>
    /// <param name="Audible">The stroke must also be heard in the audio (<see cref="AudibleStart"/>): the pitch model gives
    /// onset probabilities of 0.1–0.2 in silence too, so without this most spans are silence or decaying notes.</param>
    private sealed record BrushRule(string Name, double Threshold, double MaxSounding, bool Audible = true);

    /// <summary>A stroke rises by at least this much…</summary>
    private const double MinRiseDb = 6;
    /// <summary>…and is at most this much quieter than the take's median annotated stroke.</summary>
    private const double MaxBelowNotesDb = 30;

    private static readonly BrushRule MainRule = new("近似", 0.15, 0.2);
    private static readonly BrushRule[] OtherRules =
    [
        new("近似・しきい値0.10", 0.10, 0.2), new("近似・しきい値0.30", 0.30, 0.2), new("近似・残響を許す", 0.15, 1.0),
        new("近似・音の条件なし（最初の版、無効）", 0.15, 0.2, Audible: false),
    ];

    /// <summary>Strokes the pitch model hears: local maxima of the highest onset probability (guitar range), 60 ms apart at least.</summary>
    private static List<(double Time, double Strength)> ModelStrokes(NoteActivations a, double threshold)
    {
        int n = a.FrameCount;
        var s = ModelOnsetCurve(a);
        var peaks = new List<(double Time, double Strength)>();
        for (int t = 1; t + 1 < n; t++)
            if (s[t] >= threshold && s[t] >= s[t - 1] && s[t] > s[t + 1]) peaks.Add((BasicPitchConstants.FrameToSeconds(t), s[t]));
        var kept = new List<(double Time, double Strength)>();
        foreach (var p in peaks.OrderByDescending(p => p.Strength))
            if (kept.All(k => Math.Abs(k.Time - p.Time) >= 0.06)) kept.Add(p);
        return [.. kept.OrderBy(k => k.Time)];
    }

    private static double[] ModelOnsetCurve(NoteActivations a)
    {
        const int bins = BasicPitchConstants.NoteBins;
        var s = new double[a.FrameCount];
        for (int t = 0; t < s.Length; t++)
            for (int b = 40 - BasicPitchConstants.MidiOffset; b <= 88 - BasicPitchConstants.MidiOffset; b++) s[t] = Math.Max(s[t], a.Onsets[t * bins + b]);
        return s;
    }

    /// <summary>Annotated strokes: note starts, joined while the next one follows within 50 ms.</summary>
    private static List<(double Start, double Last, int Notes)> AnnotatedStrokes(IReadOnlyList<PlayedNote> notes)
    {
        var r = new List<(double Start, double Last, int Notes)>();
        foreach (var n in notes)
            if (r.Count > 0 && n.StartSeconds - r[^1].Last <= 0.05) r[^1] = (r[^1].Start, n.StartSeconds, r[^1].Notes + 1);
            else r.Add((n.StartSeconds, n.StartSeconds, 1));
        return r;
    }

    private const int LevelHop = BasicPitchConstants.SampleRate / 200;
    /// <summary>Not exactly 200: the hop is a whole number of samples.</summary>
    private const double LevelsPerSecond = (double)BasicPitchConstants.SampleRate / LevelHop;

    /// <summary>Level (dB) of 10 ms of audio every 5 ms.</summary>
    private static double[] Levels(float[] x)
    {
        const int hop = LevelHop;
        var r = new double[Math.Max(0, x.Length / hop - 1)];
        for (int i = 0; i < r.Length; i++) r[i] = 20 * Math.Log10(StrokeQuality.Rms(x.AsSpan(i * hop, 2 * hop)) + 1e-9);
        return r;
    }

    /// <summary>The loudest 10 ms from 40 ms before to 60 ms after <paramref name="t"/> and the quietest up to 50 ms before it.</summary>
    private static (double Peak, double Rise, double Start) RiseAt(double[] levels, double t)
    {
        int a = Math.Clamp((int)((t - 0.04) * LevelsPerSecond), 0, levels.Length - 1), b = Math.Clamp((int)((t + 0.06) * LevelsPerSecond), a, levels.Length - 1);
        int top = Enumerable.Range(a, b - a + 1).MaxBy(i => levels[i]);
        int low = Enumerable.Range(Math.Max(0, top - 10), top - Math.Max(0, top - 10) + 1).MinBy(i => levels[i]);
        // The rise starts at the last window that is still within 3 dB of the quietest one.
        int start = low;
        for (int i = low; i <= top; i++) if (levels[i] <= levels[low] + 3) start = i;
        return (levels[top], levels[top] - levels[low], (start + 1) / LevelsPerSecond);
    }

    /// <summary>
    /// "A stroke is heard, but the annotation has no note": every stroke of the pitch model without an annotated note start from
    /// 80 ms before to 80 ms after it, lasting to the next stroke of either kind (at most maxSeconds), kept when annotated notes
    /// sound in at most <see cref="BrushRule.MaxSounding"/> of it.
    /// </summary>
    private static List<(double Start, double End)> ApproximateBrushes(NoteActivations a, IReadOnlyList<PlayedNote> notes, BrushRule rule,
        float[] audio, double end, double maxSeconds)
    {
        var heard = ModelStrokes(a, rule.Threshold).Select(p => p.Time).ToList();
        var starts = notes.Select(n => n.StartSeconds).ToList();
        var unmatched = heard.Where(t => !starts.Any(s => Math.Abs(s - t) <= 0.08)).ToList();
        if (rule.Audible && starts.Count > 0)
        {
            var levels = Levels(audio);
            double usual = BeatAggregator.Median([.. AnnotatedStrokes(notes).Select(s => RiseAt(levels, s.Start).Peak)]);
            unmatched = [.. unmatched.Select(t => RiseAt(levels, t)).Where(x => x.Rise >= MinRiseDb && x.Peak >= usual - MaxBelowNotesDb)
                .Select(x => x.Start).Where(t => !starts.Any(s => Math.Abs(s - t) <= 0.05)).Distinct().Order()];
        }
        var all = AnnotatedStrokes(notes).Select(s => s.Start).Concat(unmatched).Order().ToList();
        var spans = new List<(double Start, double End)>();
        foreach (double t in unmatched)
        {
            double next = Math.Min(Math.Min(all.FirstOrDefault(x => x > t + 1e-6, end), end), t + maxSeconds);
            if (next - t < 0.03) continue;
            if (Covered(notes.Select(n => (n.StartSeconds, n.EndSeconds)), t, next) <= rule.MaxSounding + 1e-9) spans.Add((t, next));
        }
        return spans;
    }

    /// <summary>Share of [a, b) covered by the union of <paramref name="spans"/>.</summary>
    private static double Covered(IEnumerable<(double Start, double End)> spans, double a, double b)
    {
        double sum = 0, at = a;
        foreach (var (s, e) in spans.Where(x => x.End > a && x.Start < b).OrderBy(x => x.Start))
        {
            double from = Math.Max(at, s), to = Math.Min(b, e);
            if (to > from) { sum += to - from; at = to; }
        }
        return b > a ? sum / (b - a) : 0;
    }

    // ------------------------------------------------------------------ H2: the measured time follows the stroke interval

    /// <param name="MinGap">A following onset counts from this long after the stroke (the app: 0.1 s).</param>
    /// <param name="Quantile">Onsets that end a stroke (the app: 0.5).</param>
    private sealed record H2Point(double MinGap, double Quantile)
    {
        public string Name => string.Create(CultureInfo.InvariantCulture, $"H2 gap={MinGap} q={Quantile}");
    }

    /// <summary>The time the app's test looks at: a peak in the first 0.10 s and its level 0.08 s later.</summary>
    private const double FullLook = 0.18;

    /// <summary>
    /// The app's brush strokes (<see cref="BeatAggregator.BrushStrokes"/>) with the measured time shortened to the stroke interval:
    /// attack, decay time and decay limits × (interval ÷ 0.18 s), the harmonicity window moved forward, no sample after the next stroke.
    /// With <paramref name="adapt"/> false and the app's gap / quantile the result equals the app's (checked on every take).
    /// </summary>
    private static List<(double Start, double End)> IntervalBrushes(OnsetEnvelope onsets, float[] audio, NoteActivations a, StrokeQualityOptions so,
        double end, BeatChordOptions o, H2Point h, bool adapt)
    {
        var spans = new List<(double Start, double End)>();
        var all = onsets.Peaks(h.Quantile);
        var full = new StrokeQuality(so);
        foreach (double t in onsets.Peaks(o.BrushOnsetQuantile))
        {
            double next = Math.Min(Math.Min(all.FirstOrDefault(x => x > t + h.MinGap, end), end), t + o.MaxBrushSeconds);
            if (next <= t) continue;
            double k = adapt ? Math.Min(1, (next - t) / FullLook) : 1;
            if (k >= 1 - 1e-9)
            {
                if (full.Measure(t, next, audio, 0, a).IsBrushing) spans.Add((t, next));
                continue;
            }
            var s = so with
            {
                AttackSeconds = so.AttackSeconds * k, DecayAfterSeconds = so.DecayAfterSeconds * k,
                DecayCleanDb = so.DecayCleanDb * k, DecayNoisyDb = so.DecayNoisyDb * k,
            };
            const int sr = BasicPitchConstants.SampleRate;
            int from = (int)Math.Round(t * sr), to = Math.Min(audio.Length, (int)Math.Round(next * sr));
            double decay = double.NaN, flat = double.NaN, harm = double.NaN;
            if (from < to)
            {
                var x = audio.AsSpan(from, to - from);
                int before = Math.Min(from, sr / 50);
                decay = StrokeQuality.DecayDb(x, s.AttackSeconds, s.DecayAfterSeconds, before > 0 ? StrokeQuality.Rms(audio.AsSpan(from - before, before)) : 0);
                flat = new StrokeQuality(s).Flatness(x, s.AttackSeconds);
                // The window needs 62.5 ms and normally starts 40 ms after the stroke: start it earlier when the next stroke is near.
                double lead = Math.Min(0.04, next - t - 0.0635);
                int shift = from + (int)((lead - 0.04) * sr);
                if (lead >= 0.005 && shift >= 0) harm = StrokeQuality.Harmonicity(audio.AsSpan(shift, to - shift));
            }
            var m = new StrokeQuality(s).Measure(t, next, [], 0, a); // without audio: the model's two features only
            double votes = StrokeQuality.Noise(decay, s.DecayCleanDb, s.DecayNoisyDb) + StrokeQuality.Noise(flat, s.FlatnessClean, s.FlatnessNoisy)
                + StrokeQuality.Noise(harm, s.HarmonicityClean, s.HarmonicityNoisy) + m.Votes;
            double reliability = next - t < s.MinSegmentSeconds ? 0 : Math.Clamp(s.VotesForNoise - votes, 0, 1);
            if (reliability < 0.5) spans.Add((t, next));
        }
        return spans;
    }

    // ------------------------------------------------------------------ flat frames count less

    /// <param name="Raw">Flatness of the folded probabilities before the floor (true) or of the frame chroma after it (false).</param>
    /// <param name="Scale">True: the frame's values × weight, then the plain median (as F3); false: the weighted median.</param>
    private sealed record FlatPoint(bool Raw, double Gamma, bool Scale)
    {
        public string Name => string.Create(CultureInfo.InvariantCulture, $"平たさ {(Raw ? "floor前" : "floor後")} γ={Gamma} {(Scale ? "値に掛ける" : "重み付き中央値")}");
    }

    /// <summary>Geometric ÷ arithmetic mean of 12 strengths per frame (0 = one clear pitch class, 1 = all equal); silent frames 1.</summary>
    private static double[] ChromaFlatness(NoteActivations a, ChromaFrames floored, BeatChordOptions o, bool raw)
    {
        double[] c = raw ? FrameChroma.FromActivations(a, o with { Floor = 0, AttackSuppression = 0 }).Chroma : floored.Chroma;
        var r = new double[c.Length / 12];
        for (int t = 0; t < r.Length; t++)
        {
            double sum = 0, log = 0;
            for (int pc = 0; pc < 12; pc++) sum += c[t * 12 + pc];
            if (sum <= 0) { r[t] = 1; continue; }
            // After the floor most pitch classes are 0, which would make every frame 0: 1 % of the sum is added to each.
            double add = raw ? 0 : 0.01 * sum, mean = sum / 12 + add;
            for (int pc = 0; pc < 12; pc++) log += Math.Log(Math.Max(1e-12, c[t * 12 + pc] + add));
            r[t] = Math.Clamp(Math.Exp(log / 12) / mean, 0, 1);
        }
        return r;
    }

    /// <summary>The app's features with the chroma and bass of every unit taken again with the frames weighted by (1 − flatness)^γ.</summary>
    private static List<BeatFeature> FlatWeighted(ChromaFrames frames, double[] flatness, BeatContext ctx, float[] audio, BeatChordOptions o, FlatPoint p)
    {
        double[] w = [.. flatness.Select(f => Math.Pow(1 - f, p.Gamma))];
        var plain = BeatAggregator.Aggregate(frames, ctx.Units, ctx.Onsets, audio, ctx.Brushes, o);
        ChromaFrames used = frames;
        if (p.Scale)
        {
            double top = Math.Max(1e-12, w.DefaultIfEmpty(1).Max());
            used = frames with
            {
                Chroma = [.. frames.Chroma.Select((v, i) => v * w[i / 12] / top)],
                Bass = [.. frames.Bass.Select((v, i) => v * w[i / 12] / top)],
            };
        }
        var result = new List<BeatFeature>(plain.Count);
        int f0 = 0;
        foreach (var f in plain)
        {
            while (f0 < frames.Count && frames.Times[f0] < f.Start) f0++;
            var (_, kept, _) = KeptFrames(frames, f0, f.Start, f.End, ctx.Brushes);
            double[] Take(double[] m)
            {
                var v = Enumerable.Range(0, 12).Select(pc => BeatAggregator.WeightedMedian([.. kept.Select(t => (m[t * 12 + pc], p.Scale ? 1 : w[t]))])).ToArray();
                double s = v.Sum();
                return s > 0 ? [.. v.Select(x => x / s)] : new double[12];
            }
            result.Add(f with { Chroma = Take(used.Chroma), Bass = Take(used.Bass) });
        }
        return result;
    }

    /// <summary>The frames a unit is judged from (as <see cref="BeatAggregator"/> with AttackMode.Multiply), and whether it fell back to all.</summary>
    private static (int InUnit, List<int> Kept, bool Fallback) KeptFrames(ChromaFrames frames, int from, double start, double end,
        List<(double Start, double End)> brushes)
    {
        var inUnit = new List<int>();
        for (int t = from; t < frames.Count && frames.Times[t] < end; t++) if (frames.Times[t] >= start) inUnit.Add(t);
        var kept = inUnit.Where(t => !brushes.Any(b => b.Start <= frames.Times[t] && frames.Times[t] < b.End)).ToList();
        return kept.Count > 0 || inUnit.Count == 0 ? (inUnit.Count, kept, false) : (inUnit.Count, inUnit, true);
    }

    /// <summary>Features → probabilities → kept scores → Viterbi, as <see cref="BeatChordPipeline.Score"/> and Decode do.</summary>
    private static ChordAnalysis DecideFeatures(BeatChordPipeline pipe, BeatChordScorer scorer, BeatContext ctx, List<BeatFeature> features, double duration)
    {
        var o = pipe.Options;
        var penalty = o.UseKeyPrior ? KeyPrior.Penalties(features, scorer, o.KeyPriorLambda) : null;
        return pipe.Decode(new BeatScores(o, ctx, features, [.. features.Select(f => scorer.Probabilities(f, penalty))], null, [], duration));
    }

    // ------------------------------------------------------------------ stroke intervals

    private static readonly double[] IntervalEdges = [0.10, 0.14, 0.18, 0.25, 0.40];

    private static string IntervalName(int bin) => bin < 0 ? "打弦なし・1回だけ"
        : bin == 0 ? "< 0.10秒" : bin == IntervalEdges.Length ? $"≥ {Inv(IntervalEdges[^1])}秒" : $"{Inv(IntervalEdges[bin - 1])}〜{Inv(IntervalEdges[bin])}秒";

    private static int IntervalBin(double seconds)
    {
        if (double.IsNaN(seconds)) return -1;
        int b = 0;
        while (b < IntervalEdges.Length && seconds >= IntervalEdges[b]) b++;
        return b;
    }

    /// <summary>The median distance between neighbouring strokes whose gap overlaps [start, end); NaN without any.</summary>
    private static double StrokeInterval(List<double> strokes, double start, double end)
    {
        var gaps = new List<double>();
        for (int i = 0; i + 1 < strokes.Count && strokes[i] < end; i++)
            if (strokes[i + 1] > start && strokes[i + 1] - strokes[i] <= 2) gaps.Add(strokes[i + 1] - strokes[i]);
        return gaps.Count == 0 ? double.NaN : BeatAggregator.Median(gaps);
    }

    /// <summary>Scored and right seconds of every unit for a chord sequence (major / minor, unknown reference spans left out).</summary>
    private static (double Scored, double Right)[] UnitScores(IReadOnlyList<RefSpan> refs, ChordAnalysis a, List<(double Start, double End)> units)
    {
        var r = new (double Scored, double Right)[units.Count];
        var chords = a.Chords;
        int c = 0;
        for (int u = 0; u < units.Count; u++)
        {
            double mid = (units[u].Start + units[u].End) / 2;
            while (c + 1 < chords.Count && chords[c].EndSeconds <= mid) c++;
            string label = chords.Count == 0 ? MajMinLabels.NoChord : MajMinLabels.FromChord(chords[c].Chord);
            foreach (var s in refs)
            {
                double o = Math.Min(s.End, units[u].End) - Math.Max(s.Start, units[u].Start);
                if (o <= 0 || s.Unknown || s.MajMin is null) continue;
                r[u].Scored += o;
                if (s.MajMin == label) r[u].Right += o;
            }
        }
        return r;
    }

    /// <summary>How brush strokes and chord strokes fared: found = at least half of the stroke's span lies in detected spans.</summary>
    private sealed class StrokeCount
    {
        public int Brush, BrushFound, Chord, ChordLeftOut;
        public void Add(bool brush, bool covered)
        {
            if (brush) { Brush++; if (covered) BrushFound++; }
            else { Chord++; if (covered) ChordLeftOut++; }
        }
        public void Add(StrokeCount o) { Brush += o.Brush; BrushFound += o.BrushFound; Chord += o.Chord; ChordLeftOut += o.ChordLeftOut; }
        public string Missed => Brush == 0 ? "—" : $"{P(1 - (double)BrushFound / Brush)}（{Brush}）";
        public string LeftOut => Chord == 0 ? "—" : $"{P((double)ChordLeftOut / Chord)}（{Chord}）";
    }

    // ------------------------------------------------------------------ synthetic strokes: the mechanism only

    private static int BrushSynth(DetectionSensitivity sensitivity)
    {
        string outDir = NextDir(BrushOut, "synth");
        var log = new StringBuilder();
        void Out(string s = "") { Console.WriteLine(s); log.AppendLine(s); }
        var o = DetectionProfiles.Beats(sensitivity);
        var so = DetectionProfiles.StrokeQuality(sensitivity);
        double[] intervals = [0.08, 0.10, 0.12, 0.14, 0.16, 0.20, 0.25, 0.35];
        int[][] shapes = [[40, 47, 52, 56, 59, 64], [45, 52, 57, 61, 64], [43, 47, 50, 55, 59, 67], [48, 52, 55, 60, 64], [50, 57, 62, 66], [45, 52, 57, 60, 64]]; // E A G C D Am
        var app = new H2Point(0.1, 0.5);
        var rules = new List<(string Name, H2Point P, bool Adapt)> { ("今の判定", app, false) };
        foreach (var h in H2Grid) rules.Add((h.Name, h, true));
        var counts = rules.ToDictionary(r => r.Name, _ => intervals.Select(_ => new StrokeCount()).ToArray());
        using var model = new BasicPitchModel();
        for (int i = 0; i < intervals.Length; i++)
            foreach (string pattern in new[] { "CB", "CCB" })
                for (int s = 0; s < shapes.Length; s++)
                {
                    var (x, strokes) = StrokeTake(shapes[s], pattern, intervals[i], 24, seed: 100 * i + s);
                    var mono = new AudioPreprocessor().Process(new AudioData(x, BasicPitchConstants.SampleRate, 1));
                    var act = model.Predict(mono);
                    var env = OnsetEnvelope.FromAudio(mono);
                    double end = (double)mono.Length / BasicPitchConstants.SampleRate;
                    foreach (var (name, p, adapt) in rules)
                    {
                        var spans = IntervalBrushes(env, mono, act, so, end, o, p, adapt);
                        foreach (var (t, brush) in strokes) counts[name][i].Add(brush, Covered(spans, t, t + intervals[i]) >= 0.5);
                    }
                }
        Out("# 合成音でのブラッシング判定（仕組みの確認だけ。採用の判定には使わない）");
        Out($"和音 {shapes.Length} 種（弦の合成音）と `Noisy.AddBrush` を同じ間隔で並べた（和音・ブラッシング、和音・和音・ブラッシング、各 24 回）。");
        Out("見落とし = ブラッシングの区間の半分以上が検出されない割合。誤除外 = 和音の区間の半分以上がブラッシングとして捨てられる割合。かっこ内は回数。");
        foreach (var (title, pick) in new (string, Func<StrokeCount, string>)[] { ("見落とし", c => c.Missed), ("誤除外", c => c.LeftOut) })
        {
            Out($"\n## {title}");
            Out("| 判定 | " + string.Join(" | ", intervals.Select(v => Inv(v) + "秒")) + " |");
            Out("|---|" + string.Concat(intervals.Select(_ => "---|")));
            foreach (var r in rules) Out($"| {r.Name} | {string.Join(" | ", counts[r.Name].Select(pick))} |");
        }
        File.WriteAllText(Path.Combine(outDir, "report.md"), log.ToString());
        Console.WriteLine($"→ {outDir}");
        return 0;
    }

    /// <summary>Strokes at equal distances: C = the chord plucked (strings 4 ms apart), B = a brush stroke that also stops the strings.</summary>
    private static (float[] Audio, List<(double Time, bool Brush)> Strokes) StrokeTake(int[] midi, string pattern, double interval, int count, int seed)
    {
        const int sr = BasicPitchConstants.SampleRate;
        var rng = new Random(seed);
        const double lead = 0.5;
        var x = new float[(int)((lead + interval * count + 0.5) * sr)];
        var strokes = new List<(double Time, bool Brush)>();
        for (int n = 0; n < count; n++)
        {
            double t = lead + n * interval;
            bool brush = pattern[n % pattern.Length] == 'B';
            strokes.Add((t, brush));
            int at = (int)(t * sr), stop = (int)((t + interval) * sr);
            if (brush) { Noisy.AddBrush(x, at, 0.3f, rng); continue; }
            // The strings ring until the next stroke and are stopped by it within 15 ms (a hand on the strings, or the next pluck).
            for (int s = 0; s < midi.Length; s++)
            {
                double f = 440 * Math.Pow(2, (midi[s] - 69) / 12.0);
                int period = Math.Max(2, (int)Math.Round(sr / f)), start = at + s * sr / 250;
                var line = new double[period];
                for (int i = 0; i < period; i++) line[i] = rng.NextDouble() * 2 - 1;
                double low = 0;
                for (int i = 0; i < period; i++) line[i] = low = 0.5 * low + 0.5 * line[i];
                int fade = sr * 15 / 1000;
                for (int i = 0; start + i < Math.Min(x.Length, stop + fade); i++)
                {
                    int k = i % period;
                    double v = line[k];
                    line[k] = 0.996 * 0.5 * (line[k] + line[(k + 1) % period]);
                    double g = start + i < stop ? 1 : 1 - (double)(start + i - stop) / fade;
                    x[start + i] += (float)(0.25 * v * g);
                }
            }
        }
        float peak = Math.Max(1e-6f, x.Max(Math.Abs));
        for (int i = 0; i < x.Length; i++) x[i] *= 0.8f / peak;
        return (x, strokes);
    }

    // ------------------------------------------------------------------ GuitarSet

    private static readonly H2Point[] H2Grid =
        [.. from g in new[] { 0.10, 0.07, 0.05 } from q in new[] { 0.5, 0.75 } select new H2Point(g, q)];

    private static readonly FlatPoint[] FlatGrid =
        [.. from raw in new[] { true, false } from scale in new[] { false, true } from g in new[] { 1.0, 2.0, 4.0, 8.0 } select new FlatPoint(raw, g, scale)];

    private sealed record BrushTake(string Name, string Group, string Player, Dictionary<string, SuiteScore> Scores,
        Dictionary<string, (double Scored, double Right)[]> Units, int[] Bins, double BrushShare, int BrushCount);

    private static int BrushGuitarSet(string[] args, DetectionSensitivity sensitivity)
    {
        int limit = int.TryParse(ArgOf(args, "--limit"), out int lim) ? lim : 0;
        string outDir = NextDir(BrushOut, "gs");
        var log = new StringBuilder();
        void Out(string s = "") { Console.WriteLine(s); log.AppendLine(s); }
        var config = SuiteConfig.Load(DefaultSuiteConfig);
        var th = config.Thresholds;
        var gs = GuitarSetSuiteTakes(config, limit, out var allTakes);
        var tracks = allTakes.ToDictionary(t => t.Name, t => t.Track);
        EnsureSuiteCache(gs);
        var o = DetectionProfiles.Beats(sensitivity);
        var so = DetectionProfiles.StrokeQuality(sensitivity);
        var app = new H2Point(0.1, 0.5);
        const string Base = "今のアプリ", None = "ブラッシング判定なし", Added = "上限: 今の検出＋見落とした近似", Removed = "上限: 今の検出から近似のない区間を除く";
        BrushRule[] rules = [MainRule, .. OtherRules];

        // F1–F5 on the base of the earlier experiment (eval_results/noise_filters).
        var filterBase = PreviousBest(DetectionProfiles.BeatsLegacy(sensitivity));
        var filters = new List<(string Name, NoteFilterOptions F)> { ("フィルタなし", new NoteFilterOptions()) };
        foreach (var f in AllFilters) filters.Add(($"{f} のみ", new NoteFilterOptions().With(f, true)));

        var byMode = new Dictionary<string, BrushTake[]>();
        var strokeCounts = new ConcurrentDictionary<(string Rule, string Group, int Bin), StrokeCount>();
        var errors = new ConcurrentBag<(string Group, bool Wrong, string Cause, double Seconds)>();
        var kept = new ConcurrentBag<(double Share, bool Wrong, double Seconds, bool Fallback)>();
        var strengths = new ConcurrentBag<(double Strength, bool Matched)>();
        var checks = new ConcurrentBag<string>();
        foreach (string mode in new[] { "true", "est" })
        {
            var results = new BrushTake[gs.Count];
            int done = 0;
            Parallel.For(0, gs.Count, i =>
            {
                var t = gs[i];
                var l = LoadSuite(t);
                var notes = tracks[t.Name].Notes;
                var pipe = new BeatChordPipeline(o, null, so);
                var scorer = new BeatChordScorer(o);
                var known = mode == "true" ? BeatTimeline.FromBeatTimes(t.Beats!, t.BeatsPerBar, t.DownbeatIndex) : null;
                var ctx = pipe.Prepare(l.Activations, l.Mono, l.Duration, knownBeats: known);
                double end = ctx.Units.Count > 0 ? ctx.Units[^1].End : 0;
                var beats = t.Beats!;
                var scores = new Dictionary<string, SuiteScore>();
                var units = new Dictionary<string, (double Scored, double Right)[]>();
                var simplifier = new ChordDetection.Core.Chords.ChordSimplifier();
                ChordAnalysis Add(string name, ChordAnalysis a)
                {
                    scores[name] = SuiteMetrics.Measure(t.Reference, a.Chords.Select(c => PredOf(simplifier, c)).ToList(), beats, l.Duration, config.Metrics);
                    units[name] = UnitScores(t.Reference, a, ctx.Units);
                    return a;
                }
                ChordAnalysis With(List<(double Start, double End)> brushes) => pipe.Decide(ctx with { Brushes = brushes }, l.Activations, [], l.Mono, l.Duration);

                var baseline = Add(Base, With(ctx.Brushes));
                Add(None, With([]));
                var approx = rules.ToDictionary(r => r.Name, r => ApproximateBrushes(l.Activations, notes, r, l.Mono, end, o.MaxBrushSeconds));
                foreach (var r in rules) Add("上限: " + r.Name, With(approx[r.Name]));
                // Only what the app misses is added / only what it takes wrongly is removed (spans without any approximate stroke).
                Add(Added, With([.. ctx.Brushes.Concat(approx[MainRule.Name]).OrderBy(b => b.Start)]));
                Add(Removed, With([.. ctx.Brushes.Where(b => Covered(approx[MainRule.Name], b.Start, b.End) > 0)]));

                var found = new Dictionary<string, List<(double Start, double End)>> { [Base] = ctx.Brushes };
                foreach (var h in H2Grid)
                {
                    found[h.Name] = IntervalBrushes(ctx.Onsets!, l.Mono, l.Activations, so, end, o, h, adapt: true);
                    Add(h.Name, With(found[h.Name]));
                }
                var frames = FrameChroma.FromActivations(l.Activations, o);
                var flat = new Dictionary<bool, double[]> { [true] = ChromaFlatness(l.Activations, frames, o, true), [false] = ChromaFlatness(l.Activations, frames, o, false) };
                foreach (var p in FlatGrid) Add(p.Name, DecideFeatures(pipe, scorer, ctx, FlatWeighted(frames, flat[p.Raw], ctx, l.Mono, o, p), l.Duration));

                // The copies used here must give exactly the app's result when they change nothing.
                if (!IntervalBrushes(ctx.Onsets!, l.Mono, l.Activations, so, end, o, app, adapt: false).SequenceEqual(ctx.Brushes)) checks.Add($"{t.Name}: ブラッシング区間");
                foreach (bool scale in new[] { false, true })
                    if (FirstMismatch(baseline.Chords, DecideFeatures(pipe, scorer, ctx, FlatWeighted(frames, flat[true], ctx, l.Mono, o, new FlatPoint(true, 0, scale)), l.Duration).Chords, withConfidence: true) is { } why)
                        checks.Add($"{t.Name}: γ=0 {why}");

                // Strokes as played (annotated ones and the approximate brush strokes) → the stroke interval of every beat.
                var main = approx[MainRule.Name];
                var annotated = AnnotatedStrokes(notes);
                var strokes = annotated.Select(s => s.Start).Concat(main.Select(b => b.Start)).Order().ToList();
                var bins = ctx.Units.Select(u => IntervalBin(StrokeInterval(strokes, u.Start, u.End))).ToArray();

                if (mode == "true")
                {
                    foreach (var (name, f) in filters)
                        Add("F:" + name, new BeatChordPipeline(filterBase with { Filters = f }, null, so).Decide(ctx, l.Activations, [], l.Mono, l.Duration));
                    var starts = notes.Select(n => n.StartSeconds).ToList();
                    foreach (var s in ModelStrokes(l.Activations, 0.05)) strengths.Add((s.Strength, starts.Any(x => Math.Abs(x - s.Time) <= 0.08)));
                    foreach (var (name, spans) in found)
                    {
                        void Count(double at, bool brush)
                        {
                            double next = strokes.FirstOrDefault(x => x > at + 1e-6, end);
                            if (next <= at) return;
                            var c = strokeCounts.GetOrAdd((name, t.Group, IntervalBin(next - at)), _ => new StrokeCount());
                            bool covered = Covered(spans, at, Math.Min(next, at + o.MaxBrushSeconds)) >= 0.5;
                            lock (c) c.Add(brush, covered);
                        }
                        foreach (var b in main) Count(b.Start, true);
                        foreach (var s in annotated.Where(s => s.Notes >= 2)) Count(s.Start, false);
                    }
                    var us = units[Base];
                    int f0 = 0;
                    for (int u = 0; u < ctx.Units.Count; u++)
                    {
                        if (us[u].Scored <= 0) continue;
                        var (start, stop) = ctx.Units[u];
                        while (f0 < frames.Count && frames.Times[f0] < start) f0++;
                        var k = KeptFrames(frames, f0, start, stop, ctx.Brushes);
                        bool wrong = us[u].Right < us[u].Scored / 2;
                        double brushed = Covered(main, start, stop), detected = Covered(ctx.Brushes, start, stop);
                        double missed = Enumerable.Range(0, 50).Count(j => { double x = start + (j + 0.5) / 50 * (stop - start); return main.Any(b => b.Start <= x && x < b.End) && !ctx.Brushes.Any(b => b.Start <= x && x < b.End); }) / 50.0;
                        string cause = baseline.BeatRows![u].IsBrushing ? "今の判定でブラッシングの拍（前後から決める）"
                            : k.Fallback ? "残るフレームなし（全フレームを使う）"
                            : missed >= 0.2 ? "ブラッシングの見落としが拍の2割以上"
                            : detected - brushed >= 0.2 ? "余分にブラッシングとした部分が拍の2割以上"
                            : "どれでもない";
                        errors.Add((t.Group, wrong, cause, us[u].Scored));
                        kept.Add((k.InUnit == 0 ? 0 : (k.Fallback ? 0 : (double)k.Kept.Count / k.InUnit), wrong, us[u].Scored, k.Fallback));
                    }
                }
                results[i] = new BrushTake(t.Name, t.Group, t.Player, scores, units, bins, Covered(main, 0, end), main.Count);
                int n = Interlocked.Increment(ref done);
                if (n % 20 == 0 || n == gs.Count) Console.WriteLine($"  {mode}: {n}/{gs.Count}");
            });
            byMode[mode] = results;
        }

        // ---------- helpers ----------
        string[] genres = [.. gs.Select(t => t.Group).Distinct().Order()];
        double Acc(BrushTake[] r, string key, IEnumerable<int> idx) => SuiteScore.Sum(idx.Select(i => r[i].Scores[key])).Accuracy;
        var all = Enumerable.Range(0, gs.Count).Where(i => byMode["true"][i].Scores[Base].ScoredSeconds > 0).ToList();
        var funk = all.Where(i => gs[i].Group == "Funk").ToList();
        double cut = all.Select(i => byMode["true"][i].BrushShare).Order().ElementAt((int)(all.Count * 0.75));
        var heavy = all.Where(i => byMode["true"][i].BrushShare >= cut).ToList();
        Judgement Target(IReadOnlyList<double> diffs) => Verdict.SplicedTarget(diffs, th); // mean ≥ +1.0 pt, interval above 0
        Judgement Guard(BrushTake[] r, Func<int, string> key) => Verdict.GuitarSetGuard(
            SuiteScore.Sum(all.Select(i => r[i].Scores[key(i)])).Accuracy - Acc(r, Base, all),
            genres.ToDictionary(g => g, g => { var gi = all.Where(i => gs[i].Group == g).ToList(); return SuiteScore.Sum(gi.Select(i => r[i].Scores[key(i)])).Accuracy - Acc(r, Base, gi); }), th);
        void Row(string name, BrushTake[] r, Func<int, string> key)
        {
            string Cell(List<int> idx)
            {
                if (idx.Count == 0) return "— | —";
                var diffs = idx.Select(i => r[i].Scores[key(i)].Accuracy - r[i].Scores[Base].Accuracy).ToList();
                var (lo, hi) = Verdict.BootstrapMeanInterval(diffs, th.BootstrapResamples, th.BootstrapSeed, th.BootstrapLevel);
                return $"{P(SuiteScore.Sum(idx.Select(i => r[i].Scores[key(i)])).Accuracy)} | {D(diffs.Average())} [{D(lo)}, {D(hi)}]";
            }
            var t = Target([.. funk.Select(i => r[i].Scores[key(i)].Accuracy - r[i].Scores[Base].Accuracy)]);
            var g = Guard(r, key);
            Out($"| {name} | {Cell(funk)} | {Cell(heavy)} | {Cell(all)} | {t.Mark} | {g.Mark}{(g.Outcome == Outcome.Fail ? "：" + g.Reason : "")} |");
        }
        void Header()
        {
            Out("| 設定 | Funk 正解率 | Funk 差（区間） | ブラッシングの多い曲 正解率 | 差（区間） | 全体 正解率 | 全体 差（区間） | 改善の基準（Funk +1.0pt・下限>0） | 悪化の基準（全体0.5・ジャンル1.0pt） |");
            Out("|---|---|---|---|---|---|---|---|---|");
        }
        // The setting of a family chosen without the player it is then used on: best Funk accuracy on the other players among those
        // that keep the guard there.
        Dictionary<string, string> Choose(string[] keys, BrushTake[] r)
        {
            var chosen = new Dictionary<string, string>();
            foreach (string p in gs.Select(t => t.Player).Distinct())
            {
                var others = all.Where(i => gs[i].Player != p).ToList();
                bool Ok(string k) => Acc(r, k, others) - Acc(r, Base, others) >= -0.005 && genres.All(g => { var gi = others.Where(i => gs[i].Group == g).ToList(); return Acc(r, k, gi) - Acc(r, Base, gi) >= -0.01; });
                var f = others.Where(i => gs[i].Group == "Funk").ToList();
                chosen[p] = keys.OrderByDescending(Ok).ThenByDescending(k => Acc(r, k, f)).First();
            }
            return chosen;
        }

        // ---------- report ----------
        Out("# 速いブラッシングの測定（GuitarSet、正解の拍と推定した拍）");
        Out($"{gs.Count} 曲、感度 {sensitivity}、アプリの既定値（ふつう）。本番コードは変えていない。差は曲ごとの正解率の差の平均（pt）、区間は95%ブートストラップ。");
        Out($"- 確認: 変えない設定（今の幅・γ=0）の出力がアプリと一致しない曲 {checks.Select(c => c.Split(':')[0]).Distinct().Count()} {string.Join("、", checks.Take(3))}");
        Out($"- 「ブラッシングの多い曲」= 近似のブラッシングが占める時間の上位25%（{heavy.Count} 曲、うち Funk {heavy.Count(i => gs[i].Group == "Funk")} 曲）");
        Out();
        Out("## 近似のブラッシング");
        Out($"作り方: Basic Pitch の打弦（E2〜E6 で最も高い鳴り始めの確率の山、{Inv(MainRule.Threshold)} 以上、60ms 以上離れたもの）のうち、前後 80ms に正解の音符の始まりがなく、音量が {Inv(MinRiseDb)}dB 以上立ち上がり、その曲の正解の打弦の中央値より {Inv(MaxBelowNotesDb)}dB 以上は小さくないもの。始まりは音量の立ち上がりに合わせる。"
            + $"次の打弦（正解の音符か近似のブラッシング）まで、最長 {Inv(o.MaxBrushSeconds)} 秒。その間に正解の音符が鳴っている時間が {P(MainRule.MaxSounding)} 以下のものだけ残す。");
        Out("| ジャンル | 回数 | 曲あたり | 占める時間（曲ごとの平均） |");
        Out("|---|---|---|---|");
        foreach (string g in genres)
        {
            var gi = all.Where(i => gs[i].Group == g).Select(i => byMode["true"][i]).ToList();
            Out($"| {g} | {gi.Sum(x => x.BrushCount)} | {gi.Average(x => x.BrushCount):0.0} | {P(gi.Average(x => x.BrushShare))} |");
        }
        Out();
        Out("Basic Pitch の打弦の強さと、正解の音符がある割合（しきい値の根拠）:");
        Out("| 強さ | 打弦の数 | 正解の音符あり |");
        Out("|---|---|---|");
        double[] cuts = [0.05, 0.10, 0.15, 0.20, 0.30, 0.50, 1.01];
        for (int k = 0; k + 1 < cuts.Length; k++)
        {
            var s = strengths.Where(x => x.Strength >= cuts[k] && x.Strength < cuts[k + 1]).ToList();
            Out($"| {Inv(cuts[k])}〜{(cuts[k + 1] > 1 ? "1" : Inv(cuts[k + 1]))} | {s.Count} | {P(s.Count == 0 ? double.NaN : (double)s.Count(x => x.Matched) / s.Count)} |");
        }

        foreach (var (mode, title) in new[] { ("true", "正解の拍"), ("est", "推定した拍") })
        {
            var r = byMode[mode];
            Out($"\n## 上限と候補（{title}）");
            Header();
            Out($"| {Base} | {P(Acc(r, Base, funk))} | 基準 | {P(Acc(r, Base, heavy))} | 基準 | {P(Acc(r, Base, all))} | 基準 | — | — |");
            Row(None, r, _ => None);
            foreach (var rule in rules) Row("上限: " + rule.Name, r, _ => "上限: " + rule.Name);
            Row(Added, r, _ => Added);
            Row(Removed, r, _ => Removed);
            foreach (var (name, keys) in new[] { ("H2", H2Grid.Select(h => h.Name).ToArray()), ("平たさ", FlatGrid.Select(p => p.Name).ToArray()) })
            {
                var chosen = Choose(keys, r);
                Row($"**{name}**（他の演奏者で選んだ値）", r, i => chosen[gs[i].Player]);
                Out($"|   選ばれた値: {string.Join("、", chosen.Values.GroupBy(v => v).Select(v => $"{v.Key}×{v.Count()}"))} | | | | | | | | |");
                string best = keys.OrderByDescending(k => funk.Select(i => r[i].Scores[k].Accuracy - r[i].Scores[Base].Accuracy).DefaultIfEmpty(0).Average()).First();
                Row($"{name}: 全曲を見て Funk が最も良い値（参考・楽観的）= {best}", r, _ => best);
            }
        }
        {
            var t = byMode["true"]; var e = byMode["est"];
            Out("\n## 正しい拍を入れたときの伸び（今のアプリ、推定した拍 → 正解の拍）");
            Out("| 範囲 | 推定した拍 | 正解の拍 | 差（区間） |");
            Out("|---|---|---|---|");
            foreach (var (n, idx) in genres.Select(g => (g, all.Where(i => gs[i].Group == g).ToList())).Append(("全体", all)))
            {
                var diffs = idx.Select(i => t[i].Scores[Base].Accuracy - e[i].Scores[Base].Accuracy).ToList();
                var (lo, hi) = Verdict.BootstrapMeanInterval(diffs, th.BootstrapResamples, th.BootstrapSeed, th.BootstrapLevel);
                Out($"| {n} | {P(Acc(e, Base, idx))} | {P(Acc(t, Base, idx))} | {D(diffs.Average())} [{D(lo)}, {D(hi)}] |");
            }
        }

        // ---------- per stroke interval ----------
        void IntervalTable(BrushTake[] r, List<int> idx, IEnumerable<(string Show, string Key)> rows)
        {
            int[] binsUsed = [.. Enumerable.Range(-1, IntervalEdges.Length + 2)];
            Out("| 設定 | " + string.Join(" | ", binsUsed.Select(IntervalName)) + " |");
            Out("|---|" + string.Concat(binsUsed.Select(_ => "---|")));
            Out("| 拍の数（評価対象） | " + string.Join(" | ", binsUsed.Select(b => idx.Sum(i => r[i].Bins.Where((x, u) => x == b && r[i].Units[rows.First().Key][u].Scored > 0).Count()))) + " |");
            double[]? first = null;
            foreach (var (show, key) in rows)
            {
                var acc = binsUsed.Select(b =>
                {
                    double s = 0, c = 0;
                    foreach (int i in idx) for (int u = 0; u < r[i].Bins.Length; u++) if (r[i].Bins[u] == b) { s += r[i].Units[key][u].Scored; c += r[i].Units[key][u].Right; }
                    return s > 0 ? c / s : double.NaN;
                }).ToArray();
                Out($"| {show} | " + string.Join(" | ", acc.Select((v, k) => first is null ? P(v) : D(v - first[k]))) + " |");
                first ??= acc;
            }
        }
        var rt = byMode["true"];
        string bestH2 = H2Grid.Select(h => h.Name).OrderByDescending(k => Acc(rt, k, funk)).First(), bestFlat = FlatGrid.Select(p => p.Name).OrderByDescending(k => Acc(rt, k, funk)).First();
        var shownRows = new List<(string, string)> { (Base, Base), (None, None), ("上限: " + MainRule.Name, "上限: " + MainRule.Name), (bestH2, bestH2), (bestFlat, bestFlat) };
        Out("\n## 打弦の間隔ごとの正解率（正解の拍。1行目は正解率、2行目以降は差 pt）");
        Out("打弦 = 正解の音符の始まり（50ms以内はまとめる）と近似のブラッシング。拍ごとに、重なる間隔の中央値で分けた。");
        Out("\n### 全体"); IntervalTable(rt, all, shownRows);
        Out("\n### Funk"); IntervalTable(rt, funk, shownRows);

        Out("\n## 以前の雑音対策 F1〜F5 を打弦の間隔ごとに集計し直す（正解の拍）");
        Out($"土台は以前と同じ設定（bass_bonus={Inv(filterBase.BassRootBonus)}、stay={Inv(filterBase.SelfTransition)}、調の情報なし）。以前の出力はジャンルごとの合計だけで拍ごとの値がないため、保存済みの Basic Pitch の出力から計算し直した。");
        var tune = all.Where(i => gs[i].Player is "00" or "01" or "02" or "03").ToList();
        Out("- 以前の結果（調整用120曲）の再現: " + string.Join("、", filters.Select(f => $"{f.Name} {P(Acc(rt, "F:" + f.Name, tune))}")));
        var fr = filters.Select(f => (f.Name, "F:" + f.Name)).ToList();
        Out("\n### 全体"); IntervalTable(rt, all, fr);
        Out("\n### Funk"); IntervalTable(rt, funk, fr);

        // ---------- strokes ----------
        Out("\n## 打弦ごとの見落としと誤除外（近似のブラッシングと、正解の2音以上の打弦。次の打弦までの間隔ごと）");
        foreach (var (title, group) in new[] { ("全体", (string?)null), ("Funk", "Funk") })
        {
            Out($"\n### {title}");
            Out("| 判定 | 種類 | " + string.Join(" | ", Enumerable.Range(0, IntervalEdges.Length + 1).Select(IntervalName)) + " |");
            Out("|---|---|" + string.Concat(Enumerable.Range(0, IntervalEdges.Length + 1).Select(_ => "---|")));
            foreach (string name in new[] { Base }.Concat(H2Grid.Select(h => h.Name)))
            {
                StrokeCount Sum(int b) { var c = new StrokeCount(); foreach (var (k, v) in strokeCounts) if (k.Rule == name && k.Bin == b && (group is null || k.Group == group)) c.Add(v); return c; }
                Out($"| {name} | 見落とし | {string.Join(" | ", Enumerable.Range(0, IntervalEdges.Length + 1).Select(b => Sum(b).Missed))} |");
                Out($"| {name} | 誤除外 | {string.Join(" | ", Enumerable.Range(0, IntervalEdges.Length + 1).Select(b => Sum(b).LeftOut))} |");
            }
        }

        Out("\n## 誤った拍の分類（今のアプリ、正解の拍）");
        foreach (var (title, group) in new[] { ("全体", (string?)null), ("Funk", "Funk") })
        {
            var e = errors.Where(x => group is null || x.Group == group).ToList();
            double w = e.Where(x => x.Wrong).Sum(x => x.Seconds), c = e.Where(x => !x.Wrong).Sum(x => x.Seconds);
            Out($"\n### {title}（誤った拍 {e.Count(x => x.Wrong)}、正しい拍 {e.Count(x => !x.Wrong)}）");
            Out("| 分類 | 誤った拍に占める時間 | 正しい拍に占める時間 |");
            Out("|---|---|---|");
            foreach (var g in e.GroupBy(x => x.Cause).OrderByDescending(g => g.Where(x => x.Wrong).Sum(x => x.Seconds)))
                Out($"| {g.Key} | {P(g.Where(x => x.Wrong).Sum(x => x.Seconds) / w)} | {P(g.Where(x => !x.Wrong).Sum(x => x.Seconds) / c)} |");
        }
        Out("\n## 残るフレームの割合と誤り（今のアプリ、正解の拍、全体）");
        Out("| 残る割合 | 拍の数 | 誤りの割合 |");
        Out("|---|---|---|");
        foreach (var (a, b, n) in new[] { (-1.0, 0.0, "0（全フレームに戻る）"), (0.0, 0.25, "〜25%"), (0.25, 0.5, "25〜50%"), (0.5, 0.75, "50〜75%"), (0.75, 0.9999, "75〜100%未満"), (0.9999, 2.0, "100%") })
        {
            var k = kept.Where(x => x.Share > a && x.Share <= b).ToList();
            Out($"| {n} | {k.Count} | {P(k.Count == 0 ? double.NaN : k.Where(x => x.Wrong).Sum(x => x.Seconds) / k.Sum(x => x.Seconds))} |");
        }

        File.WriteAllText(Path.Combine(outDir, "report.md"), log.ToString());
        var csv = new StringBuilder("beats,take,group,setting,accuracy,scored_sec,correct_sec,brush_share\n");
        foreach (var (mode, r) in byMode)
            foreach (var t in r)
                foreach (var (k, s) in t.Scores)
                    csv.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{mode},{t.Name},{t.Group},{k},{s.Accuracy:0.######},{s.ScoredSeconds:0.###},{s.CorrectSeconds:0.###},{t.BrushShare:0.####}"));
        File.WriteAllText(Path.Combine(outDir, "per_take.csv"), csv.ToString());
        Console.WriteLine($"→ {outDir}");
        return checks.IsEmpty ? 0 : 1;
    }

    // ------------------------------------------------------------------ curves for the eye

    private static int BrushDump(string[] args, DetectionSensitivity sensitivity)
    {
        var config = SuiteConfig.Load(DefaultSuiteConfig);
        var gs = GuitarSetSuiteTakes(config, 0, out var allTakes);
        var names = (ArgOf(args, "--take") ?? throw new ArgumentException("--take NAME[,NAME…]")).Split(',');
        string outDir = ArgOf(args, "--out") ?? Path.Combine(BrushOut, "dump");
        Directory.CreateDirectory(outDir);
        var o = DetectionProfiles.Beats(sensitivity);
        var so = DetectionProfiles.StrokeQuality(sensitivity);
        foreach (string name in names)
        {
            var t = gs.First(x => x.Name == name);
            var take = allTakes.First(x => x.Name == name);
            var l = LoadSuite(t);
            var ctx = new BeatChordPipeline(o, null, so).Prepare(l.Activations, l.Mono, l.Duration, knownBeats: BeatTimeline.FromBeatTimes(t.Beats!, t.BeatsPerBar, t.DownbeatIndex));
            var sb = new StringBuilder("kind,a,b,c\n");
            void Add(string kind, double a, double b, double c) => sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{kind},{a:0.####},{b:0.####},{c:0.#####}"));
            var curve = ModelOnsetCurve(l.Activations);
            for (int f = 0; f < curve.Length; f++) Add("onset", BasicPitchConstants.FrameToSeconds(f), curve[f], 0);
            foreach (var n in take.Track.Notes) Add("note", n.StartSeconds, n.EndSeconds, n.Midi);
            foreach (var b in ApproximateBrushes(l.Activations, take.Track.Notes, MainRule, l.Mono, ctx.Units[^1].End, o.MaxBrushSeconds)) Add("approx", b.Start, b.End, 0);
            foreach (var b in ctx.Brushes) Add("app", b.Start, b.End, 0);
            foreach (double b in t.Beats!) Add("beat", b, 0, 0);
            foreach (var r in t.Reference) sb.AppendLine(string.Create(CultureInfo.InvariantCulture, $"chord,{r.Start:0.####},{r.End:0.####},{r.Name}"));
            File.WriteAllText(Path.Combine(outDir, name + ".csv"), sb.ToString());
            File.WriteAllBytes(Path.Combine(outDir, name + ".mono.f32"), System.Runtime.InteropServices.MemoryMarshal.AsBytes(l.Mono.AsSpan()).ToArray());
            Console.WriteLine($"→ {Path.Combine(outDir, name)}（音声 {take.AudioPath}）");
        }
        return 0;
    }
}
