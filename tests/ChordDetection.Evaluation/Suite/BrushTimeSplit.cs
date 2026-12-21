namespace ChordDetection.Evaluation.Suite;

/// <summary>Where one recording was cut: frames before <see cref="TrainEnd"/> train, frames after <see cref="TestStart"/> test.</summary>
/// <param name="Cut">The point at <c>share</c> of the time from the first to the last labelled frame.</param>
public sealed record BrushCut(string Name, double Cut, double TrainEnd, double TestStart, int TrainFrames, int TestFrames, int Dropped);

/// <summary>
/// Splitting every recording in time for the evaluation when there is only one day of recordings: the first part trains, the
/// last part tests, and the frames around the cut are in neither, so that the context of a frame (±N frames) and the ringing of a
/// stroke cannot carry over. The training itself (<see cref="BrushTrainer"/>) is not changed: the parts are the same recordings
/// with the frames of the other part marked <see cref="BrushLabels.Unused"/>.
/// </summary>
public static class BrushTimeSplit
{
    public const double DefaultTrainShare = 0.7, DefaultGapSeconds = 1.0;

    /// <param name="trainShare">Share of the time (first to last labelled frame) before the cut.</param>
    /// <param name="gapSeconds">Width of the frames dropped around the cut, half before and half after it.</param>
    public static (BrushTrainTake Train, BrushTrainTake Test, BrushCut Cut) Split(BrushTrainTake take, double trainShare = DefaultTrainShare,
        double gapSeconds = DefaultGapSeconds)
    {
        if (trainShare is <= 0 or >= 1) throw new ArgumentOutOfRangeException(nameof(trainShare));
        if (gapSeconds < 0) throw new ArgumentOutOfRangeException(nameof(gapSeconds));
        var times = take.Frames.Times;
        var used = Enumerable.Range(0, take.Labels.Length).Where(i => take.Labels[i] != BrushLabels.Unused).ToList();
        double first = used.Count > 0 ? times[used[0]] : 0, last = used.Count > 0 ? times[used[^1]] : 0;
        double cut = first + trainShare * (last - first), trainEnd = cut - gapSeconds / 2, testStart = cut + gapSeconds / 2;

        var train = new sbyte[take.Labels.Length];
        var test = new sbyte[take.Labels.Length];
        int dropped = 0;
        for (int i = 0; i < take.Labels.Length; i++)
        {
            train[i] = test[i] = BrushLabels.Unused;
            if (take.Labels[i] == BrushLabels.Unused) continue;
            if (times[i] < trainEnd) train[i] = take.Labels[i];
            else if (times[i] > testStart) test[i] = take.Labels[i];
            else dropped++;
        }
        int pct = (int)Math.Round(trainShare * 100);
        return (take with { Name = $"{take.Name} (前{pct}%)", Labels = train }, take with { Name = $"{take.Name} (後{100 - pct}%)", Labels = test },
            new BrushCut(take.Name, cut, trainEnd, testStart, train.Count(l => l != BrushLabels.Unused), test.Count(l => l != BrushLabels.Unused), dropped));
    }

    /// <summary>Area under the ROC curve: the chance that a random positive scores above a random negative (ties count half).</summary>
    public static double Auc(IReadOnlyList<(double Score, bool Positive)> items)
    {
        int positives = items.Count(x => x.Positive), negatives = items.Count - positives;
        if (positives == 0 || negatives == 0) return double.NaN;
        var sorted = items.OrderBy(x => x.Score).ToList();
        double rankSum = 0;
        for (int i = 0; i < sorted.Count;)
        {
            int j = i;
            while (j < sorted.Count && sorted[j].Score == sorted[i].Score) j++;
            double rank = (i + 1 + j) / 2.0; // ranks i+1 … j share their mean
            for (int k = i; k < j; k++) if (sorted[k].Positive) rankSum += rank;
            i = j;
        }
        return (rankSum - positives * (positives + 1) / 2.0) / ((double)positives * negatives);
    }
}
