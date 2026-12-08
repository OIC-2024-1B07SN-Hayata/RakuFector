using System.Globalization;
using System.Text;
using ChordDetection.Core.Chords;
using ChordDetection.Core.Evaluation;
using ChordDetection.Core.Models;

namespace ChordDetection.Evaluation.Suite;

/// <summary>
/// One reference span of the suite.
/// <paramref name="MajMin"/>: "C" / "Am" / "N", or null when it is not scored (sus, dim, … or X).
/// <paramref name="Bass"/>: pitch class of the bass when the label tells it (an app name without a slash means the root), else null.
/// <paramref name="Unknown"/>: X, left out of every metric (accuracy, changes, boundaries, flickers).
/// </summary>
public sealed record RefSpan(double Start, double End, string Name, string? MajMin, int? Bass, bool Unknown)
{
    /// <summary>Other accepted answers ("Bm|D/A": D/A here); predicting one of them counts as this span's answer.</summary>
    public IReadOnlyList<RefSpan> Alternatives { get; init; } = [];

    public MajMinSpan ToMajMin() => new(Start, End, Unknown ? null : MajMin, Name);
}

/// <summary>One estimated span: major / minor label ("C", "Am", "N", "X" = outside the vocabulary) and the bass shown.</summary>
public sealed record PredSpan(double Start, double End, string MajMin, int? Bass);

/// <summary>Reading, writing and checking the suite's label files (start_sec,end_sec,chord in the app's names, X = unsure).</summary>
public static class SuiteLabels
{
    public const string Unknown = "X";

    /// <summary>"Am/C" from a major / minor label and a bass pitch class (no slash for the root).</summary>
    public static string AppName(string majMin, int? bass)
    {
        if (majMin is MajMinLabels.NoChord) return "N";
        int root = MajMinLabels.Root(majMin);
        return bass is int b && root >= 0 && (b % 12 + 12) % 12 != root ? majMin + "/" + PitchClasses.Name((b % 12 + 12) % 12) : majMin;
    }

    /// <summary>One chord name of a label file → span; false when the name cannot be read.</summary>
    public static bool TryParseName(string text, double start, double end, ChordNameParser parser, out RefSpan span)
    {
        text = text.Trim();
        if (text.Contains('|'))
        {
            // "Bm|D/A": the first name is the span, the others are accepted too.
            var parts = text.Split('|', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
            var read = new List<RefSpan>();
            foreach (var part in parts)
            {
                if (part.Contains('|') || !TryParseName(part, start, end, parser, out var one) || one.Unknown) { span = new RefSpan(start, end, text, null, null, false); return false; }
                read.Add(one);
            }
            if (read.Count == 0) { span = new RefSpan(start, end, text, null, null, false); return false; }
            span = read[0] with { Name = text, Alternatives = read.Skip(1).ToList() };
            return true;
        }
        if (text == Unknown) { span = new RefSpan(start, end, text, null, null, true); return true; }
        if (!parser.TryParse(text, out var chord)) { span = new RefSpan(start, end, text, null, null, false); return false; }
        if (chord.IsNoChord) { span = new RefSpan(start, end, "N", MajMinLabels.NoChord, null, false); return true; }
        string label = MajMinLabels.FromChord(chord);
        span = new RefSpan(start, end, text, label == MajMinLabels.Other ? null : label, chord.Bass, false);
        return true;
    }

    /// <summary>A label file; problems (unreadable lines and names) are returned instead of thrown.</summary>
    public static (List<RefSpan> Spans, List<string> Problems) Read(IEnumerable<string> lines)
    {
        var parser = new ChordNameParser();
        var spans = new List<RefSpan>();
        var problems = new List<string>();
        int lineNo = 0;
        bool first = true;
        foreach (var raw in lines)
        {
            lineNo++;
            var line = raw.Trim().TrimStart('﻿');
            if (line.Length == 0 || line.StartsWith('#')) continue;
            var cols = line.Split(',', StringSplitOptions.TrimEntries);
            bool isFirst = first;
            first = false;
            if (cols.Length < 3) { problems.Add($"{lineNo}行目: 「開始,終了,コード」の3列が必要です"); continue; }
            bool okStart = double.TryParse(cols[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double start);
            if (!okStart && isFirst) continue; // header
            if (!okStart || !double.TryParse(cols[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double end))
            {
                problems.Add($"{lineNo}行目: 時刻が数値ではありません");
                continue;
            }
            if (!TryParseName(cols[2], start, end, parser, out var span)) problems.Add($"{lineNo}行目: コード名 '{cols[2]}' を読めません");
            else spans.Add(span);
        }
        return (spans, problems);
    }

    /// <summary>
    /// Checks a label file against the length of its audio: names readable, every span longer than zero, in order, no
    /// overlaps, no gaps, covering 0 … <paramref name="durationSeconds"/> (within <paramref name="tolerance"/> seconds).
    /// </summary>
    public static List<string> Validate(IEnumerable<string> lines, double durationSeconds, double tolerance = 0.02)
    {
        var (spans, problems) = Read(lines);
        if (spans.Count == 0) { problems.Add("区間が1つもありません"); return problems; }
        string T(double s) => s.ToString("0.000", CultureInfo.InvariantCulture);
        if (spans[0].Start > tolerance) problems.Add($"隙間: 0.000〜{T(spans[0].Start)}（最初の区間の前）");
        for (int i = 0; i < spans.Count; i++)
        {
            var s = spans[i];
            if (s.End <= s.Start) problems.Add($"長さが0以下: {T(s.Start)}〜{T(s.End)} {s.Name}");
            if (i == 0) continue;
            var p = spans[i - 1];
            if (s.Start < p.Start) problems.Add($"順番が逆: {T(p.Start)} の後に {T(s.Start)}");
            else if (s.Start < p.End - tolerance) problems.Add($"重なり: {T(p.Start)}〜{T(p.End)} {p.Name} と {T(s.Start)}〜{T(s.End)} {s.Name}");
            else if (s.Start > p.End + tolerance) problems.Add($"隙間: {T(p.End)}〜{T(s.Start)}");
        }
        double last = spans.Max(s => s.End);
        if (last < durationSeconds - tolerance) problems.Add($"隙間: {T(last)}〜{T(durationSeconds)}（最後の区間の後。音声の長さ {T(durationSeconds)} 秒）");
        if (last > durationSeconds + 0.5) problems.Add($"音声より長い: 最後の区間が {T(last)} 秒で終わる（音声 {T(durationSeconds)} 秒）");
        return problems;
    }

    public static string Write(IEnumerable<(double Start, double End, string Name)> spans)
    {
        var sb = new StringBuilder("start_sec,end_sec,chord\n");
        foreach (var (s, e, n) in spans)
            sb.Append(s.ToString("0.000", CultureInfo.InvariantCulture)).Append(',').Append(e.ToString("0.000", CultureInfo.InvariantCulture)).Append(',').Append(n).Append('\n');
        return sb.ToString();
    }

    /// <summary>GuitarSet span (Harte label kept in <see cref="MajMinSpan.Original"/>) → suite span with its bass.</summary>
    public static RefSpan FromGuitarSet(MajMinSpan s)
    {
        bool unknown = s.Original.Trim() == Unknown;
        return new RefSpan(s.StartSeconds, s.EndSeconds, s.Original, s.Label, s.Label is null or MajMinLabels.NoChord ? null : HarteBass(s.Original), unknown);
    }

    /// <summary>Bass pitch class of a Harte label ("A:min7/b3" → C, "G:7" → G); null for N, X or an unreadable label.</summary>
    public static int? HarteBass(string harte)
    {
        string text = harte.Trim();
        if (text is "N" or "X" or "") return null;
        int slash = text.IndexOf('/');
        string main = slash >= 0 ? text[..slash] : text;
        int colon = main.IndexOf(':');
        if (!PitchClasses.TryParse(colon >= 0 ? main[..colon] : main, out int root)) return null;
        if (slash < 0) return root;
        string degree = text[(slash + 1)..];
        int shift = 0, i = 0;
        for (; i < degree.Length && degree[i] is 'b' or '#'; i++) shift += degree[i] == 'b' ? -1 : 1;
        if (!int.TryParse(degree[i..], out int d) || d < 1) return null;
        int[] steps = [0, 2, 4, 5, 7, 9, 11];
        int semis = steps[(d - 1) % 7] + 12 * ((d - 1) / 7) + shift;
        return ((root + semis) % 12 + 12) % 12;
    }
}
