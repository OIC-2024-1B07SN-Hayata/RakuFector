using ChordDetection.Core.Evaluation;

namespace ChordDetection.Evaluation.Suite;

/// <summary>How boundaries and flickers are judged (from the suite's settings).</summary>
public sealed record MetricOptions(double BoundaryToleranceSeconds = 0.15, double BoundaryToleranceBeats = 0.5, double FlickerMaxBeats = 1.0,
    double DefaultBeatSeconds = 0.5);

/// <summary>
/// Every number of one take (or several added up). Time outside X spans only.
/// </summary>
public sealed record SuiteScore(
    double ScoredSeconds, double CorrectSeconds, double RootCorrectSeconds,
    double BassScoredSeconds, double BassCorrectSeconds,
    int PredChanges, int RefChanges, int BoundaryHits, int Flickers, double EvaluatedSeconds)
{
    public double Accuracy => ScoredSeconds > 0 ? CorrectSeconds / ScoredSeconds : double.NaN;
    public double RootAccuracy => ScoredSeconds > 0 ? RootCorrectSeconds / ScoredSeconds : double.NaN;
    public double BassAccuracy => BassScoredSeconds > 0 ? BassCorrectSeconds / BassScoredSeconds : double.NaN;
    public double Precision => PredChanges > 0 ? (double)BoundaryHits / PredChanges : double.NaN;
    public double Recall => RefChanges > 0 ? (double)BoundaryHits / RefChanges : double.NaN;

    /// <summary>F of the change points; 1 when neither side changes.</summary>
    public double BoundaryF => PredChanges + RefChanges == 0 ? 1 : 2.0 * BoundaryHits / (PredChanges + RefChanges);

    /// <summary>Estimated changes ÷ reference changes (1 is best).</summary>
    public double ChangeRatio => RefChanges > 0 ? (double)PredChanges / RefChanges : double.NaN;

    public double ChangesPerMinute => EvaluatedSeconds > 0 ? PredChanges * 60 / EvaluatedSeconds : 0;
    public double RefChangesPerMinute => EvaluatedSeconds > 0 ? RefChanges * 60 / EvaluatedSeconds : 0;
    public double FlickersPerMinute => EvaluatedSeconds > 0 ? Flickers * 60 / EvaluatedSeconds : 0;

    public static SuiteScore Sum(IEnumerable<SuiteScore> all)
    {
        var l = all.ToList();
        return new SuiteScore(l.Sum(m => m.ScoredSeconds), l.Sum(m => m.CorrectSeconds), l.Sum(m => m.RootCorrectSeconds),
            l.Sum(m => m.BassScoredSeconds), l.Sum(m => m.BassCorrectSeconds), l.Sum(m => m.PredChanges), l.Sum(m => m.RefChanges),
            l.Sum(m => m.BoundaryHits), l.Sum(m => m.Flickers), l.Sum(m => m.EvaluatedSeconds));
    }
}

/// <summary>The suite's metrics: accuracy (major / minor), root, with bass, change-point F, change ratio and one-beat flickers.</summary>
public static class SuiteMetrics
{
    /// <param name="beats">Beat times for the tolerances (null or fewer than 2: the default beat length).</param>
    public static SuiteScore Measure(IReadOnlyList<RefSpan> reference, IReadOnlyList<PredSpan> estimate, IReadOnlyList<double>? beats,
        double durationSeconds, MetricOptions? options = null)
    {
        options ??= new MetricOptions();
        var refs = reference.Where(r => r.End > r.Start).OrderBy(r => r.Start).ToList();
        var est = ResolveAlternatives(refs, estimate.Where(e => e.End > e.Start).OrderBy(e => e.Start).ToList());
        var unknown = refs.Where(r => r.Unknown).Select(r => (r.Start, r.End)).ToList();

        // Accuracy and root: the existing evaluator (X → not scored).
        var mm = MajMinEvaluator.Measure(refs.Select(r => r.ToMajMin()).ToList(), est.Select(e => (e.Start, e.End, e.MajMin)).ToList(), durationSeconds);

        // With bass: reference time with a chord whose bass is known; right when the label and the bass are both right.
        double bassScored = 0, bassCorrect = 0;
        foreach (var r in refs)
        {
            if (r.Unknown || r.MajMin is null or MajMinLabels.NoChord || r.Bass is null) continue;
            bassScored += r.End - r.Start;
            foreach (var e in est)
            {
                double o = Math.Min(r.End, e.End) - Math.Max(r.Start, e.Start);
                if (o > 0 && e.MajMin == r.MajMin && e.Bass is int b && (b % 12 + 12) % 12 == r.Bass) bassCorrect += o;
            }
        }

        // Change points outside X.
        bool InUnknown(double t) => unknown.Any(u => t >= u.Start - 1e-9 && t <= u.End + 1e-9);
        var refBounds = Boundaries(refs.Select(r => (r.Start, r.End, Key: r.Unknown ? null : r.MajMin ?? "?" + r.Name)).ToList())
            .Where(t => !InUnknown(t)).ToList();
        var merged = Merge(est);
        var estBounds = Boundaries(merged.Select(e => (e.Start, e.End, Key: (string?)e.MajMin)).ToList()).Where(t => !InUnknown(t)).ToList();
        int hits = Match(estBounds, refBounds, t => Tolerance(t, beats, options));

        // One-beat flickers: a span no longer than a beat between two spans of the same other chord, where the reference differs.
        int flickers = 0;
        for (int i = 1; i + 1 < merged.Count; i++)
        {
            var (p, c, n) = (merged[i - 1], merged[i], merged[i + 1]);
            if (p.End < c.Start - 1e-6 || c.End < n.Start - 1e-6) continue;
            if (p.MajMin != n.MajMin || c.MajMin == p.MajMin) continue;
            if (InUnknown((c.Start + c.End) / 2)) continue;
            if (MajorityLabel(refs, c.Start, c.End) == c.MajMin) continue; // the reference has this chord here too: a real change
            if (c.End - c.Start <= BeatLength((c.Start + c.End) / 2, beats, options) * options.FlickerMaxBeats * 1.05) flickers++;
        }

        double unknownSeconds = unknown.Sum(u => Math.Max(0, Math.Min(u.End, durationSeconds) - Math.Max(0, u.Start)));
        return new SuiteScore(mm.ScoredSeconds, mm.CorrectSeconds, mm.CorrectSeconds + mm.QualitySeconds, bassScored, bassCorrect,
            estBounds.Count, refBounds.Count, hits, flickers, Math.Max(0, durationSeconds - unknownSeconds));
    }

    /// <summary>
    /// Inside a reference span with alternatives ("Bm|D/A"), an estimate equal to one of them is rewritten as the span's own
    /// answer (label, and bass when the alternative's bass matches), so every metric counts it as right. Estimates are cut
    /// at the edges of such spans; everything else is returned unchanged.
    /// </summary>
    public static List<PredSpan> ResolveAlternatives(IReadOnlyList<RefSpan> refs, List<PredSpan> est)
    {
        var withAlt = refs.Where(r => r.Alternatives.Count > 0 && !r.Unknown).ToList();
        if (withAlt.Count == 0) return est;
        var result = new List<PredSpan>();
        foreach (var e in est)
        {
            var cuts = new SortedSet<double> { e.Start, e.End };
            foreach (var r in withAlt)
            {
                if (r.Start > e.Start && r.Start < e.End) cuts.Add(r.Start);
                if (r.End > e.Start && r.End < e.End) cuts.Add(r.End);
            }
            var points = cuts.ToList();
            for (int i = 0; i + 1 < points.Count; i++)
            {
                double a = points[i], b = points[i + 1], mid = (a + b) / 2;
                var piece = e with { Start = a, End = b };
                var r = withAlt.FirstOrDefault(x => x.Start <= mid && mid < x.End);
                if (r is not null && piece.MajMin != r.MajMin)
                {
                    var alt = r.Alternatives.FirstOrDefault(x => x.MajMin == piece.MajMin);
                    if (alt is not null)
                    {
                        bool bassMatches = alt.Bass is null || piece.Bass is int pb && (pb % 12 + 12) % 12 == alt.Bass;
                        piece = piece with { MajMin = r.MajMin!, Bass = bassMatches ? r.Bass : piece.Bass };
                    }
                }
                result.Add(piece);
            }
        }
        return result;
    }

    /// <summary>The reference label with the longest overlap of [start, end) (null when none).</summary>
    internal static string? MajorityLabel(IReadOnlyList<RefSpan> refs, double start, double end)
    {
        string? best = null;
        double most = 0;
        foreach (var r in refs)
        {
            double o = Math.Min(end, r.End) - Math.Max(start, r.Start);
            if (o > most) { most = o; best = r.Unknown ? null : r.MajMin; }
        }
        return best;
    }

    /// <summary>Adjacent spans with the same label joined (a gap stays a gap).</summary>
    public static List<PredSpan> Merge(IReadOnlyList<PredSpan> spans)
    {
        var merged = new List<PredSpan>();
        foreach (var s in spans.OrderBy(s => s.Start))
        {
            if (merged.Count > 0 && merged[^1].MajMin == s.MajMin && s.Start <= merged[^1].End + 1e-6)
                merged[^1] = merged[^1] with { End = Math.Max(merged[^1].End, s.End) };
            else merged.Add(s);
        }
        return merged;
    }

    /// <summary>Times where the label changes; a gap counts as N; a null key (X) never makes a boundary on either side.</summary>
    public static List<double> Boundaries(IReadOnlyList<(double Start, double End, string? Key)> spans)
    {
        var result = new List<double>();
        for (int i = 1; i < spans.Count; i++)
        {
            var (p, c) = (spans[i - 1], spans[i]);
            if (p.Key is null || c.Key is null) continue;
            if (c.Start > p.End + 1e-6)
            {
                if (p.Key != MajMinLabels.NoChord) result.Add(p.End);
                if (c.Key != MajMinLabels.NoChord) result.Add(c.Start);
            }
            else if (p.Key != c.Key) result.Add(c.Start);
        }
        return result;
    }

    /// <summary>One-to-one matches of estimated and reference change points, closest pairs first.</summary>
    public static int Match(IReadOnlyList<double> estimated, IReadOnlyList<double> reference, Func<double, double> toleranceAt)
    {
        var pairs = new List<(double D, int E, int R)>();
        for (int e = 0; e < estimated.Count; e++)
            for (int r = 0; r < reference.Count; r++)
            {
                double d = Math.Abs(estimated[e] - reference[r]);
                if (d <= toleranceAt(reference[r]) + 1e-9) pairs.Add((d, e, r));
            }
        var usedE = new HashSet<int>();
        var usedR = new HashSet<int>();
        int hits = 0;
        foreach (var (_, e, r) in pairs.OrderBy(p => p.D).ThenBy(p => p.R).ThenBy(p => p.E))
            if (usedE.Add(e)) { if (usedR.Add(r)) hits++; else usedE.Remove(e); }
        return hits;
    }

    /// <summary>The smaller of half a beat and the fixed tolerance.</summary>
    public static double Tolerance(double t, IReadOnlyList<double>? beats, MetricOptions o) =>
        Math.Min(BeatLength(t, beats, o) * o.BoundaryToleranceBeats, o.BoundaryToleranceSeconds);

    /// <summary>Length of the beat around <paramref name="t"/> (the nearest one outside the beats).</summary>
    public static double BeatLength(double t, IReadOnlyList<double>? beats, MetricOptions o)
    {
        if (beats is null || beats.Count < 2) return o.DefaultBeatSeconds;
        int i = 0;
        while (i + 2 < beats.Count && beats[i + 1] <= t) i++;
        return beats[i + 1] - beats[i];
    }
}
