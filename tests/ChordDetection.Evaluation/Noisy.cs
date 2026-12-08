using ChordDetection.Core;
using ChordDetection.Core.Chords;
using ChordDetection.Core.Evaluation;

/// <summary>Disturbances added to the synthetic progressions (ブラッシング・ミュート・ハム・雑音).</summary>
public enum Disturbance { Clean, Brush, Mute, Hum, Snr30, Snr20, Snr10 }

public static class Noisy
{
    private const int Sr = BasicPitchConstants.SampleRate;

    /// <summary>
    /// <paramref name="clean"/> (a progression whose first <paramref name="leadSeconds"/> hold no chord) with a disturbance.
    /// Brush strokes and muted notes go between the strums (and once into the lead-in, where the answer is N.C.);
    /// hum and noise run through the whole take at the given SNR to the guitar's RMS.
    /// </summary>
    public static float[] Apply(float[] clean, Disturbance kind, double leadSeconds, double stepSeconds, int seed = 1)
    {
        var x = (float[])clean.Clone();
        var rng = new Random(seed);
        double rms = Math.Sqrt(clean.Skip((int)(leadSeconds * Sr)).Select(v => (double)v * v).DefaultIfEmpty(0).Average());
        float peak = clean.Length == 0 ? 0 : clean.Max(v => Math.Abs(v));
        switch (kind)
        {
            case Disturbance.Brush:
            case Disturbance.Mute:
                // Off-beat strokes halfway between the strums (the strums are at 0 and half a step), and one in the lead-in.
                var times = new List<double> { leadSeconds * 0.5 };
                for (double t = leadSeconds + stepSeconds * 0.25; t < clean.Length / (double)Sr - 0.2; t += stepSeconds * 0.5) times.Add(t);
                // The left hand mutes the strings for the stroke: the chord stops ringing until the next strum (20 ms fade).
                foreach (double t in times.Skip(1))
                {
                    int from = (int)((t - 0.01) * Sr), to = Math.Min(x.Length, (int)((t + stepSeconds * 0.25) * Sr)), fade = Sr / 50;
                    for (int i = Math.Max(0, from); i < to; i++) x[i] *= (float)Math.Max(0, 1 - (double)(i - from) / fade);
                }
                foreach (double t in times)
                {
                    if (kind == Disturbance.Brush) AddBrush(x, (int)(t * Sr), peak * 0.6f, rng);
                    else AddMute(x, (int)(t * Sr), peak * 0.5f, 40 + rng.Next(25), rng); // E2..C#4, unrelated to the chord
                }
                break;
            case Disturbance.Hum:
                for (int i = 0; i < x.Length; i++)
                {
                    double t = (double)i / Sr, h = 0;
                    for (int k = 1; k <= 4; k++) h += Math.Sin(2 * Math.PI * 50 * k * t) / k;
                    x[i] += (float)(h * rms * Math.Pow(10, -20 / 20.0) / 0.9); // ≈ 20 dB below the guitar
                }
                break;
            case Disturbance.Snr30:
            case Disturbance.Snr20:
            case Disturbance.Snr10:
                double snr = kind == Disturbance.Snr30 ? 30 : kind == Disturbance.Snr20 ? 20 : 10;
                double level = rms * Math.Pow(10, -snr / 20.0) * Math.Sqrt(3); // uniform noise: rms = a / √3
                for (int i = 0; i < x.Length; i++) x[i] += (float)((rng.NextDouble() * 2 - 1) * level);
                break;
        }
        return x;
    }

    /// <summary>A brush stroke: 50 ms of band-limited noise (≈ 200 Hz–5 kHz) dying with a 12 ms time constant.</summary>
    public static void AddBrush(float[] x, int at, float amplitude, Random rng)
    {
        int length = (int)(0.05 * Sr);
        double lp = 0, hpPrev = 0, hpOut = 0;
        double aLp = Math.Exp(-2 * Math.PI * 5000.0 / Sr), aHp = Math.Exp(-2 * Math.PI * 200.0 / Sr);
        for (int i = 0; i < length && at + i < x.Length; i++)
        {
            double n = rng.NextDouble() * 2 - 1;
            lp = (1 - aLp) * n + aLp * lp;
            hpOut = aHp * (hpOut + lp - hpPrev);
            hpPrev = lp;
            x[at + i] += (float)(amplitude * 2.5 * hpOut * Math.Exp(-i / (0.012 * Sr)));
        }
    }

    /// <summary>A muted note: a click plus a pitched tone with harmonics that dies within about 60 ms.</summary>
    public static void AddMute(float[] x, int at, float amplitude, int midi, Random rng)
    {
        double f = 440 * Math.Pow(2, (midi - 69) / 12.0);
        int length = (int)(0.08 * Sr);
        for (int i = 0; i < length && at + i < x.Length; i++)
        {
            double t = (double)i / Sr, v = 0;
            for (int k = 1; k <= 5; k++) v += Math.Sin(2 * Math.PI * f * k * t) / k;
            double click = i < 0.004 * Sr ? (rng.NextDouble() * 2 - 1) * 0.8 : 0;
            x[at + i] += (float)(amplitude * (0.5 * v + click) * Math.Exp(-t / 0.015));
        }
    }
}
