using ChordDetection.Core.Models;
using ChordDetection.Core.Chords;

namespace ChordDetection.Core.Beats;

/// <summary>One HMM state: a chord (root × type) or "no chord" (N, <see cref="Chord"/> = N.C.).</summary>
public sealed record BeatChordState(ChordResult Chord, double[] Template)
{
    public bool IsNoChord => Chord.IsNoChord;
    public string Name => Chord.Name;

    /// <summary>Index of the output class this state is shown as (<see cref="BeatChordScorer.OutputStates"/>).</summary>
    public int OutputIndex { get; init; }

    /// <summary>
    /// Prior weight of the state: its probability is multiplied by this before normalising (D3: rootless voicings are less
    /// likely a priori). Equivalent to adding temperature × ln(weight) to its score.
    /// </summary>
    public double PriorWeight { get; init; } = 1;
}

/// <summary>
/// Stage D: probability of every state for one unit. Score = cosine similarity of the unit's chroma with the chord template
/// (+ a bonus for the root's share of the bass); N scores high when the unit is silent, a fixed value otherwise. A softmax turns the
/// scores into probabilities; a brush-stroke unit gets the same probability for every state (only the context decides).
/// </summary>
public sealed class BeatChordScorer
{
    private readonly BeatChordOptions _options;

    public BeatChordScorer(BeatChordOptions? options = null, ChordCatalog? catalog = null)
    {
        _options = options ?? new BeatChordOptions();
        var c = catalog ?? ChordCatalog.Default;
        var states = new List<BeatChordState>();
        foreach (string symbol in _options.ChordTypes)
        {
            var type = c[symbol];
            for (int root = 0; root < 12; root++)
                states.Add(new BeatChordState(new ChordResult(root, type, root, 0), Template(root, type, _options)) { OutputIndex = states.Count });
        }
        int noChord = states.Count; // N stays last among the output classes
        var outputs = new List<BeatChordState>(states) { new(ChordResult.NoChord, new double[12]) { OutputIndex = noChord } };
        OutputStates = outputs;

        if (!_options.SeventhChords && !_options.RootlessNinths)
        {
            states.Add(outputs[noChord]);
            States = outputs; // the same list: nothing is mapped
            return;
        }

        // D2 / D3: more states, each shown as one of the output classes (major / minor of its root).
        int OutputOf(int root, string symbol)
        {
            int i = outputs.FindIndex(st => !st.IsNoChord && st.Chord.Root == root && st.Chord.Type!.Symbol == symbol);
            return i >= 0 ? i : throw new InvalidOperationException($"output class {symbol} is not among ChordTypes");
        }
        if (_options.SeventhChords)
            foreach (string symbol in new[] { "7", "M7", "m7" }.Where(x => !_options.ChordTypes.Contains(x)))
            {
                var type = c[symbol];
                string output = type.SimplifiesTo ?? "";
                for (int root = 0; root < 12; root++)
                    states.Add(new BeatChordState(new ChordResult(root, type, root, 0), Template(root, type, _options)) { OutputIndex = OutputOf(root, output) });
            }
        if (_options.RootlessNinths)
            for (int root = 0; root < 12; root++)
                states.Add(new BeatChordState(new ChordResult(root, RootlessNinth, root, 0), Template(root, RootlessNinth, _options))
                {
                    OutputIndex = OutputOf(root, ""),
                    PriorWeight = _options.RootlessWeight,
                });
        states.Add(outputs[noChord]);
        States = states;
    }

    /// <summary>A rootless 9th voicing: 3rd, 5th, ♭7th and 9th of the root (D3; e.g. E9 without E = G# B D F#).</summary>
    public static ChordType RootlessNinth { get; } = new("9(no1)", [2, 4, 7, 10], 2, SimplifiesTo: "");

    /// <summary>
    /// The states judged: every root of every type in <see cref="BeatChordOptions.ChordTypes"/>, then (D2 / D3) the added
    /// states, then N last. Without D2 / D3 this is the same list as <see cref="OutputStates"/>.
    /// </summary>
    public IReadOnlyList<BeatChordState> States { get; }

    /// <summary>The classes shown: every root of every type in <see cref="BeatChordOptions.ChordTypes"/>, then N.</summary>
    public IReadOnlyList<BeatChordState> OutputStates { get; }

    /// <summary>True when states are mapped to output classes (D2 / D3 on).</summary>
    public bool HasExtraStates => !ReferenceEquals(States, OutputStates);

    /// <summary>Probabilities over <see cref="States"/> summed per output class.</summary>
    public double[] ToOutput(double[] p)
    {
        if (!HasExtraStates) return p;
        var o = new double[OutputStates.Count];
        for (int s = 0; s < States.Count; s++) o[States[s].OutputIndex] += p[s];
        return o;
    }

    /// <summary>
    /// Chord tones 1.0; every tone also adds its 3rd harmonic (a 5th above, weight s) and its 5th harmonic
    /// (a major 3rd above, weight s²), s = <see cref="BeatChordOptions.HarmonicDecay"/>.
    /// </summary>
    public static double[] Template(int root, ChordType type, BeatChordOptions o)
    {
        var t = new double[12];
        var tones = type.Intervals.Select(i => PitchClasses.Of(root + i)).Distinct().ToList();
        double s = o.HarmonicDecay;
        foreach (int pc in tones)
        {
            t[pc] += 1.0;
            t[(pc + 7) % 12] += s;
            t[(pc + 4) % 12] += s * s;
        }
        return t;
    }

    /// <summary>
    /// Score of every state: cosine similarity of the (normalised) chroma with the template + the root's share of the bass
    /// chroma × <see cref="BeatChordOptions.BassRootBonus"/>. N: <see cref="BeatChordOptions.NoChordSilentScore"/> when the beat
    /// is silent, <see cref="BeatChordOptions.NoChordScore"/> otherwise.
    /// </summary>
    public double[] Scores(BeatFeature beat) => Scores(beat, null);

    /// <summary>The scores with <paramref name="penalty"/> (per state, e.g. the key prior) taken off; null = none.</summary>
    public double[] Scores(BeatFeature beat, double[]? penalty)
    {
        var scores = new double[States.Count];
        var bass = Sharpen(beat.Bass, _options.BassSharpness);
        double bassSum = bass.Sum();
        double bonus = _options.BassRootBonus * BassGate(beat, _options);
        for (int s = 0; s < States.Count; s++)
        {
            var st = States[s];
            if (st.IsNoChord)
            {
                scores[s] = beat.IsSilent ? _options.NoChordSilentScore : _options.NoChordScore;
                continue;
            }
            double bassShare = bassSum <= 0 ? 0
                : _options.BassBonus == BassBonusMode.ChordTones ? ChordToneShare(bass, st.Chord, _options) / bassSum
                : bass[st.Chord.Root] / bassSum;
            scores[s] = beat.IsSilent ? 0 : Cosine(beat.Chroma, st.Template) + bassShare * bonus - (penalty?[s] ?? 0);
        }
        return scores;
    }

    /// <summary>The bass chroma raised to γ (the same array when γ = 1, so the default is bit-for-bit unchanged).</summary>
    public static double[] Sharpen(double[] bass, double gamma) =>
        gamma == 1.0 ? bass : [.. bass.Select(v => v > 0 ? Math.Pow(v, gamma) : 0)];

    /// <summary>
    /// Weighted bass strength of a chord's triad tones (not yet divided by the bass total): the root × 1, its 5th (a perfect,
    /// diminished or augmented 5th of the type) × <see cref="BeatChordOptions.BassFifthWeight"/>, its 3rd (minor or major, or
    /// the 2nd / 4th of a sus chord) × <see cref="BeatChordOptions.BassThirdWeight"/>. Other bass pitch classes add nothing.
    /// </summary>
    public static double ChordToneShare(double[] bass, ChordResult chord, BeatChordOptions o)
    {
        int root = chord.Root;
        double sum = bass[PitchClasses.Of(root)];
        var intervals = chord.Type!.Intervals.Select(i => PitchClasses.Of(i)).ToHashSet();
        int? fifth = intervals.Contains(7) ? 7 : intervals.Contains(6) ? 6 : intervals.Contains(8) ? 8 : null;
        int? third = intervals.Contains(4) ? 4 : intervals.Contains(3) ? 3 : intervals.Contains(5) ? 5 : intervals.Contains(2) ? 2 : null;
        if (fifth is int f) sum += o.BassFifthWeight * bass[(root + f) % 12];
        if (third is int t) sum += o.BassThirdWeight * bass[(root + t) % 12];
        return sum;
    }

    /// <summary>
    /// D1: factor of the bass bonus for this beat. Off → 1. Ratio → 1 when the low range holds at least
    /// <see cref="BeatChordOptions.BassMinRatio"/> of the energy, else 0. Proportional → min(1, share ÷ BassMinRatio) × clarity
    /// (top bass pitch class ÷ all). Without energies (Cqt chroma) → 1.
    /// </summary>
    public static double BassGate(BeatFeature beat, BeatChordOptions o)
    {
        if (o.BassGate == BassGateMode.Off) return 1;
        double share = beat.LowShare;
        if (double.IsNaN(share)) return beat.TotalEnergy == 0 ? 0 : 1;
        if (o.BassGate == BassGateMode.Ratio) return share >= o.BassMinRatio ? 1 : 0;
        double bassSum = beat.Bass.Sum();
        double clarity = bassSum > 0 ? beat.Bass.Max() / bassSum : 0;
        return Math.Min(1, share / Math.Max(1e-9, o.BassMinRatio)) * clarity;
    }

    public double[] Probabilities(BeatFeature beat) => Probabilities(beat, null);

    /// <summary>The probabilities with <paramref name="penalty"/> taken off the scores (see <see cref="Scores(BeatFeature, double[])"/>).</summary>
    public double[] Probabilities(BeatFeature beat, double[]? penalty)
    {
        if (beat.IsBrushing) return Uniform();
        var scores = Scores(beat, penalty);
        double t = Math.Max(1e-6, _options.Temperature), max = scores.Max();
        var w = scores.Select(s => Math.Exp((s - max) / t)).ToArray();
        if (HasExtraStates) for (int s = 0; s < w.Length; s++) w[s] *= States[s].PriorWeight;
        double sum = w.Sum();
        return [.. w.Select(v => v / sum)];
    }

    /// <summary>
    /// A brush-stroke unit: every output class equally likely (with D2 / D3 its share is split among the states shown as it,
    /// so summing per output class stays even).
    /// </summary>
    private double[] Uniform()
    {
        if (!HasExtraStates) return [.. Enumerable.Repeat(1.0 / States.Count, States.Count)];
        var perOutput = new int[OutputStates.Count];
        foreach (var st in States) perOutput[st.OutputIndex]++;
        return [.. States.Select(st => 1.0 / OutputStates.Count / perOutput[st.OutputIndex])];
    }

    public static double Cosine(double[] a, double[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (int i = 0; i < 12; i++) { dot += a[i] * b[i]; na += a[i] * a[i]; nb += b[i] * b[i]; }
        return na > 0 && nb > 0 ? dot / Math.Sqrt(na * nb) : 0;
    }
}

/// <summary>
/// Stage E: the most probable state sequence over the whole take (Viterbi, in log probabilities). Staying on a state has
/// probability <see cref="BeatChordOptions.SelfTransition"/>, the rest is shared evenly; with a key, changes to its diatonic
/// chords are <see cref="BeatChordOptions.DiatonicBoost"/> times as likely before each row is renormalised.
/// Cost: O(units × states²) (25 states → 625 per unit).
/// </summary>
public static class BeatChordViterbi
{
    public static int[] Decode(IReadOnlyList<double[]> probabilities, IReadOnlyList<BeatChordState> states, BeatChordOptions o,
        Music.MusicKey? key = null)
    {
        int n = probabilities.Count, s = states.Count;
        if (n == 0) return [];
        var logTrans = Transitions(states, o, key);

        var delta = new double[s];
        var next = new double[s];
        var back = new int[n, s];
        for (int j = 0; j < s; j++) delta[j] = Math.Log(1.0 / s) + Log(probabilities[0][j]);
        for (int t = 1; t < n; t++)
        {
            for (int j = 0; j < s; j++)
            {
                double best = double.NegativeInfinity;
                int arg = 0;
                for (int i = 0; i < s; i++)
                {
                    double v = delta[i] + logTrans[i, j];
                    // On a tie (a brush-stroke unit before this one gave every state the same probability) the change is
                    // placed as late as possible: the earlier chord is held over the brush strokes.
                    if (v > best + 1e-9 || (v > best - 1e-9 && i != j && arg == j)) { best = v; arg = i; }
                }
                next[j] = best + Log(probabilities[t][j]);
                back[t, j] = arg;
            }
            (delta, next) = (next, delta);
        }

        var path = new int[n];
        path[n - 1] = Array.IndexOf(delta, delta.Max());
        for (int t = n - 1; t > 0; t--) path[t - 1] = back[t, path[t]];
        return path;
    }

    private static double Log(double p) => Math.Log(Math.Max(p, 1e-12));

    /// <summary>
    /// The stay probability per beat for this take (<see cref="BeatChordOptions.Stay"/>). <paramref name="countable"/> marks the
    /// beats that count for <see cref="StayMode.FromChanges"/> (not brush strokes, not silent); null = all.
    /// </summary>
    public static double StayFor(IReadOnlyList<double[]> probabilities, IReadOnlyList<BeatChordState> states, BeatChordOptions o,
        IReadOnlyList<bool>? countable = null)
    {
        int n = probabilities.Count;
        if (o.Stay == StayMode.Fixed || n < 2) return o.SelfTransition;
        double Clamp(double v) => Math.Clamp(v, o.StayMin, o.StayMax);
        if (o.Stay == StayMode.FromChanges)
        {
            int compared = 0, changed = 0, previous = -1;
            for (int t = 0; t < n; t++)
            {
                if (countable is not null && !countable[t]) continue;
                var p = probabilities[t];
                int top = Array.IndexOf(p, p.Max());
                if (previous >= 0) { compared++; if (top != previous) changed++; }
                previous = top;
            }
            return compared == 0 ? o.SelfTransition : Clamp(1 - o.StayGain * changed / compared);
        }
        // Estimated: decode, count the changes of the path, re-estimate; three rounds.
        double stay = o.StayStartHigh ? Clamp(o.SelfTransition) : o.StayMin;
        for (int round = 0; round < 3; round++)
        {
            var path = Decode(probabilities, states, o with { SelfTransition = stay, Stay = StayMode.Fixed });
            int changes = 0;
            for (int t = 1; t < n; t++) if (path[t] != path[t - 1]) changes++;
            stay = Clamp((n - 1 - changes + o.StayPriorBeats * o.SelfTransition) / (n - 1 + o.StayPriorBeats));
        }
        return stay;
    }

    public static double[,] Transitions(IReadOnlyList<BeatChordState> states, BeatChordOptions o, Music.MusicKey? key)
    {
        int s = states.Count;
        var scale = key is { } k ? Music.Scale.PitchClassesOf(k, Music.Scale.DefaultFor(k)) : null;
        var m = new double[s, s];
        for (int i = 0; i < s; i++)
        {
            // The other states share 1 − SelfTransition, the key's diatonic chords with a larger share.
            double others = 0;
            for (int j = 0; j < s; j++)
            {
                if (i == j) continue;
                double w = o.UseKey && key is { } kk && ChordSequenceRefiner.IsDiatonic(states[j].Chord, kk, scale!) ? o.DiatonicBoost : 1;
                m[i, j] = w;
                others += w;
            }
            for (int j = 0; j < s; j++)
                m[i, j] = Math.Log(i == j ? o.SelfTransition : (1 - o.SelfTransition) * m[i, j] / Math.Max(others, 1e-12));
        }
        return m;
    }
}
