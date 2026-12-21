using ChordDetection.Core.Signal;

namespace ChordDetection.Evaluation.Suite;

/// <summary>What the check found: the held-out AUC of a detector trained to tell the two sides apart, and of each feature alone.</summary>
/// <param name="Auc">On the last part of every recording (<see cref="BrushTimeSplit"/>); 0.5 = cannot tell them apart.</param>
public sealed record BrushEnvResult(double Auc, IReadOnlyList<(BrushFeature Feature, double Auc)> FeatureAucs, int TrainFrames, int TestFrames)
{
    /// <summary>How well the sides are told apart whichever way round: max(AUC, 1 − AUC).</summary>
    public double Separation => Math.Max(Auc, 1 - Auc);

    /// <summary>The detector may have learned the recording setup instead of the brush strokes.</summary>
    public bool Suspect => Separation >= BrushEnvCheck.SuspectAuc;
}

/// <summary>
/// Recording setup check: can the brush-stroke frames of one day be told from those of another day with the detector's own
/// features and training? If they can, a detector trained on brush strokes of one day and chords of another may have learned the day.
/// </summary>
public static class BrushEnvCheck
{
    public const double SuspectAuc = 0.9;

    /// <summary>Only the brush-stroke frames, marked as one side: <see cref="BrushLabels.Brush"/> for side A, <see cref="BrushLabels.Chord"/> for B.</summary>
    public static BrushTrainTake AsSide(BrushTrainTake take, bool sideA) => take with
    {
        Labels = [.. take.Labels.Select(l => l == BrushLabels.Brush ? (sideA ? BrushLabels.Brush : BrushLabels.Chord) : BrushLabels.Unused)],
    };

    public static BrushEnvResult Run(IReadOnlyList<BrushTrainTake> a, IReadOnlyList<BrushTrainTake> b, IReadOnlyList<BrushFeature> features, int context,
        double trainShare = BrushTimeSplit.DefaultTrainShare, double gapSeconds = BrushTimeSplit.DefaultGapSeconds)
    {
        var sides = a.Select(t => AsSide(t, true)).Concat(b.Select(t => AsSide(t, false))).ToList();
        var parts = sides.Select(t => BrushTimeSplit.Split(t, trainShare, gapSeconds)).ToList();
        var train = parts.Select(p => p.Train).ToList();
        var test = parts.Select(p => p.Test).ToList();
        if (!BrushTrainer.Usable(train) || !BrushTrainer.Usable(test))
            throw new InvalidOperationException("両方の日のブラッシングのフレームが、学習側と評価側の両方に必要です");
        var clf = BrushTrainer.Fit(train, features, context, BrushTrainer.FixedPenalty);
        var scored = test.SelectMany(t => clf.Probabilities(t.Frames).Select((p, i) => (P: p, L: t.Labels[i])).Where(x => x.L != BrushLabels.Unused)
            .Select(x => (x.P, x.L == BrushLabels.Brush))).ToList();
        // Each feature alone, on every brush-stroke frame (no training, so no split needed).
        var single = features.Select(f => (f, BrushTimeSplit.Auc([.. sides.SelectMany(t => Enumerable.Range(0, t.Labels.Length)
            .Where(i => t.Labels[i] != BrushLabels.Unused).Select(i => (t.Frames[i, f], t.Labels[i] == BrushLabels.Brush)))]))).ToList();
        return new BrushEnvResult(BrushTimeSplit.Auc(scored), single, train.Sum(t => t.Brushes + t.Chords), scored.Count);
    }
}
