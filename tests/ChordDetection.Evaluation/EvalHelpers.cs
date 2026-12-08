using System.Globalization;
using ChordDetection.Core.Chords;

/// <summary>Small helpers shared by the evaluation commands (formatting, arguments, comparing outputs).</summary>
public static partial class GuitarSetEval
{
    /// <summary>The value after <paramref name="name"/> on the command line; null when missing or followed by another flag.</summary>
    private static string? ArgOf(string[] args, string name) =>
        args.SkipWhile(a => a != name).Skip(1).FirstOrDefault() is { } v && !v.StartsWith("--") ? v : null;

    /// <summary>A share as a percentage with one decimal ("81.4%"); "—" for NaN.</summary>
    private static string P(double v) => double.IsNaN(v) ? "—" : (v * 100).ToString("0.0", CultureInfo.InvariantCulture) + "%";

    /// <summary>A difference of shares in points with a sign ("+0.38"); "—" for NaN.</summary>
    private static string D(double v) => double.IsNaN(v) ? "—" : (v >= 0 ? "+" : "") + (v * 100).ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>A ratio with two decimals ("1.19"); "—" for NaN.</summary>
    private static string R(double v) => double.IsNaN(v) ? "—" : v.ToString("0.00", CultureInfo.InvariantCulture);

    /// <summary>
    /// The first difference between two chord sequences (count, name, start and end; the confidence too when
    /// <paramref name="withConfidence"/>), or null when they are the same.
    /// </summary>
    private static string? FirstMismatch(IReadOnlyList<DetectedChord> a, IReadOnlyList<DetectedChord> b, bool withConfidence = false)
    {
        if (a.Count != b.Count) return $"区間の数 {a.Count} ≠ {b.Count}";
        for (int i = 0; i < a.Count; i++)
        {
            var (x, y) = (a[i], b[i]);
            bool same = x.Chord.Name == y.Chord.Name && Math.Abs(x.StartSeconds - y.StartSeconds) < 1e-9 && Math.Abs(x.EndSeconds - y.EndSeconds) < 1e-9
                && (!withConfidence || Math.Abs((x.Chord.Confidence ?? 0) - (y.Chord.Confidence ?? 0)) < 1e-9);
            if (!same) return string.Create(CultureInfo.InvariantCulture, $"{x.StartSeconds:0.00}秒 {x.Chord.Name} ≠ {y.StartSeconds:0.00}秒 {y.Chord.Name}");
        }
        return null;
    }
}
