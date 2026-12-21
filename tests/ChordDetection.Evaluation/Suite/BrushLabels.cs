using System.Text.Json;
using System.Text.RegularExpressions;

namespace ChordDetection.Evaluation.Suite;

/// <summary>What was played in a recording, from its file name.</summary>
public enum BrushTakeKind { BrushOnly, ChordOnly, Mix }

/// <summary>A stretch of a mix_* recording played without a click: <see cref="Kind"/> is 'C' (chord) or 'B' (brush stroke).</summary>
public sealed record BrushRange(double From, double To, char Kind);

/// <summary>Where the chords and the brush strokes of a mix_* recording are: a repeated 16th-note pattern, or time ranges.</summary>
/// <param name="Pattern">One letter per 16th note from bar 1 on, repeated: C = chord, B = brush stroke, - = not used.</param>
/// <param name="Ranges">Instead of the pattern (Bpm, BarOneSeconds and Pattern are then unused): the time outside every range is not used.</param>
/// <param name="Margin">With ranges: the frames this close to the edge of a range are not used either (s), as the edges were judged by ear.</param>
public sealed record BrushPattern(double Bpm, double BarOneSeconds, string Pattern, IReadOnlyList<BrushRange>? Ranges = null, double Margin = 0)
{
    public double CellSeconds => 60 / Bpm / 4;

    /// <summary>The letter at <paramref name="t"/>; '-' before bar 1, or outside the ranges and within <see cref="Margin"/> of their edges.</summary>
    public char At(double t) => Ranges is { } r
        ? r.FirstOrDefault(x => t >= x.From + Margin && t < x.To - Margin)?.Kind ?? '-'
        : t < BarOneSeconds ? '-' : Cell((int)Math.Floor((t - BarOneSeconds) / CellSeconds + 1e-9));

    private char Cell(int i) => i < 0 ? '-' : Pattern[i % Pattern.Length];

    /// <summary>Distance from <paramref name="t"/> to the nearest line between 16th notes with different letters.</summary>
    public double ToBoundary(double t)
    {
        if (Ranges is { } r) return r.Count == 0 ? double.PositiveInfinity : r.Min(x => Math.Min(Math.Abs(t - x.From), Math.Abs(t - x.To)));
        int cell = (int)Math.Floor((t - BarOneSeconds) / CellSeconds + 1e-9);
        double best = double.PositiveInfinity;
        for (int line = cell - Pattern.Length; line <= cell + Pattern.Length + 1; line++)
            if (Cell(line - 1) != Cell(line)) best = Math.Min(best, Math.Abs(t - (BarOneSeconds + line * CellSeconds)));
        return best;
    }

    /// <summary>
    /// {"bpm":160,"beatsPerBar":4,"barOneSeconds":1.5,"pattern":"CBBB"}, or without a click
    /// {"margin":0.3,"ranges":[{"from":0.5,"to":3.0,"kind":"C"},{"from":3.3,"to":4.0,"kind":"B"}]}
    /// </summary>
    public static BrushPattern Read(string json)
    {
        using var d = JsonDocument.Parse(json);
        var r = d.RootElement;
        if (r.TryGetProperty("ranges", out var rs))
        {
            var ranges = rs.EnumerateArray().Select(x => new BrushRange(x.GetProperty("from").GetDouble(), x.GetProperty("to").GetDouble(),
                char.ToUpperInvariant(x.GetProperty("kind").GetString() is [var k] ? k : '?'))).OrderBy(x => x.From).ToList();
            double margin = r.TryGetProperty("margin", out var m) ? m.GetDouble() : 0;
            if (ranges.Count == 0 || ranges.Any(x => x.Kind is not ('C' or 'B') || !(x.To > x.From)) || margin < 0
                || ranges.Zip(ranges.Skip(1)).Any(z => z.Second.From < z.First.To))
                throw new InvalidDataException("ranges は from < to、kind が C か B、重ならないことが必要です");
            return new BrushPattern(0, 0, "", ranges, margin);
        }
        double bpm = r.GetProperty("bpm").GetDouble(), one = r.GetProperty("barOneSeconds").GetDouble();
        string pattern = r.GetProperty("pattern").GetString()!.ToUpperInvariant();
        if (!(bpm is > 0 and < 1000) || pattern.Length == 0 || pattern.Any(c => c is not ('C' or 'B' or '-')))
            throw new InvalidDataException("bpm > 0 と、C・B・- だけの pattern が必要です");
        return new BrushPattern(bpm, one, pattern);
    }
}

/// <param name="SilenceDb">Frames quieter than this (dBFS) are not used; the app's silence limit.</param>
/// <param name="StrokeSkip">Frames this long after a stroke are not used (s).</param>
/// <param name="BoundarySkip">Frames this close to a change between chord and brush stroke are not used (s).</param>
public sealed record BrushLabelOptions(double SilenceDb = -45, double StrokeSkip = 0.02, double BoundarySkip = 0.02);

/// <summary>The answer of every frame, from the way the recording was made (nothing is labelled by hand).</summary>
public static class BrushLabels
{
    public const sbyte Unused = -1, Chord = 0, Brush = 1;

    /// <summary>brush_only_*, chord_only_* or mix_*; null for any other name.</summary>
    public static BrushTakeKind? KindOf(string fileName)
    {
        string n = Path.GetFileName(fileName).ToLowerInvariant();
        return n.StartsWith("brush_only") ? BrushTakeKind.BrushOnly : n.StartsWith("chord_only") ? BrushTakeKind.ChordOnly
            : n.StartsWith("mix") ? BrushTakeKind.Mix : null;
    }

    /// <summary>The recording's day from its folder (yyyyMMdd); "" when there is none.</summary>
    public static string DayOf(string path) =>
        Path.GetFileName(Path.GetDirectoryName(path)) is { } d && Regex.IsMatch(d, @"^\d{8}$") ? d : "";

    /// <param name="times">Time of every frame.</param>
    /// <param name="level">Level of every frame (dBFS).</param>
    /// <param name="strokes">Stroke times (ascending).</param>
    /// <param name="pattern">Needed for <see cref="BrushTakeKind.Mix"/>.</param>
    public static sbyte[] Of(BrushTakeKind kind, double[] times, double[] level, IReadOnlyList<double> strokes, BrushPattern? pattern, BrushLabelOptions o)
    {
        if (kind == BrushTakeKind.Mix && pattern is null) throw new ArgumentNullException(nameof(pattern));
        var labels = new sbyte[times.Length];
        int s = -1;
        for (int i = 0; i < labels.Length; i++)
        {
            double t = times[i];
            while (s + 1 < strokes.Count && strokes[s + 1] <= t) s++;
            bool justStruck = s >= 0 && t - strokes[s] < o.StrokeSkip;
            labels[i] = level[i] < o.SilenceDb || justStruck ? Unused : kind switch
            {
                BrushTakeKind.BrushOnly => Brush,
                BrushTakeKind.ChordOnly => Chord,
                _ => pattern!.ToBoundary(t) < o.BoundarySkip ? Unused : pattern.At(t) switch { 'B' => Brush, 'C' => Chord, _ => Unused },
            };
        }
        return labels;
    }
}
