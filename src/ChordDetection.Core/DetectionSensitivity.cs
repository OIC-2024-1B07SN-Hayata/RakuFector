using ChordDetection.Core.Beats;
using ChordDetection.Core.Chords;
using ChordDetection.Core.Notes;
using ChordDetection.Core.Segmentation;
using ChordDetection.Core.Signal;

namespace ChordDetection.Core;

/// <summary>How readily sounds are taken as notes (検出の感度).</summary>
public enum DetectionSensitivity
{
    /// <summary>厳しめ: fewer, surer notes. For noisy recordings or when too many notes are found.</summary>
    Strict,

    /// <summary>標準: clean or lightly driven guitar.</summary>
    Normal,

    /// <summary>緩め: distorted / quiet playing, where the played notes come out weak (the former 音作りした音).</summary>
    Loose,
}

/// <summary>Which route decides the chords.</summary>
public enum DetectionPipeline
{
    /// <summary>ストロークごと: notes are decoded, segmented at every strum and scored (the original route).</summary>
    Notes,

    /// <summary>拍ごと: 12-tone strengths per beat and a Viterbi over the take (<see cref="BeatChordPipeline"/>).</summary>
    Beats,
}

/// <summary>Option sets of every stage for each <see cref="DetectionSensitivity"/>.</summary>
public static class DetectionProfiles
{
    /// <summary>
    /// Lowest frequency kept in every profile: removes distortion difference tones and hum below E2 (82 Hz)
    /// that would otherwise become the bass. Drop D (D2 = 73 Hz) is cut as well.
    /// </summary>
    public const double LowCutHz = 78;

    public static NoteDecoderOptions Decoder(DetectionSensitivity sensitivity) => sensitivity switch
    {
        // The former 標準 thresholds and nothing above E5 (1st string, 12th fret), so high overtones do not become notes.
        // Measured on the reference set (tests/ChordDetection.Evaluation): turning off the melodia trick and guessed
        // onsets, or raising the thresholds to 0.7 / 0.5, lost a whole chord tone in more than half of the chords
        // (11 of 25 correct, many N.C.), so strictness comes from the later stages instead.
        DetectionSensitivity.Strict => new NoteDecoderOptions
        {
            FrameThreshold = 0.4,
            MinFrequencyHz = LowCutHz,
            MaxFrequencyHz = 700,
        },
        DetectionSensitivity.Loose => NoteDecoderOptions.ToneShaped with { MinFrequencyHz = LowCutHz },
        // Frame 0.3 (was 0.4): the model often hears soft strings at 0.3–0.4 (the top-string 7th of G7 in the reference
        // set, the B of a real recording), which then never became notes.
        _ => new NoteDecoderOptions { FrameThreshold = 0.3, MinFrequencyHz = LowCutHz },
    };

    public static NoteSegmenterOptions Segmenter(DetectionSensitivity sensitivity) => sensitivity switch
    {
        // The previous chord ringing on counts less. Quiet notes are kept as in 標準 (0.4): at 0.5 a softly played
        // inner string (the B of A B D) was dropped; the stricter thresholds above already keep noise out.
        DetectionSensitivity.Strict => new NoteSegmenterOptions { MinAmplitude = 0.4, SustainedNoteWeight = 0.15 },
        DetectionSensitivity.Loose => NoteSegmenterOptions.ToneShaped,
        _ => new NoteSegmenterOptions { MinAmplitude = 0.3 },
    };

    /// <summary>
    /// The 3rd (major / minor) and the 7th count 1.2 times as much as the root and the 5th. Measured with --tune roles:
    /// this raised the probability of the right chord in every profile (標準 83 → 86 %); lowering the 5th
    /// (0.6–0.8) lowered it instead, because the 5th is usually played and helps tell chords apart.
    /// </summary>
    public static ToneRoleWeights Roles { get; } = new() { Third = 1.2, Seventh = 1.2 };

    public static ChordScoringOptions Scoring(DetectionSensitivity sensitivity) => sensitivity switch
    {
        // A pitch class must reach 20 % of the strongest one to count, so faint notes do not change the chord.
        // (25 % also dropped real chord tones: F → F5, D7 → D, B7 → N.C. on the reference set.)
        DetectionSensitivity.Strict => new ChordScoringOptions { PresenceThreshold = 0.20, Roles = Roles },
        // 10 % (was 15 %): a softly played chord tone (the 7th of G7) reaches about 10–15 % of the strongest note.
        _ => new ChordScoringOptions { PresenceThreshold = 0.10, Roles = Roles },
    };

    /// <summary>
    /// How much pitches heard by the model without becoming notes count (see <see cref="ActivationEvidence"/>).
    /// Measured (tests/ChordDetection.Evaluation --tune evidence): weight 0.5 from a mean of 0.15 brought back the maj7
    /// of Cmaj7 / Fmaj7 in 緩め (23 → 25 of 25) and kept 標準 at 25 of 25; from 0.10 at weight 0.8 or more,
    /// faint pitches flooded every chord (標準 14 of 25), so the floor stays at 0.15.
    /// </summary>
    public static ActivationEvidenceOptions Evidence(DetectionSensitivity sensitivity) => new() { Weight = 0.5, MinMeanActivation = 0.15 };

    /// <summary>
    /// Telling brush / mute strokes from pitched strokes (<see cref="StrokeQuality"/>). Distorted guitar (緩め) gives real chords
    /// low model probabilities (0.2–0.4) and a flat spectrum, so there those two features only count far lower.
    /// </summary>
    public static StrokeQualityOptions StrokeQuality(DetectionSensitivity sensitivity) => sensitivity switch
    {
        DetectionSensitivity.Loose => new StrokeQualityOptions
        {
            OnsetPeakClean = 0.35, OnsetPeakNoisy = 0.15,
            FlatnessClean = 0.40, FlatnessNoisy = 0.60,
        },
        _ => new StrokeQualityOptions(),
    };

    /// <summary>
    /// Settings of the beat-wise pipeline: the recommended values (harmonic decay 0.1, bass bonus 0.6, temperature 0.05) with the
    /// weak key prior (λ = 0.03) and the change speed ふつう (κ = 0.333, a fixed stay from κ; <see cref="ChangeSpeeds"/>), so the
    /// other change speeds only rerun the Viterbi. Distorted guitar (緩め) gives its notes lower probabilities, so the floor is lower.
    /// </summary>
    public static BeatChordOptions Beats(DetectionSensitivity sensitivity) =>
        ChangeSpeeds.Apply(BeatsLegacy(sensitivity) with
        {
            HarmonicDecay = 0.1,
            BassRootBonus = 0.6,
            Temperature = 0.05,
            UseKeyPrior = true,
            KeyPriorLambda = ChangeSpeeds.KeyPriorLambda,
        }, ChangeSpeed.Normal);

    /// <summary>The settings of the beat-wise pipeline before the recommended values (temperature 0.1, stay 0.85); for comparisons.</summary>
    public static BeatChordOptions BeatsLegacy(DetectionSensitivity sensitivity) => sensitivity switch
    {
        DetectionSensitivity.Loose => new BeatChordOptions { Floor = 0.05 },
        DetectionSensitivity.Strict => new BeatChordOptions { Floor = 0.15 },
        _ => new BeatChordOptions(),
    };

    /// <summary>A detection service for <paramref name="sensitivity"/> sharing one pitch model.</summary>
    /// <param name="pipeline">Route deciding the chords; the note decoder still runs for the detected notes and diagnostics.</param>
    public static ChordDetectionService CreateService(IPitchModel model, DetectionSensitivity sensitivity, ChordCatalog? catalog = null,
        DetectionPipeline pipeline = DetectionPipeline.Notes) =>
        new(model,
            decoder: new NoteDecoder(Decoder(sensitivity)),
            segmenter: new NoteSegmenter(Segmenter(sensitivity)),
            classifier: new RuleBasedChordClassifier(catalog, Scoring(sensitivity)),
            evidence: new ActivationEvidence(Evidence(sensitivity)),
            strokeQuality: StrokeQuality(sensitivity),
            beats: pipeline == DetectionPipeline.Beats ? new BeatChordPipeline(Beats(sensitivity), catalog, StrokeQuality(sensitivity)) : null);
}
