namespace ChordDetection.Core.Beats;

/// <summary>Where the frame-wise 12-tone strengths (chroma) come from.</summary>
public enum ChromaSource
{
    /// <summary>The pitch model's "sounding" probabilities (88 keys) folded to 12 pitch classes.</summary>
    BasicPitch,

    /// <summary>A log-frequency spectrum of the audio (constant-Q like), for comparison.</summary>
    Cqt,
}

/// <summary>Length of the time unit judged as one chord.</summary>
public enum BeatUnit { Beat, HalfBeat, Bar }

/// <summary>How the stay probability (コードがそのまま続く確率) of a take is decided.</summary>
public enum StayMode
{
    /// <summary><see cref="BeatChordOptions.SelfTransition"/> for every take (the original behaviour).</summary>
    Fixed,

    /// <summary>From how often the most probable chord of a beat differs from the previous beat's.</summary>
    FromChanges,

    /// <summary>Re-estimated from the changes of the Viterbi path (<see cref="BeatChordOptions.StayStartHigh"/>), with <see cref="BeatChordOptions.SelfTransition"/> as a prior.</summary>
    Estimated,
}

/// <summary>Where the bass chroma of a beat comes from.</summary>
public enum BassSourceMode
{
    /// <summary>Basic Pitch's notes in the bass range (the original behaviour).</summary>
    BasicPitch,

    /// <summary>
    /// The audio's power in each semitone band of MIDI 40–55 (FFT 8192 points ≈ 2.7 Hz at 22.05 kHz, hop 1024), folded to
    /// 12 pitch classes, the per-beat median (<see cref="LowBandBass"/>).
    /// </summary>
    LowBandFft,

    /// <summary>The mean of both, each normalised to a sum of 1.</summary>
    Average,
}

/// <summary>Which bass pitch classes earn a chord the bass bonus (<see cref="BeatChordOptions.BassRootBonus"/>).</summary>
public enum BassBonusMode
{
    /// <summary>Only the root's share of the bass chroma (the original behaviour).</summary>
    RootShare,

    /// <summary>
    /// The share of every triad tone in the bass, weighted root 1 &gt; 5th (<see cref="BeatChordOptions.BassFifthWeight"/>) &gt;
    /// 3rd (<see cref="BeatChordOptions.BassThirdWeight"/>); a bass note outside the triad earns nothing.
    /// </summary>
    ChordTones,
}

/// <summary>D1: when the bass bonus (<see cref="BeatChordOptions.BassRootBonus"/>) applies.</summary>
public enum BassGateMode
{
    /// <summary>Always (the original behaviour).</summary>
    Off,

    /// <summary>Only when the low range holds at least <see cref="BeatChordOptions.BassMinRatio"/> of the beat's energy.</summary>
    Ratio,

    /// <summary>Scaled by min(1, low share ÷ <see cref="BeatChordOptions.BassMinRatio"/>) × the bass clarity (top bass pitch class ÷ all).</summary>
    Proportional,
}

/// <summary>D2/D3: how states added for 7th chords or rootless voicings become the 25 output classes.</summary>
public enum ExtraStateMode
{
    /// <summary>(a) The Viterbi runs over every state; the path is then mapped to the output classes.</summary>
    ViterbiThenMap,

    /// <summary>(b) Each beat's probabilities are first summed per output class; the Viterbi runs over the 25 classes.</summary>
    SumThenViterbi,
}

/// <summary>How the attack (鳴り始めの雑音) of each strum is kept out of the chroma.</summary>
public enum AttackMode
{
    /// <summary>
    /// Every frame of the BasicPitch chroma × (1 − <see cref="BeatChordOptions.AttackSuppression"/> × a), a = the frame's
    /// highest onset probability. Falls back to <see cref="Skip"/> for the Cqt chroma (it has no onset probabilities).
    /// </summary>
    Multiply,

    /// <summary>Frames within <see cref="BeatChordOptions.OnsetSkipSeconds"/> after a strong onset are left out.</summary>
    Skip,
}

/// <summary>What the trained brush-stroke detector (<see cref="Signal.BrushClassifier"/>) does.</summary>
public enum BrushDetectorMode
{
    /// <summary>Not used: brush strokes are found by <see cref="Signal.StrokeQuality"/> alone (the original behaviour).</summary>
    Off,

    /// <summary>The spans above its threshold replace those of <see cref="Signal.StrokeQuality"/>.</summary>
    Hard,

    /// <summary>No spans: every frame counts 1 − its probability in the medians of its beat.</summary>
    Soft,
}

/// <summary>
/// Every setting of the beat-wise chord pipeline (<see cref="BeatChordPipeline"/>): chroma, beats, aggregation,
/// chord probabilities and the HMM. Values are starting points measured with tests/ChordDetection.Evaluation.
/// </summary>
public sealed record BeatChordOptions
{
    // ----- A. frame chroma -----

    public ChromaSource Chroma { get; init; } = ChromaSource.BasicPitch;

    /// <summary>Pitches below this MIDI number count <see cref="LowPitchWeight"/> times (the low strings carry the root).</summary>
    public int LowPitchBelow { get; init; } = 52;
    public double LowPitchWeight { get; init; } = 1.2;

    /// <summary>Pitches above this MIDI number count <see cref="HighPitchWeight"/> times (overtones live up there).</summary>
    public int HighPitchAbove { get; init; } = 76;
    public double HighPitchWeight { get; init; } = 0.7;

    /// <summary>
    /// Subtracted from every probability, negatives become 0: max(0, p − Floor). The rest stays continuous (never set to 1).
    /// For Cqt: values below this × the frame's maximum are dropped.
    /// </summary>
    public double Floor { get; init; } = 0.1;

    /// <summary>Only pitches from <see cref="MinMidi"/> to <see cref="MaxMidi"/> count (E2 to E6, the guitar plus a margin).</summary>
    public int MinMidi { get; init; } = 40;
    public int MaxMidi { get; init; } = 88;

    public AttackMode Attack { get; init; } = AttackMode.Multiply;

    /// <summary>k of <see cref="AttackMode.Multiply"/>: frame × max(0, 1 − k × onset). 0 = off, 1 = as specified.</summary>
    public double AttackSuppression { get; init; } = 1.0;

    /// <summary>MIDI range of the bass chroma, the clue for the root.</summary>
    public int BassFrom { get; init; } = 40;
    public int BassTo { get; init; } = 55;

    /// <summary>Filters on the note matrix before folding (F1–F5, <see cref="NoteFilters"/>); all off by default.</summary>
    public NoteFilterOptions Filters { get; init; } = new();

    // ----- B. beats -----

    public BeatUnit Unit { get; init; } = BeatUnit.Beat;

    /// <summary>Beats per bar used with <see cref="BeatUnit.Bar"/> when the beats were estimated.</summary>
    public int DefaultBeatsPerBar { get; init; } = 4;

    /// <summary>Beat tracking: the tempo prior is centred here (BPM) with a spread of <see cref="TempoSpreadOctaves"/>.</summary>
    public double TempoCenterBpm { get; init; } = 120;
    public double TempoSpreadOctaves { get; init; } = 1.0;
    public double MinBpm { get; init; } = 60;
    public double MaxBpm { get; init; } = 200;

    /// <summary>Beat tracking: how strongly beats keep an even spacing (librosa's tightness).</summary>
    public double Tightness { get; init; } = 100;

    // ----- C. aggregation per beat -----

    /// <summary>
    /// <see cref="AttackMode.Skip"/>: frames this long after a strong onset are left out (the attack noise of a strum).
    /// </summary>
    public double OnsetSkipSeconds { get; init; } = 0.04;

    /// <summary>Onset peaks above this quantile of the onset strength count as strong.</summary>
    public double StrongOnsetQuantile { get; init; } = 0.9;

    /// <summary>A beat whose RMS is below this (dBFS) is silent.</summary>
    public double SilenceDb { get; init; } = -45;

    /// <summary>
    /// A beat is silent when the sum of its 12 medians (after <see cref="Floor"/> and the attack suppression) is below this:
    /// the energy of the beat, also when no audio is at hand.
    /// </summary>
    public double SilentEnergy { get; init; } = 0.05;

    /// <summary>Onset peaks above this quantile are tested for brush strokes.</summary>
    public double BrushOnsetQuantile { get; init; } = 0.75;

    /// <summary>A brush stroke is taken to last until the next onset, but at most this long.</summary>
    public double MaxBrushSeconds { get; init; } = 1.0;

    /// <summary>A unit counts as a brush stroke when more than this fraction of it follows onsets judged as brush strokes.</summary>
    public double BrushingMajority { get; init; } = 0.75;

    /// <summary>The trained brush-stroke detector; without its weights file every value behaves as Off.</summary>
    public BrushDetectorMode BrushDetector { get; init; } = BrushDetectorMode.Off;

    // ----- D. chord probabilities -----

    /// <summary>Chord types judged, as <see cref="Chords.ChordCatalog"/> symbols ("" = major, "m" = minor; "7" etc. can be added).</summary>
    public IReadOnlyList<string> ChordTypes { get; init; } = ["", "m"];

    /// <summary>
    /// s: every chord tone of a template also adds its 3rd harmonic (a 5th above) with weight s and its 5th harmonic
    /// (a major 3rd above) with weight s².
    /// </summary>
    public double HarmonicDecay { get; init; } = 0.3;

    /// <summary>Added to a chord's score: the root's share of the bass chroma (0–1) × this.</summary>
    public double BassRootBonus { get; init; } = 0.2;

    /// <summary>Which bass pitch classes count for the bonus; RootShare (default) leaves the result unchanged.</summary>
    public BassBonusMode BassBonus { get; init; } = BassBonusMode.RootShare;

    /// <summary>
    /// γ: the bass chroma is raised to this power before its shares are taken, so the strongest bass note counts more than
    /// the second (1 = the original behaviour).
    /// </summary>
    public double BassSharpness { get; init; } = 1.0;

    /// <summary>Source of the bass chroma; BasicPitch (default) leaves the result unchanged.</summary>
    public BassSourceMode BassSource { get; init; } = BassSourceMode.BasicPitch;

    /// <summary>
    /// A weak key prior on every beat's scores: the key from the whole take's chroma (Krumhansl–Kessler, the two best keys
    /// mixed by their correlations), then <see cref="KeyPriorLambda"/> off chords outside it and half of it off ♭VII, iv,
    /// V/V and V/vi (<see cref="KeyPrior"/>). Off by default.
    /// </summary>
    public bool UseKeyPrior { get; init; } = false;

    /// <summary>λ of <see cref="UseKeyPrior"/>, in score units (cosine similarity).</summary>
    public double KeyPriorLambda { get; init; } = 0.02;

    /// <summary>
    /// Estimated beats replaced by equally spaced ones when they all lie within <see cref="BeatRegularizeMaxDeviation"/> of a beat
    /// from a straight line (<see cref="BeatRegularizer"/>); known beats and recorded grids are never changed. Off by default.
    /// </summary>
    public bool BeatRegularize { get; init; } = false;

    /// <summary>Largest distance from the line, as a share of the beat length, for <see cref="BeatRegularize"/>.</summary>
    public double BeatRegularizeMaxDeviation { get; init; } = 0.2;

    /// <summary>ChordTones: weight of the 5th's share of the bass (the root counts 1).</summary>
    public double BassFifthWeight { get; init; } = 0.5;

    /// <summary>ChordTones: weight of the 3rd's share of the bass.</summary>
    public double BassThirdWeight { get; init; } = 0.25;

    /// <summary>Softmax temperature from scores (cosine similarities, 0–1) to probabilities.</summary>
    public double Temperature { get; init; } = 0.1;

    /// <summary>Score of "no chord" (N): this fixed value, or <see cref="NoChordSilentScore"/> when the beat is silent.</summary>
    public double NoChordScore { get; init; } = 0.3;
    public double NoChordSilentScore { get; init; } = 1.0;

    // ----- D'. root estimation (all off by default; off = the result is unchanged) -----

    /// <summary>D1: when the bass bonus applies (see <see cref="BassGateMode"/>).</summary>
    public BassGateMode BassGate { get; init; } = BassGateMode.Off;

    /// <summary>D1: share of the beat's energy that MIDI <see cref="BassGateFrom"/>–<see cref="BassGateTo"/> must hold.</summary>
    public double BassMinRatio { get; init; } = 0.15;
    public int BassGateFrom { get; init; } = 40;
    public int BassGateTo { get; init; } = 52;

    /// <summary>D2: also judge 7, maj7 and m7 (12 roots each); they are output as major / minor.</summary>
    public bool SeventhChords { get; init; }

    /// <summary>D2/D3: how the added states reach the 25 output classes.</summary>
    public ExtraStateMode ExtraStates { get; init; } = ExtraStateMode.ViterbiThenMap;

    /// <summary>D3: also judge rootless 9th voicings (3rd, 5th, ♭7th, 9th of a root), output as that root's major chord.</summary>
    public bool RootlessNinths { get; init; }

    /// <summary>
    /// D3: prior weight of the rootless states — their probability × this before normalising (= score + temperature × ln(weight)).
    /// Scaling their similarity instead could never let them win: a rootless voicing always holds a triad of another root
    /// (G# B D F# ⊃ B D F#), whose similarity is √3/2 ≈ 0.87.
    /// </summary>
    public double RootlessWeight { get; init; } = 0.8;

    // ----- E. HMM -----

    /// <summary>
    /// Probability that the chord is still the same one beat later (stay); the rest is shared by the other states.
    /// For other units it is converted to their length (per half beat = stay^0.5, per 4/4 bar = stay^4).
    /// Earlier measurement on short synthetic progressions (one chord per bar, two strums plus brush strokes) preferred 0.6;
    /// the value is chosen by the grid search on GuitarSet (tests/ChordDetection.Evaluation --guitarset).
    /// </summary>
    public double SelfTransition { get; init; } = 0.85;

    /// <summary>How the stay probability of a take is decided (<see cref="Beats.StayMode"/>); Fixed = <see cref="SelfTransition"/>.</summary>
    public StayMode Stay { get; init; } = StayMode.Fixed;

    /// <summary>Range of a stay probability decided from the take (per beat).</summary>
    public double StayMin { get; init; } = 0.5;
    public double StayMax { get; init; } = 0.99;

    /// <summary>FromChanges: stay = 1 − this × (share of beats whose most probable chord differs from the previous beat's).</summary>
    public double StayGain { get; init; } = 1.0;

    /// <summary>Estimated: weight of <see cref="SelfTransition"/> as a prior, in beats.</summary>
    public double StayPriorBeats { get; init; } = 8;

    /// <summary>Estimated: the first decoding uses <see cref="SelfTransition"/> (true) or <see cref="StayMin"/> (false).</summary>
    public bool StayStartHigh { get; init; }

    /// <summary>
    /// With the key known (estimated from a first pass), changes to its diatonic chords are <see cref="DiatonicBoost"/> times
    /// as likely (then renormalised). Off by default.
    /// </summary>
    public bool UseKey { get; init; } = false;
    public double DiatonicBoost { get; init; } = 1.5;
}
