namespace ChordDetection.Core.Music;

/// <summary>Reference pitch (基準ピッチ) arithmetic for analysing instruments not tuned to A4 = 440 Hz.</summary>
public static class Tuning
{
    /// <summary>A4 of the pitch model: Basic Pitch's note bins are fixed to 440 Hz.</summary>
    public const int StandardHz = 440;

    /// <summary>
    /// Sample rate to declare for audio tuned to <paramref name="tuningHz"/> so that resampling moves every frequency
    /// by 440 / <paramref name="tuningHz"/>, e.g. 44,100 Hz at 442 Hz → 43,900.
    /// </summary>
    public static int RetunedSampleRate(int sampleRate, int tuningHz)
    {
        if (tuningHz <= 0) throw new ArgumentOutOfRangeException(nameof(tuningHz));
        return (int)Math.Round(sampleRate * (double)StandardHz / tuningHz);
    }

    /// <summary>Factor that brings times of the retuned analysis back to real time (declared ÷ real rate).</summary>
    public static double TimeFactor(int sampleRate, int tuningHz) =>
        sampleRate <= 0 ? 1 : (double)RetunedSampleRate(sampleRate, tuningHz) / sampleRate;
}
