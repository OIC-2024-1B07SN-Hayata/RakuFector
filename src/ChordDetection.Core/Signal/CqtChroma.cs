using ChordDetection.Core.Beats;

namespace ChordDetection.Core.Signal;

/// <summary>
/// Constant-Q like chroma without a library: a 4096-point STFT (hop 256 = 11.6 ms at 22,050 Hz) whose bins are gathered
/// into semitones MIDI 40–96 with triangular weights (1 at the semitone's centre, 0 half a semitone away) as magnitudes
/// and folded to 12 pitch classes. The long window resolves semitones down to E2 (5.4 Hz per bin there, 4.9 Hz apart).
/// Cost: one 4096-point FFT per frame.
/// </summary>
public static class CqtChroma
{
    private const int Size = 4096, Hop = 256, Sr = BasicPitchConstants.SampleRate;
    private const int LowMidi = 40, HighMidi = 96;

    public static ChromaFrames Compute(float[] audio, BeatChordOptions options)
    {
        ArgumentNullException.ThrowIfNull(audio);
        int frames = audio.Length == 0 ? 0 : (audio.Length + Hop - 1) / Hop;
        var fft = new Fft(Size);
        var re = new double[Size];
        var im = new double[Size];
        var window = new double[Size];
        for (int i = 0; i < Size; i++) window[i] = 0.5 - 0.5 * Math.Cos(2 * Math.PI * i / Size);

        // Bin → (semitone, weight) pairs, computed once.
        var map = new List<(int Bin, int Midi, double Weight)>();
        for (int k = 1; k < Size / 2; k++)
        {
            double hz = (double)k * Sr / Size;
            double midi = 69 + 12 * Math.Log2(hz / 440);
            for (int m = (int)Math.Floor(midi); m <= (int)Math.Ceiling(midi); m++)
            {
                if (m < LowMidi || m > HighMidi) continue;
                double w = 1 - 2 * Math.Abs(midi - m); // ± half a semitone, so neighbours do not share a bin
                if (w > 0) map.Add((k, m, w));
            }
        }

        var times = new double[frames];
        var chroma = new double[frames * 12];
        var bass = new double[frames * 12];
        var semitone = new double[HighMidi + 1];
        for (int f = 0; f < frames; f++)
        {
            int centre = f * Hop;
            for (int i = 0; i < Size; i++)
            {
                int s = centre - Size / 2 + i;
                re[i] = s >= 0 && s < audio.Length ? audio[s] * window[i] : 0;
                im[i] = 0;
            }
            fft.Transform(re, im, inverse: false);
            Array.Clear(semitone);
            foreach (var (bin, m, w) in map) semitone[m] += w * (re[bin] * re[bin] + im[bin] * im[bin]);

            double max = 0;
            for (int m = LowMidi; m <= HighMidi; m++)
            {
                semitone[m] = Math.Sqrt(semitone[m]); // magnitude (log compression flattened the chroma too much)
                max = Math.Max(max, semitone[m]);
            }
            for (int m = LowMidi; m <= HighMidi; m++)
            {
                double v = semitone[m];
                if (max <= 0 || v < options.Floor * max) continue;
                chroma[f * 12 + m % 12] += v * FrameChroma.PitchWeight(m, options);
                if (m >= options.BassFrom && m <= options.BassTo) bass[f * 12 + m % 12] += v;
            }
            times[f] = (double)centre / Sr;
        }
        return new ChromaFrames(times, chroma, bass);
    }
}
