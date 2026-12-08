using ChordDetection.Core.Signal;

namespace ChordDetection.Core.Beats;

/// <summary>
/// Bass chroma from the audio itself (<see cref="BassSourceMode.LowBandFft"/>): an FFT of <see cref="WindowSize"/> points
/// (Hann, hop <see cref="Hop"/>), the power of every semitone band of MIDI <see cref="LowMidi"/>–<see cref="HighMidi"/>
/// folded to 12 pitch classes, and per beat the median of the frames whose centre lies in it.
/// At 22.05 kHz a bin is about 2.7 Hz wide, so E2 (82.4 Hz) and F2 (87.3 Hz) fall in different bands.
/// </summary>
public static class LowBandBass
{
    public const int WindowSize = 8192;
    public const int Hop = 1024;
    public const int LowMidi = 40;
    public const int HighMidi = 55;

    /// <summary>Per frame: centre time (s) and the 12 pitch-class band powers.</summary>
    public static (double[] Times, double[][] Chroma) Frames(float[] audio, int sampleRate)
    {
        if (audio.Length == 0) return ([], []);
        var fft = new Fft(WindowSize);
        var window = new double[WindowSize];
        for (int n = 0; n < WindowSize; n++) window[n] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * n / WindowSize);
        // Band of every MIDI note: bins whose centre frequency lies within ±half a semitone.
        var bandOf = new int[WindowSize / 2];
        Array.Fill(bandOf, -1);
        for (int m = LowMidi; m <= HighMidi; m++)
        {
            double lo = 440 * Math.Pow(2, (m - 0.5 - 69) / 12.0), hi = 440 * Math.Pow(2, (m + 0.5 - 69) / 12.0);
            for (int k = 1; k < WindowSize / 2; k++)
            {
                double f = (double)k * sampleRate / WindowSize;
                if (f >= lo && f < hi) bandOf[k] = m % 12;
            }
        }
        int count = Math.Max(1, (audio.Length - WindowSize) / Hop + 1);
        var times = new double[count];
        var chroma = new double[count][];
        var re = new double[WindowSize];
        var im = new double[WindowSize];
        for (int i = 0; i < count; i++)
        {
            int start = i * Hop;
            for (int n = 0; n < WindowSize; n++)
            {
                int j = start + n;
                re[n] = j < audio.Length ? audio[j] * window[n] : 0;
                im[n] = 0;
            }
            fft.Transform(re, im, inverse: false);
            var c = new double[12];
            for (int k = 1; k < WindowSize / 2; k++)
                if (bandOf[k] >= 0) c[bandOf[k]] += re[k] * re[k] + im[k] * im[k];
            chroma[i] = c;
            times[i] = (start + WindowSize / 2.0) / sampleRate;
        }
        return (times, chroma);
    }

    /// <summary>Per beat: the median of every pitch class over the frames centred in [start, end) (the nearest frame when none).</summary>
    public static double[][] PerBeat(float[] audio, int sampleRate, IReadOnlyList<(double Start, double End)> beats)
    {
        var (times, chroma) = Frames(audio, sampleRate);
        var result = new double[beats.Count][];
        for (int b = 0; b < beats.Count; b++)
        {
            var (start, end) = beats[b];
            var idx = Enumerable.Range(0, times.Length).Where(i => times[i] >= start && times[i] < end).ToList();
            if (idx.Count == 0 && times.Length > 0)
            {
                double mid = (start + end) / 2;
                idx = [Enumerable.Range(0, times.Length).MinBy(i => Math.Abs(times[i] - mid))];
            }
            var c = new double[12];
            if (idx.Count > 0)
                for (int pc = 0; pc < 12; pc++)
                {
                    var v = idx.Select(i => chroma[i][pc]).Order().ToList();
                    c[pc] = v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
                }
            result[b] = c;
        }
        return result;
    }

    /// <summary>The features with their bass replaced (LowBandFft) or averaged with it (Average); everything else kept.</summary>
    public static List<BeatFeature> Apply(IReadOnlyList<BeatFeature> features, float[] audio, int sampleRate, BassSourceMode mode)
    {
        if (mode == BassSourceMode.BasicPitch || audio.Length == 0) return [.. features];
        var low = PerBeat(audio, sampleRate, [.. features.Select(f => (f.Start, f.End))]);
        var result = new List<BeatFeature>(features.Count);
        for (int i = 0; i < features.Count; i++)
        {
            var fftBass = Normalize(low[i]);
            var bass = mode == BassSourceMode.LowBandFft ? fftBass
                : [.. Normalize(features[i].Bass).Zip(fftBass, (a, b) => (a + b) / 2)];
            result.Add(features[i] with { Bass = bass });
        }
        return result;
    }

    private static double[] Normalize(double[] v)
    {
        double s = v.Sum();
        return s > 0 ? [.. v.Select(x => x / s)] : new double[v.Length];
    }
}
