using System.Diagnostics;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Chords;
using ChordDetection.Core.Models;
using ChordDetection.Core.Notes;
using ChordDetection.Core.Segmentation;
using ChordDetection.Core.Signal;

namespace ChordDetection.Core;

/// <summary>Result of one analysis. Chords are stored at the detailed level.</summary>
public sealed record ChordAnalysis(
    IReadOnlyList<NoteEvent> Notes,
    IReadOnlyList<DetectedChord> Chords,
    double DurationSeconds)
{
    /// <summary>
    /// Model output the notes were decoded from (final results of Basic Pitch only; null otherwise).
    /// Kept for the diagnostics log, which shows how strongly the model heard notes that never became notes.
    /// </summary>
    public NoteActivations? Activations { get; init; }

    /// <summary>Real time = model time × this (≠ 1 after a tuning correction, see <see cref="ScaleTime"/>).</summary>
    public double ModelTimeFactor { get; init; } = 1;

    /// <summary>Beats the beat-wise pipeline used (known or estimated); null for the note-based pipeline.</summary>
    public BeatTimeline? Beats { get; init; }

    /// <summary>Per-unit details of the beat-wise pipeline (debug CSV); null for the note-based pipeline.</summary>
    public IReadOnlyList<BeatRow>? BeatRows { get; init; }

    /// <summary>Beat-wise pipeline: the stay probability per beat used for this take (decided from it unless fixed); null otherwise.</summary>
    public double? BeatStay { get; init; }

    /// <summary>
    /// Beat-wise pipeline: the kept scores (analysis time), so the change settings can be switched by rerunning only the Viterbi
    /// (<see cref="ChordDetectionService.Redecode"/>); null otherwise.
    /// </summary>
    public BeatScores? BeatScores { get; init; }

    /// <summary>
    /// Every time multiplied by <paramref name="factor"/> (notes, chords, their segments and the duration).
    /// Used after a tuning correction, which analyses the audio slightly stretched.
    /// </summary>
    public ChordAnalysis ScaleTime(double factor)
    {
        if (factor <= 0) throw new ArgumentOutOfRangeException(nameof(factor));
        if (factor == 1) return this;
        return new ChordAnalysis(
            [.. Notes.Select(n => n with { StartSeconds = n.StartSeconds * factor, EndSeconds = n.EndSeconds * factor })],
            [.. Chords.Select(c => c with
            {
                StartSeconds = c.StartSeconds * factor,
                EndSeconds = c.EndSeconds * factor,
                Segment = c.Segment is null ? null! : c.Segment with
                {
                    StartSeconds = c.Segment.StartSeconds * factor,
                    EndSeconds = c.Segment.EndSeconds * factor,
                },
            })],
            DurationSeconds * factor)
        {
            Activations = Activations,
            ModelTimeFactor = ModelTimeFactor * factor,
            Beats = Beats?.ScaleTime(factor),
            BeatRows = BeatRows?.Select(r => r.ScaleTime(factor)).ToList(),
            BeatScores = BeatScores, // kept in analysis time (see ModelTimeFactor)
        };
    }
}

/// <summary>
/// Runs stages 3–6: pitch model → note decoding → segmentation → classification.
/// Stage 7 (display simplification) is applied by the UI with <see cref="ChordSimplifier"/>.
/// </summary>
public sealed class ChordDetectionService
{
    private readonly IPitchModel _model;
    private readonly NoteDecoder _decoder;
    private readonly NoteSegmenter _segmenter;
    private readonly IChordClassifier _classifier;
    private readonly HarmonicFilter? _harmonics;
    private readonly ActivationEvidence? _evidence;
    private readonly StrokeQualityOptions? _quality;
    private readonly BeatChordPipeline? _beats;

    /// <param name="harmonics">Overtone suppression before classification; defaults to <see cref="HarmonicFilter"/> with default options.</param>
    /// <param name="disableHarmonicFilter">True to classify the raw notes (no overtone suppression).</param>
    /// <param name="evidence">
    /// Adds pitches the model heard below the decoder's thresholds (see <see cref="ActivationEvidence"/>); null = notes only.
    /// </param>
    /// <param name="strokeQuality">
    /// Tells brush / mute strokes from pitched ones and merges them into the previous chord (see <see cref="StrokeQuality"/>);
    /// null = every segment is a chord of its own.
    /// </param>
    /// <param name="beats">
    /// The beat-wise pipeline (拍ごと・12 音の強さ・HMM) that decides the chords instead of the note segments; null = note-based.
    /// </param>
    public ChordDetectionService(
        IPitchModel model,
        NoteDecoder? decoder = null,
        NoteSegmenter? segmenter = null,
        IChordClassifier? classifier = null,
        HarmonicFilter? harmonics = null,
        bool disableHarmonicFilter = false,
        ActivationEvidence? evidence = null,
        StrokeQualityOptions? strokeQuality = null,
        BeatChordPipeline? beats = null)
    {
        _evidence = evidence;
        _quality = strokeQuality;
        _beats = beats;
        _model = model ?? throw new ArgumentNullException(nameof(model));
        _decoder = decoder ?? new NoteDecoder();
        _segmenter = segmenter ?? new NoteSegmenter();
        _classifier = classifier ?? new RuleBasedChordClassifier();
        _harmonics = disableHarmonicFilter ? null : harmonics ?? new HarmonicFilter();
    }

    /// <param name="monoAudio">Preprocessed audio (mono, 22,050 Hz).</param>
    public ChordAnalysis Analyze(float[] monoAudio, IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(monoAudio);
        var activations = _model.Predict(monoAudio, progress, cancellationToken);
        cancellationToken.ThrowIfCancellationRequested();

        return AnalyzeActivations(activations, (double)monoAudio.Length / BasicPitchConstants.SampleRate, monoAudio);
    }

    /// <summary>
    /// Streaming version of <see cref="Analyze"/>: mono pieces (22,050 Hz) are fed to the model as they arrive,
    /// and the chords found so far are reported every <paramref name="updateInterval"/>.
    /// The last part of an intermediate result may still change; the returned final result is
    /// identical to <see cref="Analyze"/> on the whole audio.
    /// Intermediate results only re-analyse the last <see cref="TailWindowSeconds"/>, so their cost does not grow
    /// with the length of the performance (see <see cref="UpdateTail"/>).
    /// </summary>
    /// <param name="beatGrid">Tempo and bar 1 recorded with the take, in analysis time (beat-wise pipeline only); null = estimated.</param>
    public ChordAnalysis AnalyzeStreaming(
        IEnumerable<float[]> monoPieces,
        IProgress<ChordAnalysis>? updates = null,
        TimeSpan? updateInterval = null,
        CancellationToken cancellationToken = default,
        Music.BarGrid? beatGrid = null)
    {
        ArgumentNullException.ThrowIfNull(monoPieces);
        if (_model is not IStreamingPitchModel streamingModel)
            return Analyze(monoPieces.SelectMany(p => p).ToArray(), null, cancellationToken);

        var stream = streamingModel.CreateStream();
        var audio = new SampleBuffer(); // the audio is kept for the stroke features (about 88 kB per second)
        var interval = updateInterval ?? TimeSpan.FromSeconds(0.5);
        var clock = Stopwatch.StartNew();
        var lastUpdate = -interval;
        long samples = 0;
        bool changed = false;
        ChordAnalysis? current = null;

        foreach (var piece in monoPieces)
        {
            cancellationToken.ThrowIfCancellationRequested();
            samples += piece.Length;
            if (_quality is { Enabled: true } || _beats is not null) audio.Append(piece);
            changed |= stream.Append(piece, cancellationToken) > 0;
            if (updates is null || !changed || clock.Elapsed - lastUpdate < interval) continue;

            current = _beats is not null
                ? AnalyzeActivations(stream.Activations, (double)stream.FrameCount * BasicPitchConstants.FftHop / BasicPitchConstants.SampleRate, audio.ToArray(), beatGrid)
                : UpdateTail(current, stream, audio);
            updates.Report(current);
            lastUpdate = clock.Elapsed;
            changed = false;
        }

        stream.Complete(cancellationToken);
        return AnalyzeActivations(stream.Activations, (double)samples / BasicPitchConstants.SampleRate, audio.ToArray(), beatGrid);
    }

    /// <summary>Length of model output decoded again for each intermediate streaming result.</summary>
    public const double TailWindowSeconds = 12;

    /// <summary>
    /// Start of the tail window that is only context: chords starting there are kept from the previous result.
    /// Longer than <see cref="NoteSegmenterOptions.RecentNoteSeconds"/> so that notes ringing on from the previous chord
    /// are seen with their real start.
    /// </summary>
    public const double TailContextSeconds = 4;

    /// <summary>
    /// Intermediate streaming result. Chords that started more than about
    /// <see cref="TailWindowSeconds"/> − <see cref="TailContextSeconds"/> ago are kept from <paramref name="previous"/>;
    /// only the tail is decoded and segmented again, so each update costs the same however long the performance is.
    /// The final result is still computed on the whole audio.
    /// </summary>
    private ChordAnalysis UpdateTail(ChordAnalysis? previous, IPitchStream stream, SampleBuffer audio)
    {
        int frameCount = stream.FrameCount;
        double duration = (double)frameCount * BasicPitchConstants.FftHop / BasicPitchConstants.SampleRate;
        int startFrame = frameCount - (int)(TailWindowSeconds * BasicPitchConstants.FramesPerSecond);
        if (previous is null || startFrame <= 0)
            return AnalyzeActivations(stream.Activations, duration, audio.ToArray());

        double cut = BasicPitchConstants.FrameToSeconds(startFrame) + TailContextSeconds;
        var tailActivations = stream.ActivationsFrom(startFrame);
        var tailNotes = _decoder.Decode(tailActivations, startFrame);
        long audioFrom = Math.Max(0, (long)(BasicPitchConstants.FrameToSeconds(startFrame) * BasicPitchConstants.SampleRate));
        var tail = AnalyzeNotes(tailNotes, duration, tailActivations, startFrame, audio.From(audioFrom), audioFrom);

        var chords = previous.Chords.Where(c => c.StartSeconds < cut).ToList();
        var fresh = tail.Chords.Where(c => c.StartSeconds >= cut).ToList();

        // The chord sounding at the cut may have grown since the previous update.
        var across = tail.Chords.FirstOrDefault(c => c.StartSeconds < cut && c.EndSeconds > cut);
        if (chords.Count > 0 && across is not null && across.Chord.Name == chords[^1].Chord.Name)
        {
            double end = fresh.Count > 0 ? Math.Min(across.EndSeconds, fresh[0].StartSeconds) : across.EndSeconds;
            if (end > chords[^1].EndSeconds) chords[^1] = chords[^1] with { EndSeconds = end };
        }
        chords.AddRange(fresh);

        var notes = previous.Notes.Where(n => n.StartSeconds < cut)
            .Concat(tailNotes.Where(n => n.StartSeconds >= cut))
            .ToList();
        return new ChordAnalysis(notes, chords, duration);
    }

    /// <summary>
    /// Stages 4–6 on model output. Streaming analysis uses it for the first seconds and the final result.
    /// </summary>
    /// <param name="monoAudio">
    /// The preprocessed audio the activations came from; used for the stroke features (<see cref="StrokeQuality"/>). null = none.
    /// </param>
    /// <param name="beatGrid">Recorded tempo and bar 1 (analysis time) for the beat-wise pipeline; null = estimated.</param>
    public ChordAnalysis AnalyzeActivations(NoteActivations activations, double durationSeconds, float[]? monoAudio = null,
        Music.BarGrid? beatGrid = null)
    {
        ArgumentNullException.ThrowIfNull(activations);
        if (_beats is not null) return _beats.Analyze(activations, _decoder.Decode(activations), monoAudio ?? [], durationSeconds, beatGrid);
        return AnalyzeNotes(_decoder.Decode(activations), durationSeconds, activations, 0, monoAudio) with { Activations = activations };
    }

    /// <summary>
    /// The beat-wise result again with another change speed (切り替えの速さ), from the scores kept in <paramref name="analysis"/>:
    /// only the Viterbi runs. The result has the same time scale as <paramref name="analysis"/>. Null when this service is not
    /// beat-wise or the analysis has no kept scores (e.g. an intermediate result).
    /// </summary>
    public ChordAnalysis? Redecode(ChordAnalysis analysis, ChangeSpeed speed)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        if (_beats is null || analysis.BeatScores is not { } scores) return null;
        // The take was decided with the scores' own options; the same speed needs no new Viterbi.
        if (ChangeSpeeds.Apply(scores.Options, speed) == scores.Options) return analysis;
        return _beats.Decode(scores, speed).ScaleTime(analysis.ModelTimeFactor);
    }

    /// <summary>Stages 5–6 only. Useful for tests and for re-analysing an exported note list.</summary>
    /// <param name="activations">
    /// Model output the notes came from (starting at frame <paramref name="firstFrame"/>); with it, pitches the model heard
    /// without a note are added to each segment (<see cref="ActivationEvidence"/>). null = notes only.
    /// </param>
    /// <param name="audio">Preprocessed audio starting at sample <paramref name="audioFirstSample"/> of the whole audio (stroke features).</param>
    public ChordAnalysis AnalyzeNotes(IReadOnlyList<NoteEvent> notes, double durationSeconds,
        NoteActivations? activations = null, int firstFrame = 0, ReadOnlyMemory<float> audio = default, long audioFirstSample = 0)
    {
        var (minBin, maxBin) = _decoder.PitchBinRange;
        var segments = MeasureStrokes(_segmenter.Segment(notes), activations, firstFrame, audio, audioFirstSample, minBin, maxBin);
        var chords = new List<DetectedChord>(segments.Count);
        foreach (var (segment, noChord) in segments)
        {
            if (noChord)
            {
                chords.Add(new DetectedChord(segment.StartSeconds, segment.EndSeconds, ChordResult.NoChord, segment));
                continue;
            }
            var s = segment;
            if (_evidence is not null && activations is not null)
            {
                double scale = _quality is { WeightEvidence: true } ? s.Reliability : 1;
                s = _evidence.Augment(s, activations, firstFrame, minBin, maxBin, scale);
            }
            chords.Add(new DetectedChord(s.StartSeconds, s.EndSeconds, _classifier.Classify(PitchClassProfile.FromSegment(s, _harmonics)), s));
        }
        return new ChordAnalysis(notes, chords, durationSeconds);
    }

    /// <summary>
    /// Measures every segment (<see cref="StrokeQuality"/>) and, with <see cref="StrokeQualityOptions.MergeSegments"/>,
    /// lets brush / mute strokes continue the previous segment instead of starting a chord of their own. A brush stroke
    /// at the start (or after a silence) becomes N.C. Without measurement the segments are returned unchanged.
    /// </summary>
    private List<(NoteSegment Segment, bool NoChord)> MeasureStrokes(IReadOnlyList<NoteSegment> segments,
        NoteActivations? activations, int firstFrame, ReadOnlyMemory<float> audio, long audioFirstSample, int minBin, int maxBin)
    {
        var result = new List<(NoteSegment, bool)>(segments.Count);
        if (_quality is not { Enabled: true } o || (activations is null && audio.IsEmpty))
        {
            result.AddRange(segments.Select(s => (s, false)));
            return result;
        }

        var quality = new StrokeQuality(o); // own work buffers: analyses may run on several threads
        foreach (var s in segments)
        {
            var measured = s with
            {
                Quality = quality.Measure(s.StartSeconds, s.EndSeconds, audio.Span, audioFirstSample, activations, firstFrame, minBin, maxBin),
            };
            if (!o.MergeSegments || measured.Reliability >= o.MergeBelow)
            {
                result.Add((measured, false));
                continue;
            }
            if (result.Count > 0 && measured.StartSeconds - result[^1].Item1.EndSeconds <= o.MergeMaxGapSeconds)
            {
                // The previous chord (or N.C.) goes on; its notes are not changed.
                var (previous, noChord) = result[^1];
                result[^1] = (previous with { EndSeconds = Math.Max(previous.EndSeconds, measured.EndSeconds) }, noChord);
            }
            else
            {
                result.Add((measured, true));
            }
        }
        return result;
    }

    /// <summary>Audio kept during streaming analysis (grows by doubling).</summary>
    private sealed class SampleBuffer
    {
        private float[] _data = new float[BasicPitchConstants.SampleRate * 4];
        private int _count;

        public void Append(float[] samples)
        {
            if (_count + samples.Length > _data.Length) Array.Resize(ref _data, Math.Max(_data.Length * 2, _count + samples.Length));
            samples.CopyTo(_data, _count);
            _count += samples.Length;
        }

        public float[] ToArray() => _data[.._count];

        public ReadOnlyMemory<float> From(long sample) => _data.AsMemory((int)Math.Min(sample, _count), _count - (int)Math.Min(sample, _count));
    }
}
