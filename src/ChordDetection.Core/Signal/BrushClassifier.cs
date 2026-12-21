using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Models;

namespace ChordDetection.Core.Signal;

/// <summary>One value per model frame that may tell a brush stroke from a chord (<see cref="BrushFeatures"/>).</summary>
public enum BrushFeature
{
    /// <summary>Highest onset probability of the 88 keys.</summary>
    OnsetMax,
    /// <summary>Highest "sounding" probability.</summary>
    NoteMax,
    /// <summary>Sum of the "sounding" probabilities.</summary>
    NoteSum,
    /// <summary>Mean of the three highest "sounding" probabilities.</summary>
    NoteTop3,
    /// <summary>Entropy of the "sounding" probabilities over the 88 keys (1 = all equal).</summary>
    NoteEntropy,
    /// <summary>Geometric ÷ arithmetic mean of the 12 pitch classes (1 = all equal).</summary>
    ChromaFlatness,
    /// <summary>Spectral flux: the increase of the log magnitude from the previous frame.</summary>
    Flux,
    /// <summary>Level minus the previous frame's (dB).</summary>
    LevelDifference,

    // The following depend more on the recording (instrument, amplifier, gain) than on the stroke: not used by default.

    /// <summary>Geometric ÷ arithmetic mean of the power, 80 Hz–5 kHz.</summary>
    SpectralFlatness,
    /// <summary>Share of the power above 3 kHz.</summary>
    HighBandShare,
    /// <summary>Level (dBFS).</summary>
    Level,
}

/// <summary>Every <see cref="BrushFeature"/> of a take, one row per frame of the pitch model.</summary>
/// <param name="Times">Time of every frame (<see cref="BasicPitchConstants.FrameToSeconds"/>).</param>
/// <param name="Values">Frame × feature, in the order of <see cref="BrushFeature"/>.</param>
public sealed record BrushFrames(double[] Times, double[] Values)
{
    public int Count => Times.Length;
    public double this[int frame, BrushFeature feature] => Values[frame * BrushFeatures.Count + (int)feature];
}

/// <summary>The only place the features are computed: training and the app both go through <see cref="Compute"/>.</summary>
public static class BrushFeatures
{
    public static readonly int Count = Enum.GetValues<BrushFeature>().Length;

    public static IReadOnlyList<BrushFeature> Default { get; } =
    [
        BrushFeature.OnsetMax, BrushFeature.NoteMax, BrushFeature.NoteSum, BrushFeature.NoteTop3, BrushFeature.NoteEntropy,
        BrushFeature.ChromaFlatness, BrushFeature.Flux, BrushFeature.LevelDifference,
    ];

    private const int Bins = BasicPitchConstants.NoteBins;
    private const int FftSize = 1024;
    private const double LowHz = 80, FlatToHz = 5000, HighBandHz = 3000;
    /// <summary>Quieter than this counts as this level, so that digital silence does not make huge differences.</summary>
    private const double LowestDb = -80;

    /// <summary>Fixed, so that the features never change with the detection settings.</summary>
    private static readonly BeatChordOptions PlainChroma = new() { Floor = 0, AttackSuppression = 0 };

    /// <param name="audio">Preprocessed audio (mono, 22,050 Hz) of the same take.</param>
    public static BrushFrames Compute(NoteActivations activations, float[] audio)
    {
        ArgumentNullException.ThrowIfNull(activations);
        ArgumentNullException.ThrowIfNull(audio);
        int n = activations.FrameCount;
        var times = new double[n];
        var values = new double[n * Count];
        var chroma = FrameChroma.FromActivations(activations, PlainChroma).Chroma;

        var fft = new Fft(FftSize);
        var re = new double[FftSize];
        var im = new double[FftSize];
        var window = new double[FftSize];
        for (int i = 0; i < FftSize; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / FftSize);
        var previous = new double[FftSize / 2];
        double previousLevel = LowestDb;

        for (int t = 0; t < n; t++)
        {
            times[t] = BasicPitchConstants.FrameToSeconds(t);
            var v = values.AsSpan(t * Count, Count);
            ModelValues(activations, t, v);
            v[(int)BrushFeature.ChromaFlatness] = Flatness(chroma.AsSpan(t * 12, 12));

            // The audio around the frame's own time, so that both kinds of features describe the same moment.
            int from = (int)Math.Round(times[t] * BasicPitchConstants.SampleRate) - FftSize / 2;
            double energy = 0;
            for (int i = 0; i < FftSize; i++)
            {
                double x = from + i >= 0 && from + i < audio.Length ? audio[from + i] : 0;
                if (i >= FftSize / 4 && i < FftSize * 3 / 4) energy += x * x;
                re[i] = x * window[i];
                im[i] = 0;
            }
            fft.Transform(re, im, inverse: false);

            double flux = 0, sum = 0, logSum = 0, all = 0, high = 0;
            int flat = 0;
            for (int k = 1; k < FftSize / 2; k++)
            {
                double power = re[k] * re[k] + im[k] * im[k], hz = (double)k * BasicPitchConstants.SampleRate / FftSize;
                double magnitude = Math.Log(1 + 100 * Math.Sqrt(power));
                if (t > 0 && magnitude > previous[k]) flux += magnitude - previous[k];
                previous[k] = magnitude;
                if (hz < LowHz) continue;
                all += power;
                if (hz > HighBandHz) high += power;
                if (hz <= FlatToHz) { sum += power + 1e-20; logSum += Math.Log(power + 1e-20); flat++; }
            }
            double level = Math.Max(LowestDb, 10 * Math.Log10(energy / (FftSize / 2) + 1e-12));
            v[(int)BrushFeature.Flux] = flux;
            v[(int)BrushFeature.LevelDifference] = t == 0 ? 0 : level - previousLevel;
            v[(int)BrushFeature.SpectralFlatness] = Math.Exp(logSum / flat) / (sum / flat);
            v[(int)BrushFeature.HighBandShare] = all > 0 ? high / all : 0;
            v[(int)BrushFeature.Level] = level;
            previousLevel = level;
        }
        return new BrushFrames(times, values);
    }

    private static void ModelValues(NoteActivations a, int t, Span<double> v)
    {
        double onset = 0, sum = 0, first = 0, second = 0, third = 0;
        for (int b = 0; b < Bins; b++)
        {
            onset = Math.Max(onset, a.Onsets[t * Bins + b]);
            double p = a.Frames[t * Bins + b];
            sum += p;
            if (p > first) (first, second, third) = (p, first, second);
            else if (p > second) (second, third) = (p, second);
            else if (p > third) third = p;
        }
        double entropy = 0;
        if (sum > 0)
            for (int b = 0; b < Bins; b++)
            {
                double p = a.Frames[t * Bins + b] / sum;
                if (p > 0) entropy -= p * Math.Log(p);
            }
        v[(int)BrushFeature.OnsetMax] = onset;
        v[(int)BrushFeature.NoteMax] = first;
        v[(int)BrushFeature.NoteSum] = sum;
        v[(int)BrushFeature.NoteTop3] = (first + second + third) / 3;
        v[(int)BrushFeature.NoteEntropy] = entropy / Math.Log(Bins);
    }

    private static double Flatness(ReadOnlySpan<double> c)
    {
        double sum = 0, log = 0;
        foreach (double x in c) { sum += x; log += Math.Log(Math.Max(1e-12, x)); }
        return sum > 0 ? Math.Clamp(Math.Exp(log / c.Length) / (sum / c.Length), 0, 1) : 1;
    }
}

/// <summary>
/// The probability that a frame belongs to a brush stroke: a logistic regression on the standardised features of the frame and
/// its neighbours. Trained by tests/ChordDetection.Evaluation (--brush-train); only brush strokes are learned, never chords.
/// </summary>
public sealed record BrushClassifier
{
    /// <summary>Features used, in the order of the weights.</summary>
    public required IReadOnlyList<BrushFeature> Features { get; init; }

    /// <summary>Frames before and after the judged one that are also looked at.</summary>
    public required int Context { get; init; }

    /// <summary>Mean and standard deviation of every feature in the training frames.</summary>
    public required double[] Mean { get; init; }
    public required double[] Deviation { get; init; }

    /// <summary>(2 × Context + 1) × features: all features of the earliest frame first.</summary>
    public required double[] Weights { get; init; }
    public required double Bias { get; init; }

    /// <summary>A frame above this probability belongs to a brush stroke (<see cref="BrushDetectorMode.Hard"/>).</summary>
    public required double Threshold { get; init; }

    /// <summary>Where the weights come from, for people reading the file.</summary>
    public string Note { get; init; } = "";

    [JsonIgnore]
    public int InputSize => Features.Count * (2 * Context + 1);

    /// <summary>The standardised values of frame <paramref name="t"/> and its neighbours (the first / last frame repeats at the ends).</summary>
    public static void Input(BrushFrames f, int t, IReadOnlyList<BrushFeature> features, int context, double[] mean, double[] deviation, Span<double> into)
    {
        int k = 0;
        for (int d = -context; d <= context; d++)
        {
            int at = Math.Clamp(t + d, 0, f.Count - 1);
            for (int i = 0; i < features.Count; i++) into[k++] = (f[at, features[i]] - mean[i]) / deviation[i];
        }
    }

    /// <summary>The probability of a brush stroke for every frame.</summary>
    public double[] Probabilities(BrushFrames frames)
    {
        ArgumentNullException.ThrowIfNull(frames);
        var x = new double[InputSize];
        var p = new double[frames.Count];
        for (int t = 0; t < p.Length; t++)
        {
            Input(frames, t, Features, Context, Mean, Deviation, x);
            double z = Bias;
            for (int i = 0; i < x.Length; i++) z += Weights[i] * x[i];
            p[t] = Sigmoid(z);
        }
        return p;
    }

    public BrushCurve Detect(NoteActivations activations, float[] audio)
    {
        var f = BrushFeatures.Compute(activations, audio);
        return new BrushCurve(f.Times, Probabilities(f));
    }

    public static double Sigmoid(double z) => z >= 0 ? 1 / (1 + Math.Exp(-z)) : Math.Exp(z) / (1 + Math.Exp(z));

    // ----- file -----

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = true, Converters = { new JsonStringEnumConverter() },
    };

    public string ToJson() => JsonSerializer.Serialize(this, Json);

    /// <summary>Throws <see cref="JsonException"/> or <see cref="InvalidDataException"/> when the text is not a usable set of weights.</summary>
    public static BrushClassifier FromJson(string json)
    {
        var c = JsonSerializer.Deserialize<BrushClassifier>(json, Json) ?? throw new InvalidDataException("empty brush classifier");
        bool sizes = c.Features is { Count: > 0 } && c.Context >= 0 && c.Mean?.Length == c.Features.Count && c.Deviation?.Length == c.Features.Count
            && c.Weights?.Length == c.InputSize;
        if (!sizes || c.Features.Any(f => !Enum.IsDefined(f)) || c.Deviation!.Any(d => !(d > 0)) || !double.IsFinite(c.Bias)
            || c.Weights!.Concat(c.Mean!).Concat(c.Deviation!).Any(v => !double.IsFinite(v)) || !(c.Threshold is > 0 and < 1))
            throw new InvalidDataException("the brush classifier's weights do not fit its features");
        return c;
    }

    /// <summary>Models\brush_clf.json next to the executable.</summary>
    public static string DefaultPath => Path.Combine(AppContext.BaseDirectory, "Models", "brush_clf.json");

    private static readonly Lazy<BrushClassifier?> DefaultWeights = new(() => TryLoad(DefaultPath));

    /// <summary>The weights shipped with the app, read once; null (with one warning in the trace log) when there are none.</summary>
    public static BrushClassifier? Default => DefaultWeights.Value;

    /// <summary>null and a warning when the file is missing or broken: the detector then behaves as <see cref="BrushDetectorMode.Off"/>.</summary>
    public static BrushClassifier? TryLoad(string path)
    {
        try
        {
            return FromJson(File.ReadAllText(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            Trace.TraceWarning($"Brush-stroke detector off: {path} could not be used ({e.Message})");
            return null;
        }
    }
}

/// <summary>The probability of a brush stroke over time.</summary>
public sealed record BrushCurve(double[] Times, double[] Probability)
{
    /// <summary>1 − the probability at the frame nearest to each of <paramref name="times"/> (ascending): how much those frames count.</summary>
    public double[] Weights(double[] times)
    {
        var w = new double[times.Length];
        int k = 0;
        for (int i = 0; i < w.Length; i++)
        {
            while (k + 1 < Times.Length && Math.Abs(Times[k + 1] - times[i]) <= Math.Abs(Times[k] - times[i])) k++;
            w[i] = Times.Length == 0 ? 1 : 1 - Probability[k];
        }
        return w;
    }

    /// <summary>Runs of frames above <paramref name="threshold"/>, each lasting to the next frame that is not.</summary>
    public List<(double Start, double End)> Spans(double threshold)
    {
        var spans = new List<(double Start, double End)>();
        for (int i = 0; i < Times.Length; i++)
        {
            if (!(Probability[i] > threshold)) continue;
            int from = i;
            while (i + 1 < Times.Length && Probability[i + 1] > threshold) i++;
            double end = i + 1 < Times.Length ? Times[i + 1] : Times[i] + (double)BasicPitchConstants.FftHop / BasicPitchConstants.SampleRate;
            spans.Add((Times[from], end));
        }
        return spans;
    }
}
