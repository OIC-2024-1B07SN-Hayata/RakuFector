using ChordDetection.Core.Chords;

namespace ChordDetection.Core.Evaluation;

/// <summary>
/// Major / minor scores of one take (or several added up), weighted by exact overlap time.
/// Reference spans that are not scored (dim, aug, sus, …) are left out of every number except <see cref="DurationSeconds"/>.
/// </summary>
/// <param name="ScoredSeconds">Reference time that is scored (chords and N).</param>
/// <param name="CorrectSeconds">Scored time where the estimate equals the reference.</param>
/// <param name="QualitySeconds">Same root, major ↔ minor swapped.</param>
/// <param name="RootSeconds">A chord for a chord with another root.</param>
/// <param name="MissedSeconds">N (or nothing) where the reference has a chord.</param>
/// <param name="FalseSeconds">A chord where the reference is N.</param>
/// <param name="OtherSeconds">An estimate outside the vocabulary (dim, sus, …) where the reference has a chord.</param>
/// <param name="Changes">Changes of the estimated label (N included) over the whole take.</param>
/// <param name="ReferenceChanges">Changes of the reference label over the whole take.</param>
public sealed record MajMinMetrics(
    double ScoredSeconds, double CorrectSeconds, double QualitySeconds, double RootSeconds, double MissedSeconds,
    double FalseSeconds, double OtherSeconds, int Changes, int ReferenceChanges, double DurationSeconds)
{
    public double Accuracy => ScoredSeconds > 0 ? CorrectSeconds / ScoredSeconds : double.NaN;

    /// <summary>Share of the scored time with the right root (major / minor may be swapped; N must match N).</summary>
    public double RootAccuracy => ScoredSeconds > 0 ? (CorrectSeconds + QualitySeconds) / ScoredSeconds : double.NaN;

    /// <summary>Changes of the shown chord per minute (ちらつきの目安).</summary>
    public double ChangesPerMinute => DurationSeconds > 0 ? Changes * 60 / DurationSeconds : 0;

    public double ReferenceChangesPerMinute => DurationSeconds > 0 ? ReferenceChanges * 60 / DurationSeconds : 0;

    /// <summary>Share of the scored time of each kind of error.</summary>
    public double Share(double seconds) => ScoredSeconds > 0 ? seconds / ScoredSeconds : double.NaN;

    public static MajMinMetrics Sum(IEnumerable<MajMinMetrics> all)
    {
        var l = all.ToList();
        return new MajMinMetrics(l.Sum(m => m.ScoredSeconds), l.Sum(m => m.CorrectSeconds), l.Sum(m => m.QualitySeconds),
            l.Sum(m => m.RootSeconds), l.Sum(m => m.MissedSeconds), l.Sum(m => m.FalseSeconds), l.Sum(m => m.OtherSeconds),
            l.Sum(m => m.Changes), l.Sum(m => m.ReferenceChanges), l.Sum(m => m.DurationSeconds));
    }
}

/// <summary>Scores a chord timeline against <see cref="MajMinSpan"/> references (exact overlaps, no sampling).</summary>
public static class MajMinEvaluator
{
    /// <param name="durationSeconds">Length of the take; the end of the timeline for the change counts.</param>
    public static MajMinMetrics Measure(IReadOnlyList<MajMinSpan> reference, IReadOnlyList<DetectedChord> estimate, double durationSeconds) =>
        Measure(reference, estimate.Select(c => (c.StartSeconds, c.EndSeconds, MajMinLabels.FromChord(c.Chord))).ToList(), durationSeconds);

    /// <summary>The same with the estimate already as labels ("C", "Am", "N", "X"); time not covered by it counts as N.</summary>
    public static MajMinMetrics Measure(IReadOnlyList<MajMinSpan> reference, IReadOnlyList<(double Start, double End, string Label)> estimate,
        double durationSeconds)
    {
        var est = estimate.Where(e => e.End > e.Start).OrderBy(e => e.Start).ToList();
        var bounds = new SortedSet<double> { 0, durationSeconds };
        foreach (var r in reference) { bounds.Add(r.StartSeconds); bounds.Add(r.EndSeconds); }
        foreach (var e in est) { bounds.Add(e.Start); bounds.Add(e.End); }
        var points = bounds.Where(b => b >= 0).ToList();

        double scored = 0, correct = 0, quality = 0, root = 0, missed = 0, wrongful = 0, other = 0;
        int ri = 0, ei = 0;
        for (int i = 0; i + 1 < points.Count; i++)
        {
            double a = points[i], b = points[i + 1], len = b - a, mid = (a + b) / 2;
            if (len <= 0) continue;
            while (ri < reference.Count && reference[ri].EndSeconds <= mid) ri++;
            if (ri >= reference.Count || reference[ri].StartSeconds > mid) continue; // no reference here
            var r = reference[ri];
            if (r.Label is null) continue; // not scored
            while (ei < est.Count && est[ei].End <= mid) ei++;
            string e = ei < est.Count && est[ei].Start <= mid ? est[ei].Label : MajMinLabels.NoChord;

            scored += len;
            if (e == r.Label) { correct += len; continue; }
            bool refN = r.Label == MajMinLabels.NoChord, estN = e == MajMinLabels.NoChord;
            if (refN) wrongful += len;
            else if (estN) missed += len;
            else if (e == MajMinLabels.Other) other += len;
            else if (MajMinLabels.Root(e) == MajMinLabels.Root(r.Label)) quality += len;
            else root += len;
        }

        return new MajMinMetrics(scored, correct, quality, root, missed, wrongful, other,
            CountChanges(est.Select(e => (e.Start, e.End, e.Label))),
            CountChanges(reference.Select(r => (r.StartSeconds, r.EndSeconds, r.Label ?? MajMinLabels.Other))),
            durationSeconds);
    }

    /// <summary>Changes of label between consecutive spans; a gap counts as N.</summary>
    private static int CountChanges(IEnumerable<(double Start, double End, string Label)> spans)
    {
        int changes = 0;
        string? last = null;
        double lastEnd = 0;
        foreach (var (start, end, label) in spans.OrderBy(s => s.Start))
        {
            if (last is not null && start > lastEnd + 1e-6 && last != MajMinLabels.NoChord) { changes++; last = MajMinLabels.NoChord; }
            if (last is not null && label != last) changes++;
            last = label;
            lastEnd = end;
        }
        return changes;
    }
}
