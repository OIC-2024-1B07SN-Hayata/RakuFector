using ChordDetection.Core.Models;

namespace ChordDetection.Core.Signal;

/// <summary>
/// Settings of <see cref="StrokeQuality"/>. Every feature is turned into a "noise-likeness" from 0 (at its Clean value)
/// to 1 (at its Noisy value), linearly in between; the noise-likenesses are added up as votes.
/// </summary>
public sealed record StrokeQualityOptions
{
    /// <summary>False = segments are not measured (every segment counts fully, as before).</summary>
    public bool Enabled { get; init; } = true;

    /// <summary>Segments below this reliability do not start a new chord: the previous one is extended over them.</summary>
    public bool MergeSegments { get; init; } = true;

    /// <summary>Reliability below which a segment is merged into the previous one (or becomes N.C. at the start).</summary>
    public double MergeBelow { get; init; } = 0.5;

    /// <summary>A brush stroke further than this after the previous segment does not extend it (it becomes N.C.).</summary>
    public double MergeMaxGapSeconds { get; init; } = 0.5;

    /// <summary>Multiply the weight of pitches added from the model output (ActivationEvidence) by the reliability.</summary>
    public bool WeightEvidence { get; init; } = true;

    /// <summary>reliability = clamp(this − votes, 0, 1): 1 vote or less = a chord, this many votes or more = a brush stroke.</summary>
    public double VotesForNoise { get; init; } = 2.0;

    /// <summary>Segments shorter than this cannot be judged and count as brush strokes (reliability 0).</summary>
    public double MinSegmentSeconds { get; init; } = 0.03;

    /// <summary>
    /// Decay of what the stroke added: the RMS above the level just before the segment, from its peak in the first
    /// <see cref="AttackSeconds"/> to <see cref="DecayAfterSeconds"/> later (dB). A strum rings on (measured −0.5 to −6 dB);
    /// a brushed / muted stroke dies at once, also while the previous chord is still ringing underneath.
    /// </summary>
    public double DecayCleanDb { get; init; } = -8;
    public double DecayNoisyDb { get; init; } = -15;

    /// <summary>
    /// Spectral flatness (80 Hz–5 kHz) over the first <see cref="AttackSeconds"/>: 0 = pure tones, about 0.56 = white noise.
    /// The attack of a real strum is noisy too (measured up to 0.38), so only nearly white noise counts.
    /// </summary>
    public double FlatnessClean { get; init; } = 0.30;
    public double FlatnessNoisy { get; init; } = 0.50;

    /// <summary>
    /// Harmonicity: highest normalised autocorrelation for periods of 80–500 Hz, from 40 to 90 ms after the start.
    /// Six strings together correlate less than one note (measured 0.30–0.80 for chords).
    /// </summary>
    public double HarmonicityClean { get; init; } = 0.35;
    public double HarmonicityNoisy { get; init; } = 0.15;

    /// <summary>
    /// Highest "starts here" (onset) probability of the pitch model around the start of the segment: how surely a pitched
    /// string was struck. (The highest "sounding" probability is no use: the previous chord ringing on keeps it high.)
    /// </summary>
    public double OnsetPeakClean { get; init; } = 0.50;
    public double OnsetPeakNoisy { get; init; } = 0.30;

    /// <summary>
    /// Entropy of the model output folded to 12 pitch classes, 0–1 (1 = spread evenly over all 12).
    /// Chords themselves measured 0.76–0.91, so only an almost even spread counts.
    /// </summary>
    public double EntropyClean { get; init; } = 0.93;
    public double EntropyNoisy { get; init; } = 0.98;

    /// <summary>Length of the attack examined for the peak level and the flatness.</summary>
    public double AttackSeconds { get; init; } = 0.10;

    public double DecayAfterSeconds { get; init; } = 0.08;
}

/// <summary>Measured features of one segment and the resulting reliability (0 = brush / mute stroke, 1 = chord).</summary>
/// <param name="Votes">Sum of the noise-likenesses of the available features.</param>
/// <param name="DecayDb">NaN without audio.</param>
/// <param name="Flatness">NaN without audio.</param>
/// <param name="Harmonicity">NaN without audio.</param>
/// <param name="OnsetPeak">NaN without model output.</param>
/// <param name="Entropy">NaN without model output.</param>
public sealed record StrokeQualityInfo(
    double Reliability, double Votes, double DecayDb, double Flatness, double Harmonicity, double OnsetPeak, double Entropy)
{
    public bool IsBrushing => Reliability < 0.5;
}

/// <summary>
/// Tells pitched strokes (chords, single notes) from brush strokes and muted strokes, which have no clear pitch but still make
/// the pitch model output weak notes that would become a chord of their own. Five features of the start of the segment
/// vote; see <see cref="StrokeQualityOptions"/>. Works on the preprocessed audio (mono, 22,050 Hz) and the model output.
/// Cost per segment: about 3 FFTs of 1024 points, 18 RMS frames and an autocorrelation of 1,100 samples × 230 lags.
/// Work buffers are allocated once per instance (not thread-safe; one instance per analysis thread).
/// </summary>
public sealed class StrokeQuality
{
    private const int SampleRate = BasicPitchConstants.SampleRate;
    private const int Bins = BasicPitchConstants.NoteBins;
    private const int FftSize = 1024;
    private const int FftHop = 512;
    private const int RmsFrame = SampleRate / 100; // 10 ms
    private const double LowHz = 80, HighHz = 5000;
    private const double HarmonicFrom = 0.04, HarmonicTo = 0.09;
    private const double EntropyFloor = 0.1;
    private const int PreLevelSamples = SampleRate / 50; // 20 ms

    private readonly Fft _fft = new(FftSize);
    private readonly double[] _re = new double[FftSize];
    private readonly double[] _im = new double[FftSize];
    private readonly double[] _window = new double[FftSize];

    public StrokeQuality(StrokeQualityOptions? options = null)
    {
        Options = options ?? new StrokeQualityOptions();
        for (int i = 0; i < FftSize; i++) _window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / FftSize);
    }

    public StrokeQualityOptions Options { get; }

    /// <param name="audio">Preprocessed audio; sample 0 is at <paramref name="audioFirstSample"/> of the whole audio. Empty = no audio features.</param>
    /// <param name="activations">Model output starting at frame <paramref name="firstFrame"/>; null = no model features.</param>
    /// <param name="minBin">First pitch bin read (decoder's lower limit).</param>
    /// <param name="maxBin">Bin after the last one read (decoder's upper limit).</param>
    public StrokeQualityInfo Measure(double startSeconds, double endSeconds,
        ReadOnlySpan<float> audio, long audioFirstSample, NoteActivations? activations, int firstFrame = 0, int minBin = 0, int maxBin = Bins)
    {
        var o = Options;
        double decay = double.NaN, flatness = double.NaN, harmonicity = double.NaN, onsetPeak = double.NaN, entropy = double.NaN;

        if (audio.Length > 0)
        {
            long start = (long)Math.Round(startSeconds * SampleRate) - audioFirstSample;
            if (start >= 0 && start < audio.Length)
            {
                var from = audio[(int)start..];
                // Level just before the stroke (the previous chord ringing on), 20 ms.
                int before = (int)Math.Min(start, PreLevelSamples);
                double background = before > 0 ? Rms(audio.Slice((int)start - before, before)) : 0;
                decay = DecayDb(from, o.AttackSeconds, o.DecayAfterSeconds, background);
                flatness = Flatness(from, o.AttackSeconds);
                harmonicity = Harmonicity(from);
            }
        }
        if (activations is not null) (onsetPeak, entropy) = ModelFeatures(activations, startSeconds, firstFrame, minBin, maxBin, o.AttackSeconds);

        double votes = Noise(decay, o.DecayCleanDb, o.DecayNoisyDb)
                       + Noise(flatness, o.FlatnessClean, o.FlatnessNoisy)
                       + Noise(harmonicity, o.HarmonicityClean, o.HarmonicityNoisy)
                       + Noise(onsetPeak, o.OnsetPeakClean, o.OnsetPeakNoisy)
                       + Noise(entropy, o.EntropyClean, o.EntropyNoisy);
        double reliability = endSeconds - startSeconds < o.MinSegmentSeconds ? 0 : Math.Clamp(o.VotesForNoise - votes, 0, 1);
        return new StrokeQualityInfo(reliability, votes, decay, flatness, harmonicity, onsetPeak, entropy);
    }

    /// <summary>0 at <paramref name="clean"/>, 1 at <paramref name="noisy"/>, linear in between (either direction); 0 for NaN.</summary>
    public static double Noise(double value, double clean, double noisy)
    {
        if (double.IsNaN(value) || clean == noisy) return 0;
        return Math.Clamp((value - clean) / (noisy - clean), 0, 1);
    }

    /// <summary>
    /// dB from the peak of the RMS above <paramref name="background"/> within the attack to that excess
    /// <paramref name="afterSeconds"/> later (≤ 0; −60 when it died completely). When the stroke is not louder than the
    /// background, the plain level is used instead (see the code).
    /// </summary>
    public static double DecayDb(ReadOnlySpan<float> x, double attackSeconds, double afterSeconds, double background = 0)
    {
        int attackFrames = Math.Max(1, (int)Math.Round(attackSeconds * 100));
        int after = Math.Max(1, (int)Math.Round(afterSeconds * 100));
        double peak = 0;
        int peakAt = 0;
        for (int f = 0; f < attackFrames && (f + 1) * RmsFrame <= x.Length; f++)
        {
            double r = Rms(x.Slice(f * RmsFrame, RmsFrame)) - background;
            if (r > peak) { peak = r; peakAt = f; }
        }
        if (peak < 1e-6) return background > 0 ? DecayDb(x, attackSeconds, afterSeconds) : -60;
        // A stroke no louder than what was already ringing (a new chord over the old one) cannot be told apart by what it
        // added: the old chord fading out hides it. Then the plain level is used.
        if (background > 0 && peak < background) return DecayDb(x, attackSeconds, afterSeconds);
        int later = peakAt + after;
        // The audio ended (or was gated to silence) before then: the stroke died.
        double level = (later + 1) * RmsFrame <= x.Length ? Rms(x.Slice(later * RmsFrame, RmsFrame)) - background : 0;
        return Math.Max(-60, 20 * Math.Log10(Math.Max(level, 1e-9) / peak));
    }

    public static double Rms(ReadOnlySpan<float> x)
    {
        double sum = 0;
        foreach (float v in x) sum += v * v;
        return Math.Sqrt(sum / x.Length);
    }

    /// <summary>Mean spectral flatness (geometric / arithmetic mean of the power, 80 Hz–5 kHz) of the frames in the attack.</summary>
    public double Flatness(ReadOnlySpan<float> x, double attackSeconds)
    {
        int lo = (int)Math.Ceiling(LowHz * FftSize / SampleRate), hi = (int)Math.Floor(HighHz * FftSize / SampleRate);
        int attack = (int)(attackSeconds * SampleRate);
        double total = 0;
        int frames = 0;
        for (int s = 0; s + FftSize <= x.Length && s < Math.Max(1, attack - FftSize / 2); s += FftHop)
        {
            double energy = 0;
            for (int i = 0; i < FftSize; i++)
            {
                _re[i] = x[s + i] * _window[i];
                _im[i] = 0;
                energy += _re[i] * _re[i];
            }
            if (energy < 1e-12) continue; // silence says nothing
            _fft.Transform(_re, _im, inverse: false);
            double logSum = 0, sum = 0;
            for (int k = lo; k <= hi; k++)
            {
                double p = _re[k] * _re[k] + _im[k] * _im[k] + 1e-20;
                logSum += Math.Log(p);
                sum += p;
            }
            int n = hi - lo + 1;
            total += Math.Exp(logSum / n) / (sum / n);
            frames++;
        }
        return frames == 0 ? double.NaN : total / frames;
    }

    /// <summary>Highest normalised autocorrelation for periods of 80–500 Hz in the window 40–90 ms after the start.</summary>
    public static double Harmonicity(ReadOnlySpan<float> x)
    {
        int from = (int)(HarmonicFrom * SampleRate), length = (int)((HarmonicTo - HarmonicFrom) * SampleRate);
        int minLag = SampleRate / 500, maxLag = SampleRate / 80;
        if (from + length + maxLag > x.Length) return double.NaN;
        var w = x.Slice(from, length + maxLag);
        double e0 = 0;
        for (int n = 0; n < length; n++) e0 += w[n] * w[n];
        if (e0 < 1e-10) return double.NaN;

        double best = 0;
        double eLag = 0;
        for (int n = minLag; n < minLag + length; n++) eLag += w[n] * w[n];
        for (int lag = minLag; lag <= maxLag; lag++)
        {
            double r = 0;
            for (int n = 0; n < length; n++) r += w[n] * w[n + lag];
            double norm = Math.Sqrt(e0 * eLag);
            if (norm > 0) best = Math.Max(best, r / norm);
            // Slide the energy of the lagged window by one sample.
            if (lag < maxLag) eLag += w[lag + length] * w[lag + length] - w[lag] * w[lag];
        }
        return best;
    }

    /// <summary>
    /// Highest onset probability from 2 frames before the start to <paramref name="attackSeconds"/> after it, and the entropy of
    /// the "sounding" probabilities in that time folded to 12 pitch classes.
    /// </summary>
    private static (double OnsetPeak, double Entropy) ModelFeatures(NoteActivations a, double startSeconds,
        int firstFrame, int minBin, int maxBin, double attackSeconds)
    {
        int first = Chords.ActivationEvidence.SecondsToFrame(startSeconds) - firstFrame;
        int start = Math.Max(0, first - 2);
        int end = Math.Min(a.FrameCount, first + Math.Max(1, (int)Math.Round(attackSeconds * BasicPitchConstants.FramesPerSecond)));
        if (end <= start) return (double.NaN, double.NaN);
        minBin = Math.Max(0, minBin);
        maxBin = Math.Min(Bins, maxBin);

        double max = 0;
        Span<double> chroma = stackalloc double[12];
        for (int t = start; t < end; t++)
        {
            for (int b = minBin; b < maxBin; b++)
            {
                double onset = a.Onsets[t * Bins + b];
                if (onset > max) max = onset;
                double v = a.Frames[t * Bins + b];
                // The model's floor (≈0.01 on every bin) would make every segment look evenly spread.
                if (v >= EntropyFloor) chroma[(b + BasicPitchConstants.MidiOffset) % 12] += v;
            }
        }
        double sum = 0;
        foreach (double c in chroma) sum += c;
        if (sum <= 0) return (max, 1);
        double h = 0;
        foreach (double c in chroma)
        {
            if (c <= 0) continue;
            double p = c / sum;
            h -= p * Math.Log(p);
        }
        return (max, h / Math.Log(12));
    }
}
