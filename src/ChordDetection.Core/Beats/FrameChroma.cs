using ChordDetection.Core.Models;
using ChordDetection.Core.Signal;

namespace ChordDetection.Core.Beats;

/// <summary>12-tone strengths per frame: <see cref="Chroma"/> (all pitches) and <see cref="Bass"/> (the bass range only).</summary>
/// <param name="Times">Time of every frame (s).</param>
/// <param name="Chroma">Frame-major, 12 values per frame.</param>
/// <param name="Bass">Frame-major, 12 values per frame.</param>
public sealed record ChromaFrames(double[] Times, double[] Chroma, double[] Bass)
{
    public int Count => Times.Length;

    /// <summary>Per frame: the unweighted strength of MIDI <see cref="BeatChordOptions.BassGateFrom"/>–<see cref="BeatChordOptions.BassGateTo"/> (D1); null = unknown.</summary>
    public double[]? LowEnergy { get; init; }

    /// <summary>Per frame: the unweighted strength of every pitch (D1); null = unknown.</summary>
    public double[]? TotalEnergy { get; init; }

    public static ChromaFrames Empty { get; } = new([], [], []);
}

/// <summary>Stage A of the beat-wise pipeline: frame chroma from the pitch model or from the audio.</summary>
public static class FrameChroma
{
    private const int Bins = BasicPitchConstants.NoteBins;

    /// <summary>
    /// Folds the model's "sounding" probabilities (frame × 88 keys, MIDI 21–108) to 12 pitch classes:
    /// <list type="number">
    /// <item>max(0, p − <see cref="BeatChordOptions.Floor"/>): faint values vanish, the rest keeps its strength (no on/off decision);</item>
    /// <item>only MIDI <see cref="BeatChordOptions.MinMidi"/>–<see cref="BeatChordOptions.MaxMidi"/>;</item>
    /// <item>with <see cref="AttackMode.Multiply"/>, the frame × max(0, 1 − k × a), a = its highest onset probability;</item>
    /// <item>low pitches weigh more, high ones less (<see cref="BeatChordOptions.LowPitchWeight"/>, <see cref="BeatChordOptions.HighPitchWeight"/>).</item>
    /// </list>
    /// The bass chroma takes MIDI <see cref="BeatChordOptions.BassFrom"/>–<see cref="BeatChordOptions.BassTo"/> after steps 1 and 3, unweighted.
    /// </summary>
    public static ChromaFrames FromActivations(NoteActivations activations, BeatChordOptions options)
    {
        ArgumentNullException.ThrowIfNull(activations);
        int n = activations.FrameCount;
        var times = new double[n];
        var chroma = new double[n * 12];
        var bass = new double[n * 12];
        var low = new double[n];
        var total = new double[n];
        int from = Math.Max(0, options.MinMidi - BasicPitchConstants.MidiOffset);
        int to = Math.Min(Bins - 1, options.MaxMidi - BasicPitchConstants.MidiOffset);
        for (int t = 0; t < n; t++)
        {
            times[t] = BasicPitchConstants.FrameToSeconds(t);
            double keep = AttackFactor(activations, t, options);
            if (keep <= 0) continue;
            for (int b = from; b <= to; b++)
            {
                double v = activations.Frames[t * Bins + b] - options.Floor;
                if (v <= 0) continue;
                v *= keep;
                int midi = b + BasicPitchConstants.MidiOffset;
                int pc = midi % 12;
                chroma[t * 12 + pc] += v * PitchWeight(midi, options);
                if (midi >= options.BassFrom && midi <= options.BassTo) bass[t * 12 + pc] += v;
                total[t] += v;
                if (midi >= options.BassGateFrom && midi <= options.BassGateTo) low[t] += v;
            }
        }
        return new ChromaFrames(times, chroma, bass) { LowEnergy = low, TotalEnergy = total };
    }

    /// <summary>
    /// Steps 1–3 of <see cref="FromActivations"/> without folding: the note matrix (frames × 88) the <see cref="NoteFilters"/> work on.
    /// Pitches outside the range, below the floor or in a fully suppressed attack are 0.
    /// </summary>
    public static double[] NoteMatrix(NoteActivations activations, BeatChordOptions options)
    {
        ArgumentNullException.ThrowIfNull(activations);
        int n = activations.FrameCount;
        var m = new double[n * Bins];
        int from = Math.Max(0, options.MinMidi - BasicPitchConstants.MidiOffset);
        int to = Math.Min(Bins - 1, options.MaxMidi - BasicPitchConstants.MidiOffset);
        for (int t = 0; t < n; t++)
        {
            double keep = AttackFactor(activations, t, options);
            if (keep <= 0) continue;
            for (int b = from; b <= to; b++)
            {
                double v = activations.Frames[t * Bins + b] - options.Floor;
                if (v > 0) m[t * Bins + b] = v * keep;
            }
        }
        return m;
    }

    /// <summary>Step 4 of <see cref="FromActivations"/> on a (filtered) note matrix: pitch weights and folding to 12 tones and the bass.</summary>
    public static ChromaFrames FromNoteMatrix(double[] m, BeatChordOptions options)
    {
        ArgumentNullException.ThrowIfNull(m);
        int n = m.Length / Bins;
        var times = new double[n];
        var chroma = new double[n * 12];
        var bass = new double[n * 12];
        var low = new double[n];
        var total = new double[n];
        for (int t = 0; t < n; t++)
        {
            times[t] = BasicPitchConstants.FrameToSeconds(t);
            for (int b = 0; b < Bins; b++)
            {
                double v = m[t * Bins + b];
                if (v <= 0) continue;
                int midi = b + BasicPitchConstants.MidiOffset;
                int pc = midi % 12;
                chroma[t * 12 + pc] += v * PitchWeight(midi, options);
                if (midi >= options.BassFrom && midi <= options.BassTo) bass[t * 12 + pc] += v;
                total[t] += v;
                if (midi >= options.BassGateFrom && midi <= options.BassGateTo) low[t] += v;
            }
        }
        return new ChromaFrames(times, chroma, bass) { LowEnergy = low, TotalEnergy = total };
    }

    /// <summary>12 strengths of a unit's 88 values (pitch weights applied), summing to 1 (all 0 when none).</summary>
    public static double[] Fold(double[] notes, BeatChordOptions options)
    {
        var c = new double[12];
        for (int b = 0; b < Bins && b < notes.Length; b++)
            if (notes[b] > 0) c[(b + BasicPitchConstants.MidiOffset) % 12] += notes[b] * PitchWeight(b + BasicPitchConstants.MidiOffset, options);
        double sum = c.Sum();
        return sum > 0 ? [.. c.Select(v => v / sum)] : c;
    }

    /// <summary>max(0, 1 − k × a) with a = the highest onset probability of frame <paramref name="t"/>; 1 unless <see cref="AttackMode.Multiply"/>.</summary>
    public static double AttackFactor(NoteActivations activations, int t, BeatChordOptions options)
    {
        if (options.Attack != AttackMode.Multiply || options.AttackSuppression <= 0) return 1;
        double a = 0;
        for (int b = 0; b < Bins; b++) a = Math.Max(a, activations.Onsets[t * Bins + b]);
        return Math.Max(0, 1 - options.AttackSuppression * a);
    }

    /// <summary>Log-frequency (constant-Q like) chroma of preprocessed audio (mono, 22,050 Hz), 11.6 ms per frame.</summary>
    public static ChromaFrames FromAudio(float[] audio, BeatChordOptions options) => CqtChroma.Compute(audio, options);

    public static double PitchWeight(int midi, BeatChordOptions o) =>
        midi < o.LowPitchBelow ? o.LowPitchWeight : midi > o.HighPitchAbove ? o.HighPitchWeight : 1.0;
}

/// <summary>Onset strength (鳴り始めの強さ) per frame.</summary>
/// <param name="Times">Time of every frame (s).</param>
/// <param name="Strength">Onset strength, ≥ 0.</param>
/// <param name="FramesPerSecond">Frame rate.</param>
public sealed record OnsetEnvelope(double[] Times, double[] Strength, double FramesPerSecond)
{
    /// <summary>Times of local maxima above the <paramref name="quantile"/> of all values (strong onsets).</summary>
    public List<double> Peaks(double quantile)
    {
        var peaks = new List<double>();
        if (Strength.Length < 3) return peaks;
        var sorted = Strength.Order().ToArray();
        double threshold = sorted[Math.Clamp((int)(quantile * (sorted.Length - 1)), 0, sorted.Length - 1)];
        for (int i = 1; i < Strength.Length - 1; i++)
            if (Strength[i] > threshold && Strength[i] >= Strength[i - 1] && Strength[i] > Strength[i + 1]) peaks.Add(Times[i]);
        return peaks;
    }

    /// <summary>
    /// Spectral flux of the audio: the sum over frequencies of the increase of the log magnitude from the previous frame
    /// (1024-point frames, hop 256 = 11.6 ms, as librosa.onset.onset_strength).
    /// </summary>
    public static OnsetEnvelope FromAudio(float[] audio)
    {
        const int size = 1024, hop = 256, sr = BasicPitchConstants.SampleRate;
        int frames = audio.Length < size ? 0 : 1 + (audio.Length - size) / hop;
        var fft = new Fft(size);
        var re = new double[size];
        var im = new double[size];
        var window = new double[size];
        for (int i = 0; i < size; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / size);
        var previous = new double[size / 2];
        var times = new double[frames];
        var strength = new double[frames];
        for (int f = 0; f < frames; f++)
        {
            for (int i = 0; i < size; i++) { re[i] = audio[f * hop + i] * window[i]; im[i] = 0; }
            fft.Transform(re, im, inverse: false);
            double flux = 0;
            for (int k = 1; k < size / 2; k++)
            {
                double mag = Math.Log(1 + 100 * Math.Sqrt(re[k] * re[k] + im[k] * im[k]));
                if (f > 0 && mag > previous[k]) flux += mag - previous[k];
                previous[k] = mag;
            }
            times[f] = (f * hop + size / 2.0) / sr;
            strength[f] = flux;
        }
        return new OnsetEnvelope(times, strength, (double)sr / hop);
    }

    /// <summary>Onset strength from the pitch model's onset output (sum over the 88 keys), when no audio is at hand.</summary>
    public static OnsetEnvelope FromActivations(NoteActivations activations)
    {
        int n = activations.FrameCount;
        var times = new double[n];
        var strength = new double[n];
        for (int t = 0; t < n; t++)
        {
            times[t] = BasicPitchConstants.FrameToSeconds(t);
            double sum = 0;
            for (int b = 0; b < BasicPitchConstants.NoteBins; b++) sum += activations.Onsets[t * BasicPitchConstants.NoteBins + b];
            strength[t] = sum;
        }
        return new OnsetEnvelope(times, strength, BasicPitchConstants.FramesPerSecond);
    }
}
