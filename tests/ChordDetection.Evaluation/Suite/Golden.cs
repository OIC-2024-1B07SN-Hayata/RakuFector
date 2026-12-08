using System.Globalization;
using System.Text;

namespace ChordDetection.Evaluation.Suite;

/// <summary>A stretch where the saved chord sequence and the new one differ.</summary>
public sealed record GoldenDiff(double Start, double End, string Before, string After)
{
    public override string ToString() => string.Create(CultureInfo.InvariantCulture, $"{Start:0.000}〜{End:0.000}: {Before} → {After}");
}

/// <summary>Regression check: chord sequences saved as "start,end,chord" text and compared with the next run (not used for pass / fail).</summary>
public static class Golden
{
    public const string None = "（なし）";

    public static string Format(IEnumerable<(double Start, double End, string Name)> spans)
    {
        var sb = new StringBuilder();
        foreach (var (s, e, n) in spans)
            sb.Append(s.ToString("0.000", CultureInfo.InvariantCulture)).Append(',').Append(e.ToString("0.000", CultureInfo.InvariantCulture)).Append(',').Append(n).Append('\n');
        return sb.ToString();
    }

    public static List<(double Start, double End, string Name)> Parse(string text)
    {
        var result = new List<(double, double, string)>();
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var c = line.Split(',', 3);
            if (c.Length == 3 && double.TryParse(c[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double s)
                && double.TryParse(c[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double e))
                result.Add((s, e, c[2]));
        }
        return result;
    }

    /// <summary>Every stretch whose chord differs (both texts as written by <see cref="Format"/>); empty when they are the same.</summary>
    public static List<GoldenDiff> Compare(string before, string after)
    {
        var a = Parse(before);
        var b = Parse(after);
        var bounds = new SortedSet<double>();
        foreach (var (s, e, _) in a.Concat(b)) { bounds.Add(s); bounds.Add(e); }
        var points = bounds.ToList();
        string At(List<(double Start, double End, string Name)> spans, double t) =>
            spans.FirstOrDefault(x => x.Start <= t && t < x.End).Name ?? None;
        var diffs = new List<GoldenDiff>();
        for (int i = 0; i + 1 < points.Count; i++)
        {
            double mid = (points[i] + points[i + 1]) / 2;
            string x = At(a, mid), y = At(b, mid);
            if (x == y) continue;
            if (diffs.Count > 0 && diffs[^1].End == points[i] && diffs[^1].Before == x && diffs[^1].After == y)
                diffs[^1] = diffs[^1] with { End = points[i + 1] };
            else diffs.Add(new GoldenDiff(points[i], points[i + 1], x, y));
        }
        return diffs;
    }
}
