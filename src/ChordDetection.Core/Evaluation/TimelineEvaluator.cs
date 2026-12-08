using ChordDetection.Core.Chords;

namespace ChordDetection.Core.Evaluation;

/// <summary>Frame-wise chord accuracy, false detections, flicker and change latency of one result against labels.</summary>
public sealed record TimelineMetrics(
    double Accuracy, double LabelledSeconds,
    double FalseRate, double SilentSeconds,
    int Changes, int TrueChanges, double DurationSeconds,
    double LatencySumMs, int LatencyCount, int Missed)
{
    public double FlickerPerSecond => DurationSeconds > 0 ? Changes / DurationSeconds : 0;
    public double TrueChangesPerSecond => DurationSeconds > 0 ? TrueChanges / DurationSeconds : 0;
    public double LatencyMs => LatencyCount > 0 ? LatencySumMs / LatencyCount : double.NaN;

    /// <summary>Changes of the shown chord per bar of <paramref name="barSeconds"/> (ちらつき).</summary>
    public double FlickerPerBar(double barSeconds) => barSeconds > 0 && DurationSeconds > 0 ? Changes * barSeconds / DurationSeconds : 0;

    /// <summary>True changes per bar of <paramref name="barSeconds"/>.</summary>
    public double TrueChangesPerBar(double barSeconds) => barSeconds > 0 && DurationSeconds > 0 ? TrueChanges * barSeconds / DurationSeconds : 0;

    /// <summary>Share of all labelled time (chords and N.C.) shown correctly: a chord where there is one, nothing where there is none.</summary>
    public double OverallAccuracy
    {
        get
        {
            double total = LabelledSeconds + SilentSeconds;
            if (total <= 0) return double.NaN;
            double chords = double.IsNaN(Accuracy) ? 0 : Accuracy * LabelledSeconds;
            double silence = double.IsNaN(FalseRate) ? 0 : (1 - FalseRate) * SilentSeconds;
            return (chords + silence) / total;
        }
    }

    /// <summary>Adds up several results (weighted by their lengths).</summary>
    public static TimelineMetrics Sum(IEnumerable<TimelineMetrics> all)
    {
        var list = all.ToList();
        double labelled = list.Sum(m => m.LabelledSeconds), silent = list.Sum(m => m.SilentSeconds);
        return new TimelineMetrics(
            labelled > 0 ? list.Sum(m => m.Accuracy * m.LabelledSeconds) / labelled : double.NaN, labelled,
            silent > 0 ? list.Sum(m => m.FalseRate * m.SilentSeconds) / silent : double.NaN, silent,
            list.Sum(m => m.Changes), list.Sum(m => m.TrueChanges), list.Sum(m => m.DurationSeconds),
            list.Sum(m => m.LatencySumMs), list.Sum(m => m.LatencyCount), list.Sum(m => m.Missed));
    }
}

/// <summary>
/// Compares a chord timeline with labels: accuracy every 10 ms, chords shown where the answer is N.C., how often the shown
/// chord changes (ちらつき) and how far detected changes are from the true ones.
/// </summary>
public static class TimelineEvaluator
{
    /// <summary>Metrics of <paramref name="chords"/> against <paramref name="labels"/> (N.C. labels = no chord should be shown).</summary>
    /// <param name="latencyWindow">A true change with no detected change within this many seconds counts as missed.</param>
    public static TimelineMetrics Measure(IReadOnlyList<ChordLabel> labels, IReadOnlyList<DetectedChord> chords, double duration,
        ChordSimplifier simplifier, DisplayLevel level = DisplayLevel.Detailed, double latencyWindow = 1.0)
    {
        const double step = 0.01;
        var ordered = chords.OrderBy(c => c.StartSeconds).ToList();
        DetectedChord? At(double t) => ordered.FirstOrDefault(c => c.StartSeconds <= t && t < c.EndSeconds);
        string Name(ChordResult c) => simplifier.Simplify(c, level).NameWithoutBass;

        double labelled = 0, correct = 0, silent = 0, wrongful = 0;
        foreach (var label in labels)
        {
            for (double t = label.StartSeconds + step / 2; t < label.EndSeconds; t += step)
            {
                var hit = At(t);
                if (label.Chord.IsNoChord)
                {
                    silent += step;
                    if (hit is not null && !hit.Chord.IsNoChord) wrongful += step;
                }
                else
                {
                    labelled += step;
                    if (hit is not null && !hit.Chord.IsNoChord && Name(hit.Chord) == Name(label.Chord)) correct += step;
                }
            }
        }

        // Changes of the shown chord (N.C. gaps are not changes; the same chord after a gap is not a change either).
        var detectedChanges = new List<double>();
        string? last = null;
        foreach (var c in ordered.Where(c => !c.Chord.IsNoChord))
        {
            string name = Name(c.Chord);
            if (last is not null && name != last) detectedChanges.Add(c.StartSeconds);
            last = name;
        }
        var trueChanges = new List<double>();
        string? lastLabel = null;
        foreach (var l in labels.Where(l => !l.Chord.IsNoChord).OrderBy(l => l.StartSeconds))
        {
            string name = Name(l.Chord);
            if (lastLabel is not null && name != lastLabel) trueChanges.Add(l.StartSeconds);
            lastLabel = name;
        }

        double latencySum = 0;
        int latencyCount = 0, missed = 0;
        foreach (double t in trueChanges)
        {
            var near = detectedChanges.Where(d => Math.Abs(d - t) <= latencyWindow).Select(d => d - t).OrderBy(Math.Abs).ToList();
            if (near.Count == 0) { missed++; continue; }
            latencySum += Math.Abs(near[0]) * 1000;
            latencyCount++;
        }
        return new TimelineMetrics(labelled > 0 ? correct / labelled : double.NaN, labelled,
            silent > 0 ? wrongful / silent : double.NaN, silent,
            detectedChanges.Count, trueChanges.Count, duration, latencySum, latencyCount, missed);
    }
}
