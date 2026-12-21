using ChordDetection.Core.Chords;
using ChordDetection.Core.Keys;
using ChordDetection.Core.Models;
using ChordDetection.Core.Music;
using ChordDetection.Core.Segmentation;
using ChordDetection.Core.Signal;

namespace ChordDetection.Core.Beats;

/// <summary>One unit of the beat-wise analysis, for the debug CSV.</summary>
/// <param name="BassTop">Strongest pitch class name of the bass chroma ("" when none).</param>
public sealed record BeatRow(int Index, double Start, double End, double[] Chroma, double[] Bass, bool IsSilent, bool IsBrushing,
    string Top1, double Top1Probability, string Top2, double Top2Probability, string FinalChord)
{
    public string BassTop { get; init; } = "";
    public string Top3 { get; init; } = "";
    public double Top3Probability { get; init; }

    public BeatRow ScaleTime(double factor) => this with { Start = Start * factor, End = End * factor };

    public const string CsvHeader =
        "beat_index,start_sec,end_sec,chroma_0,chroma_1,chroma_2,chroma_3,chroma_4,chroma_5,chroma_6,chroma_7,chroma_8,chroma_9,chroma_10,chroma_11," +
        "bass_0,bass_1,bass_2,bass_3,bass_4,bass_5,bass_6,bass_7,bass_8,bass_9,bass_10,bass_11,bass_top,is_silent,is_brushing," +
        "top1,top1_prob,top2,top2_prob,top3,top3_prob,final_chord";

    public string ToCsv()
    {
        static string F(double v) => v.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture);
        return string.Join(",", [Index.ToString(System.Globalization.CultureInfo.InvariantCulture), F(Start), F(End),
            .. Chroma.Select(F), .. Bass.Select(F), BassTop, IsSilent ? "1" : "0", IsBrushing ? "1" : "0",
            Top1, F(Top1Probability), Top2, F(Top2Probability), Top3, F(Top3Probability), FinalChord]);
    }
}

/// <summary>
/// What the beat-wise pipeline finds before the chords are judged: onsets, beats, units and brush strokes.
/// It depends on the audio and on the beat / brush settings only, so a parameter search can compute it once per take.
/// </summary>
public sealed record BeatContext(OnsetEnvelope? Onsets, BeatTimeline Beats, List<(double Start, double End)> Units,
    List<(double Start, double End)> Brushes)
{
    /// <summary><see cref="BrushDetectorMode.Soft"/>: the brush-stroke probability over time (<see cref="Brushes"/> is empty then); null otherwise.</summary>
    public BrushCurve? BrushCurve { get; init; }
}

/// <summary>
/// The scores of a take (stages A, C, D of <see cref="BeatChordPipeline"/>): the options they were made with, the context,
/// the per-beat features and the probability of every scorer state. Kept so that only the Viterbi is rerun when the change
/// settings are switched. Times are in analysis (model) time.
/// </summary>
public sealed record BeatScores(BeatChordOptions Options, BeatContext Context, List<BeatFeature> Features, List<double[]> StateProbabilities,
    NoteActivations? Activations, IReadOnlyList<NoteEvent> Notes, double DurationSeconds);

/// <summary>
/// The beat-wise chord pipeline (拍ごと・12 音の強さ・HMM), a second route next to the note-based one:
/// frame chroma (A) → beats (B) → median per beat (C) → probability of every chord (D) → Viterbi over the take (E).
/// No notes are decoded for the decision, so faint noise and overtones keep their small weight, and each beat is judged
/// from all its frames instead of each strum on its own. Returns the same <see cref="ChordAnalysis"/> as the old route.
/// </summary>
public sealed class BeatChordPipeline
{
    private readonly BeatChordScorer _scorer;
    private readonly KeyEstimator _keys = new();

    /// <param name="strokes">Brush-stroke detection for the beat marks; null = none.</param>
    public BeatChordPipeline(BeatChordOptions? options = null, ChordCatalog? catalog = null, StrokeQualityOptions? strokes = null)
    {
        Options = options ?? new BeatChordOptions();
        _scorer = new BeatChordScorer(Options, catalog);
        StrokeOptions = strokes;
    }

    public BeatChordOptions Options { get; }

    public StrokeQualityOptions? StrokeOptions { get; }

    /// <summary>Weights of <see cref="BeatChordOptions.BrushDetector"/>; null = the app's own (<see cref="BrushClassifier.Default"/>).</summary>
    public BrushClassifier? BrushWeights { get; init; }

    public IReadOnlyList<BeatChordState> States => _scorer.States;

    /// <param name="activations">Model output (needed for the BasicPitch chroma; optional for Cqt).</param>
    /// <param name="notes">Decoded notes, only kept in the result for the diagnostics.</param>
    /// <param name="audio">Preprocessed audio (silence, onsets, brush strokes, Cqt chroma); empty = model output only.</param>
    /// <param name="knownGrid">Tempo and bar 1 recorded with the take (in analysis time); null = beats are estimated.</param>
    /// <param name="knownBeats">Beat times known otherwise (e.g. annotations); used before <paramref name="knownGrid"/>.</param>
    public ChordAnalysis Analyze(NoteActivations? activations, IReadOnlyList<NoteEvent> notes, float[] audio, double durationSeconds,
        BarGrid? knownGrid = null, BeatTimeline? knownBeats = null) =>
        Decide(Prepare(activations, audio, durationSeconds, knownGrid, knownBeats), activations, notes, audio, durationSeconds);

    /// <summary>
    /// Stage B and the brush strokes: beats in priority order (known beats → recorded grid → estimated), the units and
    /// the brush-stroke spans.
    /// </summary>
    public BeatContext Prepare(NoteActivations? activations, float[] audio, double durationSeconds,
        BarGrid? knownGrid = null, BeatTimeline? knownBeats = null)
    {
        audio ??= [];
        var o = Options;
        var onsets = audio.Length > 0 ? OnsetEnvelope.FromAudio(audio)
            : activations is not null ? OnsetEnvelope.FromActivations(activations) : null;
        var beats = knownBeats
            ?? (knownGrid is not null ? BeatTimeline.FromBarGrid(knownGrid, durationSeconds)
            : onsets is not null ? Regularized(BeatTracker.Track(onsets, durationSeconds, o), o)
            : new BeatTimeline([], o.TempoCenterBpm, o.DefaultBeatsPerBar, 0, Estimated: true));
        var units = beats.Units(o.Unit, durationSeconds);
        if (o.BrushDetector != BrushDetectorMode.Off && activations is not null && audio.Length > 0 && (BrushWeights ?? BrushClassifier.Default) is { } detector)
        {
            var curve = detector.Detect(activations, audio);
            return o.BrushDetector == BrushDetectorMode.Hard
                ? new BeatContext(onsets, beats, units, curve.Spans(detector.Threshold))
                : new BeatContext(onsets, beats, units, []) { BrushCurve = curve };
        }
        var strokes = StrokeOptions is { Enabled: true } so ? new StrokeQuality(so) : null;
        var brushes = BeatAggregator.BrushStrokes(onsets, audio, activations, strokes, units.Count > 0 ? units[^1].End : 0, o);
        return new BeatContext(onsets, beats, units, brushes);
    }

    private static BeatTimeline Regularized(BeatTimeline t, BeatChordOptions o) =>
        o.BeatRegularize ? BeatRegularizer.Apply(t, o.BeatRegularizeMaxDeviation) : t;

    /// <summary>
    /// The states the Viterbi runs on: the 25 output classes when D2 / D3 states are summed first
    /// (<see cref="ExtraStateMode.SumThenViterbi"/>, so the change cost κ stays the same), otherwise every scorer state.
    /// </summary>
    public static IReadOnlyList<BeatChordState> ViterbiStatesOf(BeatChordScorer scorer, BeatChordOptions o) =>
        scorer.HasExtraStates && o.ExtraStates == ExtraStateMode.SumThenViterbi ? scorer.OutputStates : scorer.States;

    /// <summary>Stages A, C, D and E on a prepared take (<see cref="Prepare"/>, which may have used other chord settings).</summary>
    public ChordAnalysis Decide(BeatContext context, NoteActivations? activations, IReadOnlyList<NoteEvent> notes, float[] audio,
        double durationSeconds) => Decode(Score(context, activations, notes, audio, durationSeconds));

    /// <summary>
    /// Stages A, C and D: the per-beat features and the probability of every state, kept so that the change settings
    /// (<see cref="ChangeSpeed"/>) can be switched by rerunning only the Viterbi (<see cref="Decode"/>).
    /// </summary>
    public BeatScores Score(BeatContext context, NoteActivations? activations, IReadOnlyList<NoteEvent> notes, float[] audio,
        double durationSeconds)
    {
        ArgumentNullException.ThrowIfNull(context);
        audio ??= [];
        var o = Options;
        var frames = o.Chroma == ChromaSource.Cqt && audio.Length > 0 ? FrameChroma.FromAudio(audio, o)
            : activations is null ? ChromaFrames.Empty
            : o.Filters.AnyEnabled ? FilteredChroma(activations, context, o, null)
            : FrameChroma.FromActivations(activations, o);
        var features = BeatAggregator.AggregateWeighted(frames, context.Units, context.Onsets, audio, context.Brushes,
            context.BrushCurve?.Weights(frames.Times), o);
        if (o.BassSource != BassSourceMode.BasicPitch && audio.Length > 0)
            features = LowBandBass.Apply(features, audio, BasicPitchConstants.SampleRate, o.BassSource);
        return new BeatScores(o, context, features, StateProbabilities(features, o), activations, notes, durationSeconds);
    }

    /// <summary>The probability of every scorer state per beat, with the key prior when it is on.</summary>
    private List<double[]> StateProbabilities(List<BeatFeature> features, BeatChordOptions o)
    {
        var penalty = o.UseKeyPrior ? KeyPrior.Penalties(features, _scorer, o.KeyPriorLambda) : null;
        return [.. features.Select(f => _scorer.Probabilities(f, penalty))];
    }

    /// <summary>Stage E on kept scores with a change speed applied to the scores' own options (<see cref="ChangeSpeeds.Apply"/>).</summary>
    public ChordAnalysis Decode(BeatScores scores, ChangeSpeed speed)
    {
        ArgumentNullException.ThrowIfNull(scores);
        return Decode(scores, ChangeSpeeds.Apply(scores.Options, speed));
    }

    /// <summary>
    /// Stage E on kept scores. <paramref name="options"/> (default: the scores' own) may differ from them only in the stay
    /// settings and the key prior: the probabilities are reused, or recomputed from the kept features when the key prior differs.
    /// The result is the same as <see cref="Decide"/> with those options.
    /// </summary>
    public ChordAnalysis Decode(BeatScores scores, BeatChordOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(scores);
        var o = options ?? scores.Options;
        var same = o with
        {
            Stay = scores.Options.Stay, SelfTransition = scores.Options.SelfTransition, StayGain = scores.Options.StayGain,
            StayPriorBeats = scores.Options.StayPriorBeats, StayStartHigh = scores.Options.StayStartHigh,
            UseKeyPrior = scores.Options.UseKeyPrior, KeyPriorLambda = scores.Options.KeyPriorLambda,
        };
        if (same != scores.Options) throw new ArgumentException("Only the stay settings and the key prior may differ from the scores' options.", nameof(options));
        var features = scores.Features;
        bool keyPriorChanged = o.UseKeyPrior != scores.Options.UseKeyPrior || (o.UseKeyPrior && o.KeyPriorLambda != scores.Options.KeyPriorLambda);
        var stateProbabilities = keyPriorChanged ? StateProbabilities(features, o) : scores.StateProbabilities;
        var beats = scores.Context.Beats;

        // D2 / D3 add states shown as major / minor: (b) sums them per output class before the Viterbi, (a) maps the path after it.
        var viterbiStates = ViterbiStatesOf(_scorer, o);
        bool sumFirst = !ReferenceEquals(viterbiStates, _scorer.States);
        var probabilities = _scorer.HasExtraStates ? stateProbabilities.Select(_scorer.ToOutput).ToList() : stateProbabilities;
        var viterbiInput = sumFirst ? probabilities : stateProbabilities;

        // The stay probability (per beat, fixed or decided from this take), then converted to the unit's length.
        double stay = StayOf(_scorer, features, probabilities, o);
        double beatsPerUnit = o.Unit switch { BeatUnit.HalfBeat => 0.5, BeatUnit.Bar => beats.BeatsPerBar, _ => 1.0 };
        o = o with { SelfTransition = Math.Pow(stay, beatsPerUnit) };
        int[] ToOutputPath(int[] p) => sumFirst || !_scorer.HasExtraStates ? p : [.. p.Select(i => States[i].OutputIndex)];

        // Viterbi once; with UseKey, the key from that result, then once more favouring the key's chords.
        // The key does not depend on the display segments, so the first pass makes none when a second one may follow.
        var path = ToOutputPath(BeatChordViterbi.Decode(viterbiInput, viterbiStates, o));
        var chords = ToChords(features, probabilities, path, o.UseKey ? null : scores.Notes);
        if (o.UseKey)
        {
            if (_keys.Estimate(new ChordAnalysis(scores.Notes, chords, scores.DurationSeconds)) is { } key)
                path = ToOutputPath(BeatChordViterbi.Decode(viterbiInput, viterbiStates, o, key.Key));
            chords = ToChords(features, probabilities, path, scores.Notes);
        }
        var shown = _scorer.OutputStates;

        var rows = features.Select((f, i) =>
        {
            var order = Enumerable.Range(0, shown.Count).OrderByDescending(s => probabilities[i][s]).ToList();
            string bassTop = f.Bass.Sum() > 0 ? PitchClasses.Name(Array.IndexOf(f.Bass, f.Bass.Max())) : "";
            return new BeatRow(i, f.Start, f.End, f.Chroma, f.Bass, f.IsSilent, f.IsBrushing,
                shown[order[0]].Name, probabilities[i][order[0]], shown[order[1]].Name, probabilities[i][order[1]], shown[path[i]].Name)
            {
                BassTop = bassTop,
                Top3 = shown[order[2]].Name,
                Top3Probability = probabilities[i][order[2]],
            };
        }).ToList();
        return new ChordAnalysis(scores.Notes, chords, scores.DurationSeconds)
        {
            Activations = scores.Activations, Beats = beats, BeatRows = rows, BeatStay = stay, BeatScores = scores,
        };
    }

    /// <summary>
    /// The stay probability per beat for a take (<see cref="BeatChordOptions.Stay"/>), judged on the output classes
    /// (<paramref name="outputProbabilities"/>) so a change between C and C7 does not count; brush-stroke and silent units do not count.
    /// </summary>
    public static double StayOf(BeatChordScorer scorer, IReadOnlyList<BeatFeature> features, IReadOnlyList<double[]> outputProbabilities,
        BeatChordOptions o) =>
        o.Stay == StayMode.Fixed ? o.SelfTransition
            : BeatChordViterbi.StayFor(outputProbabilities, scorer.OutputStates, o, [.. features.Select(f => !f.IsBrushing && !f.IsSilent)]);

    /// <summary>
    /// The BasicPitch chroma through the note filters: note matrix → <see cref="NoteFilters.Apply"/> → folding.
    /// Without enabled filters this equals <see cref="FrameChroma.FromActivations"/>.
    /// </summary>
    public static ChromaFrames FilteredChroma(NoteActivations activations, BeatContext context, BeatChordOptions o, NoteFilterTrace? trace)
    {
        var m = FrameChroma.NoteMatrix(activations, o);
        NoteFilters.Apply(m, activations, context.Units, o.Filters, trace);
        return FrameChroma.FromNoteMatrix(m, o);
    }

    /// <summary>Runs of equal states → chords; each with the mean probability of its units and their averaged candidates.</summary>
    /// <remarks><paramref name="notes"/> null: no display segments.</remarks>
    private List<DetectedChord> ToChords(List<BeatFeature> features, List<double[]> probabilities, int[] path, IReadOnlyList<NoteEvent>? notes)
    {
        var chords = new List<DetectedChord>();
        int from = 0;
        for (int i = 1; i <= path.Length; i++)
        {
            if (i < path.Length && path[i] == path[from]) continue;
            chords.Add(MakeChord(features, probabilities, path[from], from, i, notes));
            from = i;
        }
        return chords;
    }

    private DetectedChord MakeChord(List<BeatFeature> features, List<double[]> probabilities, int state, int from, int to,
        IReadOnlyList<NoteEvent>? notes)
    {
        var shownStates = _scorer.OutputStates; // probabilities and the path are per output class here
        double start = features[from].Start, end = features[to - 1].End;
        var mean = new double[shownStates.Count];
        for (int i = from; i < to; i++)
            for (int s = 0; s < shownStates.Count; s++) mean[s] += probabilities[i][s] / (to - from);
        var segment = notes is null ? null! : DisplaySegment(features, from, to, notes); // null only in a pass that is thrown away

        var st = shownStates[state];
        if (st.IsNoChord) return new DetectedChord(start, end, ChordResult.NoChord, segment);

        // Candidates: the chords by averaged probability, the chosen one first (its confidence = its mean probability).
        var candidates = Enumerable.Range(0, shownStates.Count)
            .Where(s => !shownStates[s].IsNoChord)
            .OrderByDescending(s => s == state ? double.MaxValue : mean[s])
            .Take(8)
            .Select(s => new ChordCandidate(shownStates[s].Chord with { Score = mean[s] }, mean[s]))
            .ToList();
        var chord = st.Chord with { Score = mean[state], Confidence = ChordConfidence.Of(candidates), Candidates = candidates };
        return new DetectedChord(start, end, chord, segment);
    }

    /// <summary>
    /// The segment shown as the chord's detected notes; it plays no part in the chord's name. Only the beats that are neither
    /// brush strokes nor silent count, each by its length × <see cref="BeatFeature.FrameWeight"/> (which is below 1 for the
    /// brush-like frames of the soft brush detector, 1 otherwise):
    /// the notes are the decoded notes (real octaves) sounding in those beats, weighted by their amplitude and the time they
    /// sound there, with <see cref="SegmentNote.Coverage"/> = the weighted share of those beats they sound in;
    /// the bass is the strongest pitch class of the beats' bass chroma, an octave below middle C.
    /// When no beat counts (a run of brush strokes kept on the previous chord), there are no notes and no bass.
    /// </summary>
    public static NoteSegment DisplaySegment(IReadOnlyList<BeatFeature> features, int from, int to, IReadOnlyList<NoteEvent> notes)
    {
        ArgumentNullException.ThrowIfNull(features);
        ArgumentNullException.ThrowIfNull(notes);
        double start = features[from].Start, end = features[to - 1].End;
        var bass = new double[12];
        var weight = new Dictionary<int, double>();
        var sounding = new Dictionary<int, double>();
        double total = 0;
        var near = notes.Where(n => n.EndSeconds > start && n.StartSeconds < end).GroupBy(n => n.Pitch).ToList();
        for (int i = from; i < to; i++)
        {
            var f = features[i];
            double length = f.End - f.Start;
            if (f.IsBrushing || f.IsSilent || length <= 0 || f.FrameWeight <= 0) continue;
            double w = length * f.FrameWeight;
            total += w;
            for (int pc = 0; pc < 12; pc++) bass[pc] += w * f.Bass[pc];
            // A note sounds in the beat when it covers a tenth of a second of it (or half of a shorter beat).
            double enough = Math.Min(0.1, length / 2);
            foreach (var pitch in near)
            {
                double overlap = 0, strength = 0;
                foreach (var n in pitch)
                {
                    double o = Math.Min(n.EndSeconds, f.End) - Math.Max(n.StartSeconds, f.Start);
                    if (o <= 0) continue;
                    overlap += o;
                    strength += o * n.Amplitude;
                }
                if (overlap <= 0) continue;
                weight[pitch.Key] = weight.GetValueOrDefault(pitch.Key) + f.FrameWeight * strength;
                if (overlap >= enough) sounding[pitch.Key] = sounding.GetValueOrDefault(pitch.Key) + w;
            }
        }
        if (total <= 0) return new NoteSegment(start, end, [], null);
        var shown = weight.OrderBy(p => p.Key)
            .Select(p => new SegmentNote(p.Key, p.Value, Math.Min(1, sounding.GetValueOrDefault(p.Key) / total))).ToList();
        int? bassPitch = bass.Sum() > 0 ? 48 + Array.IndexOf(bass, bass.Max()) : null;
        return new NoteSegment(start, end, shown, bassPitch);
    }
}
