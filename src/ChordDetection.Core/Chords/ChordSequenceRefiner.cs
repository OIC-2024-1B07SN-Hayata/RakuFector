using ChordDetection.Core.Models;
using ChordDetection.Core.Music;

namespace ChordDetection.Core.Chords;

public sealed record ChordSequenceOptions
{
    /// <summary>
    /// Cost (in log probability) of changing to another chord between neighbouring segments.
    /// 1.5 = a change must be about e^1.5 ≈ 4.5 times as likely in the sound to win over staying on the same chord.
    /// Measured (tests/ChordDetection.Evaluation --tune refiner): 1.5 rather than the former 1.0 raised the accuracy on
    /// progressions built from the reference set (緩め 96.4 → 97.4 %) and removed lone chords of a real recording.
    /// 2.0 scored slightly higher there, but a chord struck once between two others then needs e⁴ ≈ 55 times the
    /// evidence, and a clearly heard 1 s Em (90 %, C 8 %) between Cs became C.
    /// </summary>
    public double ChangePenalty { get; init; } = 1.5;

    /// <summary>A silence longer than this between segments starts a new, independent chain.</summary>
    public double MaxGapSeconds { get; init; } = 1.0;

    /// <summary>With a key: probabilities of chords made only of the key's notes are multiplied by this.</summary>
    public double DiatonicBoost { get; init; } = 1.6;

    /// <summary>
    /// Segments shorter than this carry less evidence: their probabilities are flattened by raising them to the power
    /// duration / this (at least <see cref="MinEvidenceExponent"/>), so the neighbours decide more. 0 = off.
    /// </summary>
    public double ShortSegmentSeconds { get; init; } = 0.6;

    /// <summary>Lower limit of the flattening exponent of <see cref="ShortSegmentSeconds"/>.</summary>
    public double MinEvidenceExponent { get; init; } = 0.3;

    /// <summary>
    /// After the chain is refined, a chord run shorter than this is taken over by the previous or next chord, but only
    /// when that chord is one of its own candidates (the more probable of the two). 0 = off.
    /// With 0.6 s segments and this at 0.35 s, a real recording went from 23 to 16 chords; the removed ones were lone
    /// readings such as E7sus4 or B♭dim between two A chords.
    /// </summary>
    public double MinChordSeconds { get; init; } = 0.35;

    /// <summary>
    /// Raise each segment's probabilities to the power of its stroke reliability as well (<see cref="Segmentation.NoteSegment.Reliability"/>):
    /// a brush / mute stroke (reliability 0) gives every candidate the same probability, so the neighbours decide.
    /// </summary>
    public bool UseStrokeReliability { get; init; } = true;
}

/// <summary>
/// Looks at each segment together with its neighbours (and the key when known) instead of on its own.
/// The candidates of every segment are the states of a chain; the forward–backward algorithm gives each
/// segment's probability given the whole chain, where staying on a chord is cheaper than changing.
/// A lone "Em" between "C"s that also had C as a candidate becomes C, and the confidences (%) reflect the context.
/// </summary>
public sealed class ChordSequenceRefiner
{
    private readonly ChordSequenceOptions _options;

    public ChordSequenceRefiner(ChordSequenceOptions? options = null)
    {
        _options = options ?? new ChordSequenceOptions();
    }

    /// <param name="key">Key of the performance (before transposition); null = context only.</param>
    public ChordAnalysis Refine(ChordAnalysis analysis, MusicKey? key = null)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        return analysis with { Chords = Refine(analysis.Chords, key) };
    }

    public IReadOnlyList<DetectedChord> Refine(IReadOnlyList<DetectedChord> chords, MusicKey? key = null)
    {
        ArgumentNullException.ThrowIfNull(chords);
        var ordered = chords.OrderBy(c => c.StartSeconds).ToList();
        var scale = key is { } k ? Scale.PitchClassesOf(k, Scale.DefaultFor(k)) : null;

        var result = new List<DetectedChord>(ordered.Count);
        var chain = new List<DetectedChord>();
        void Flush()
        {
            if (chain.Count > 0) result.AddRange(RefineChain(chain, key, scale));
            chain.Clear();
        }

        foreach (var c in ordered)
        {
            // N.C. and chords without candidates break the chain and stay as they are.
            if (c.Chord.IsNoChord || c.Chord.Candidates.Count == 0)
            {
                Flush();
                result.Add(c);
                continue;
            }
            if (chain.Count > 0 && c.StartSeconds - chain[^1].EndSeconds > _options.MaxGapSeconds) Flush();
            chain.Add(c);
        }
        Flush();
        return result;
    }

    private List<DetectedChord> RefineChain(List<DetectedChord> chain, MusicKey? key, IReadOnlySet<int>? scale)
    {
        int n = chain.Count;
        var states = chain.Select(c => c.Chord.Candidates).ToArray();

        // Emissions: the classifier's probabilities, with the key's chords boosted, normalised per segment.
        var emission = new double[n][];
        for (int i = 0; i < n; i++)
        {
            var e = states[i].Select(s => s.Probability * (key is { } k && IsDiatonic(s.Chord, k, scale!) ? _options.DiatonicBoost : 1)).ToArray();
            double exponent = EvidenceExponent(chain[i]);
            if (exponent < 1) e = [.. e.Select(v => v > 0 ? Math.Pow(v, exponent) : 0)];
            emission[i] = Normalise(e);
        }

        double change = Math.Exp(-_options.ChangePenalty);
        double Transition(ChordCandidate a, ChordCandidate b) =>
            a.Chord.NameWithoutBass == b.Chord.NameWithoutBass ? 1 : change;

        // Forward.
        var alpha = new double[n][];
        alpha[0] = (double[])emission[0].Clone();
        for (int i = 1; i < n; i++)
        {
            alpha[i] = new double[states[i].Count];
            for (int b = 0; b < states[i].Count; b++)
            {
                double sum = 0;
                for (int a = 0; a < states[i - 1].Count; a++) sum += alpha[i - 1][a] * Transition(states[i - 1][a], states[i][b]);
                alpha[i][b] = sum * emission[i][b];
            }
            alpha[i] = Normalise(alpha[i]);
        }

        // Backward.
        var beta = new double[n][];
        beta[n - 1] = [.. Enumerable.Repeat(1.0, states[n - 1].Count)];
        for (int i = n - 2; i >= 0; i--)
        {
            beta[i] = new double[states[i].Count];
            for (int a = 0; a < states[i].Count; a++)
            {
                double sum = 0;
                for (int b = 0; b < states[i + 1].Count; b++)
                    sum += Transition(states[i][a], states[i + 1][b]) * emission[i + 1][b] * beta[i + 1][b];
                beta[i][a] = sum;
            }
            beta[i] = Normalise(beta[i]);
        }

        var refined = new List<DetectedChord>(n);
        for (int i = 0; i < n; i++)
        {
            var posterior = Normalise([.. alpha[i].Zip(beta[i], (a, b) => a * b)]);
            // Keep the scale of the original probabilities (the top candidates never covered 100 %).
            double mass = states[i].Sum(s => s.Probability);
            var candidates = states[i]
                .Select((s, j) => new ChordCandidate(s.Chord, posterior[j] * mass))
                .OrderByDescending(c => c.Probability)
                .ToList();
            var best = candidates[0].Chord with
            {
                Confidence = ChordConfidence.Of(candidates),
                Candidates = candidates,
            };
            refined.Add(chain[i] with { Chord = best });
        }
        AbsorbShortRuns(refined);
        return refined;
    }

    private double EvidenceExponent(DetectedChord c)
    {
        double reliability = _options.UseStrokeReliability && c.Segment is { } s ? s.Reliability : 1;
        if (_options.ShortSegmentSeconds <= 0) return reliability;
        double ratio = (c.EndSeconds - c.StartSeconds) / _options.ShortSegmentSeconds;
        return Math.Clamp(ratio, _options.MinEvidenceExponent, 1) * reliability;
    }

    /// <summary>
    /// Runs of equal chords (same name without bass) shorter than <see cref="ChordSequenceOptions.MinChordSeconds"/>
    /// take the chord of a neighbouring run when that chord is among their candidates; the most probable such
    /// neighbour wins. Repeats until nothing changes, so a run that grew can absorb the next short one.
    /// </summary>
    private void AbsorbShortRuns(List<DetectedChord> chain)
    {
        if (_options.MinChordSeconds <= 0 || chain.Count < 2) return;
        for (int guard = 0; guard < chain.Count; guard++)
        {
            bool changed = false;
            var runs = new List<(int From, int To)>();
            for (int i = 0; i < chain.Count; i++)
            {
                if (runs.Count > 0 && chain[runs[^1].From].Chord.NameWithoutBass == chain[i].Chord.NameWithoutBass) runs[^1] = (runs[^1].From, i);
                else runs.Add((i, i));
            }
            // Shortest runs first, so the clearest cases are settled before they could absorb anything.
            foreach (var (from, to) in runs.OrderBy(r => chain[r.To].EndSeconds - chain[r.From].StartSeconds))
            {
                double length = chain[to].EndSeconds - chain[from].StartSeconds;
                if (length >= _options.MinChordSeconds) break;

                var neighbours = new List<string>();
                if (from > 0) neighbours.Add(chain[from - 1].Chord.NameWithoutBass);
                if (to < chain.Count - 1) neighbours.Add(chain[to + 1].Chord.NameWithoutBass);
                double Support(string name) => Enumerable.Range(from, to - from + 1)
                    .Sum(i => (chain[i].EndSeconds - chain[i].StartSeconds) *
                              (chain[i].Chord.Candidates.FirstOrDefault(c => c.Chord.NameWithoutBass == name)?.Probability ?? 0));
                var target = neighbours.Where(name => Support(name) > 0).OrderByDescending(Support).FirstOrDefault();
                if (target is null) continue;

                for (int i = from; i <= to; i++) chain[i] = Retarget(chain[i], target);
                changed = true;
                break; // runs changed; rebuild them
            }
            if (!changed) return;
        }
    }

    /// <summary>
    /// <paramref name="chord"/> showing its candidate named <paramref name="name"/> (without bass) instead, which becomes the first
    /// candidate; the confidence follows that candidate's probability. Unchanged when it has no such candidate.
    /// </summary>
    public static DetectedChord Retarget(DetectedChord chord, string name)
    {
        var candidates = chord.Chord.Candidates;
        var chosen = candidates.FirstOrDefault(c => c.Chord.NameWithoutBass == name);
        if (chosen is null) return chord;
        var reordered = (List<ChordCandidate>)[chosen, .. candidates.Where(c => !ReferenceEquals(c, chosen))];
        return chord with { Chord = chosen.Chord with { Confidence = ChordConfidence.Of(reordered), Candidates = reordered } };
    }

    /// <summary>
    /// True when every chord tone belongs to the key's scale (major / natural minor);
    /// in a minor key the major Ⅴ and Ⅴ7 of the harmonic minor count as well.
    /// </summary>
    public static bool IsDiatonic(ChordResult chord, MusicKey key, IReadOnlySet<int> scale)
    {
        if (chord.IsNoChord) return false;
        if (chord.Type!.Intervals.All(i => scale.Contains(PitchClasses.Of(chord.Root + i)))) return true;
        return key.IsMinor && PitchClasses.Of(chord.Root - key.Tonic) == 7 && chord.Type.Symbol is "" or "7";
    }

    private static double[] Normalise(double[] values)
    {
        double sum = values.Sum();
        if (sum <= 0 || double.IsNaN(sum)) return [.. values.Select(_ => 1.0 / values.Length)];
        return [.. values.Select(v => v / sum)];
    }
}
