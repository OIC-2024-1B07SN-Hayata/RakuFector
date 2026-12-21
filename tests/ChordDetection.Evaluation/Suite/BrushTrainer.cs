using ChordDetection.Core.Signal;

namespace ChordDetection.Evaluation.Suite;

/// <summary>One recording ready for training: its features and the answer of every frame (<see cref="BrushLabels"/>).</summary>
public sealed record BrushTrainTake(string Name, string Day, BrushFrames Frames, sbyte[] Labels)
{
    public int Brushes => Labels.Count(l => l == BrushLabels.Brush);
    public int Chords => Labels.Count(l => l == BrushLabels.Chord);
}

/// <summary>Right and wrong frames, "positive" = brush stroke.</summary>
public sealed record FrameCounts(double TruePositive, double FalsePositive, double FalseNegative, double TrueNegative)
{
    public double Precision => TruePositive + FalsePositive > 0 ? TruePositive / (TruePositive + FalsePositive) : double.NaN;
    public double Recall => TruePositive + FalseNegative > 0 ? TruePositive / (TruePositive + FalseNegative) : double.NaN;
    public double F1 => 2 * TruePositive + FalsePositive + FalseNegative > 0 ? 2 * TruePositive / (2 * TruePositive + FalsePositive + FalseNegative) : double.NaN;
}

/// <summary>L2-regularised logistic regression; whole recordings are kept together in every split.</summary>
public static class BrushTrainer
{
    public static readonly double[] Penalties = [0.1, 1, 10, 100, 1000];
    public const double FixedPenalty = 1, FixedThreshold = 0.5;

    /// <summary>
    /// Minimises Σ w·loss + penalty/2 · |weights|² by Newton's method (the bias is not penalised). Both classes weigh the same in
    /// total, so a long recording of one kind does not decide the result.
    /// </summary>
    public static BrushClassifier Fit(IReadOnlyList<BrushTrainTake> takes, IReadOnlyList<BrushFeature> features, int context, double penalty,
        double threshold = FixedThreshold, string note = "")
    {
        var rows = takes.SelectMany(t => Enumerable.Range(0, t.Labels.Length).Where(i => t.Labels[i] != BrushLabels.Unused).Select(i => (Take: t, Frame: i))).ToList();
        int brushes = takes.Sum(t => t.Brushes), chords = takes.Sum(t => t.Chords), n = rows.Count;
        if (brushes == 0 || chords == 0) throw new InvalidOperationException($"両方の種類のフレームが必要です（ブラッシング {brushes}、コード {chords}）");

        var mean = new double[features.Count];
        var deviation = new double[features.Count];
        for (int k = 0; k < features.Count; k++)
        {
            mean[k] = rows.Average(r => r.Take.Frames[r.Frame, features[k]]);
            double v = rows.Average(r => Math.Pow(r.Take.Frames[r.Frame, features[k]] - mean[k], 2));
            deviation[k] = v > 1e-18 ? Math.Sqrt(v) : 1;
        }

        int d = features.Count * (2 * context + 1) + 1; // the last one is the bias
        var x = new double[n][];
        var y = new double[n];
        var w = new double[n];
        for (int i = 0; i < n; i++)
        {
            x[i] = new double[d];
            BrushClassifier.Input(rows[i].Take.Frames, rows[i].Frame, features, context, mean, deviation, x[i]);
            x[i][d - 1] = 1;
            y[i] = rows[i].Take.Labels[rows[i].Frame] == BrushLabels.Brush ? 1 : 0;
            w[i] = n / 2.0 / (y[i] > 0 ? brushes : chords);
        }

        double Loss(double[] b)
        {
            double sum = 0;
            for (int k = 0; k < d - 1; k++) sum += penalty / 2 * b[k] * b[k];
            for (int i = 0; i < n; i++)
            {
                double z = Dot(b, x[i]);
                sum += w[i] * (Math.Max(z, 0) - z * y[i] + Math.Log(1 + Math.Exp(-Math.Abs(z))));
            }
            return sum;
        }

        var beta = new double[d];
        double loss = Loss(beta);
        for (int iteration = 0; iteration < 100; iteration++)
        {
            var gradient = new double[d];
            var hessian = new double[d, d];
            for (int i = 0; i < n; i++)
            {
                double p = BrushClassifier.Sigmoid(Dot(beta, x[i])), e = w[i] * (p - y[i]), h = w[i] * p * (1 - p);
                for (int a = 0; a < d; a++)
                {
                    gradient[a] += e * x[i][a];
                    double hx = h * x[i][a];
                    for (int b = 0; b <= a; b++) hessian[a, b] += hx * x[i][b];
                }
            }
            for (int k = 0; k < d; k++)
            {
                if (k < d - 1) gradient[k] += penalty * beta[k];
                hessian[k, k] += (k < d - 1 ? penalty : 0) + 1e-9;
            }
            var step = Solve(hessian, gradient);
            // Halve the step until the loss falls, so that well separated classes cannot make it diverge.
            double scale = 1, next = double.NaN;
            double[] tried = beta;
            for (int k = 0; k < 40; k++, scale /= 2)
            {
                tried = [.. beta.Select((v, j) => v - scale * step[j])];
                next = Loss(tried);
                if (next <= loss) break;
            }
            if (!(next < loss)) break;
            bool done = loss - next < 1e-9 * Math.Max(1, loss);
            beta = tried;
            loss = next;
            if (done) break;
        }
        return new BrushClassifier
        {
            Features = [.. features], Context = context, Mean = mean, Deviation = deviation, Weights = beta[..(d - 1)], Bias = beta[d - 1],
            Threshold = threshold, Note = note,
        };
    }

    private static double Dot(double[] a, double[] b)
    {
        double s = 0;
        for (int i = 0; i < a.Length; i++) s += a[i] * b[i];
        return s;
    }

    /// <summary>a·x = b for a symmetric positive definite matrix given by its lower triangle (Cholesky, overwrites it).</summary>
    private static double[] Solve(double[,] a, double[] b)
    {
        int n = b.Length;
        for (int i = 0; i < n; i++)
            for (int j = 0; j <= i; j++)
            {
                double s = a[i, j];
                for (int k = 0; k < j; k++) s -= a[i, k] * a[j, k];
                a[i, j] = i == j ? Math.Sqrt(Math.Max(s, 1e-12)) : s / a[j, j];
            }
        var x = (double[])b.Clone();
        for (int i = 0; i < n; i++) { for (int k = 0; k < i; k++) x[i] -= a[i, k] * x[k]; x[i] /= a[i, i]; }
        for (int i = n - 1; i >= 0; i--) { for (int k = i + 1; k < n; k++) x[i] -= a[k, i] * x[k]; x[i] /= a[i, i]; }
        return x;
    }

    /// <summary>Both kinds of frames are there.</summary>
    public static bool Usable(IEnumerable<BrushTrainTake> takes)
    {
        var l = takes.ToList();
        return l.Any(t => t.Brushes > 0) && l.Any(t => t.Chords > 0);
    }

    /// <summary>
    /// The recordings kept for the evaluation: those of the last day when both sides then have both kinds, else the last recordings
    /// (by name) of each kind that can be spared; none when there are too few.
    /// </summary>
    public static (List<BrushTrainTake> Train, List<BrushTrainTake> Test, string How) Split(IReadOnlyList<BrushTrainTake> takes)
    {
        var days = takes.Select(t => t.Day).Distinct().Order().ToList();
        if (days.Count >= 2)
        {
            var (train, test) = (takes.Where(t => t.Day != days[^1]).ToList(), takes.Where(t => t.Day == days[^1]).ToList());
            if (Usable(train) && Usable(test)) return (train, test, $"日付単位（評価用: {days[^1]}）");
        }
        var left = takes.OrderBy(t => t.Day).ThenBy(t => t.Name).ToList();
        var held = new List<BrushTrainTake>();
        foreach (bool brush in new[] { true, false })
        {
            if (held.Any(t => (brush ? t.Brushes : t.Chords) > 0)) continue;
            var last = left.LastOrDefault(t => (brush ? t.Brushes : t.Chords) > 0 && Usable(left.Where(x => x != t)));
            if (last is null) return ([.. takes], [], "評価用なし（ブラッシングとコードの録音が、それぞれ2本以上必要）");
            left.Remove(last);
            held.Add(last);
        }
        return (left, held, "録音単位");
    }

    /// <summary>Groups for the cross-validation: days when every day can be left out, else recordings; null when neither works.</summary>
    public static (List<List<BrushTrainTake>> Folds, string How)? Folds(IReadOnlyList<BrushTrainTake> train)
    {
        foreach (var (key, how) in new (Func<BrushTrainTake, string>, string)[] { (t => t.Day, "日付単位"), (t => t.Day + "/" + t.Name, "録音単位") })
        {
            var folds = train.GroupBy(key).Select(g => g.ToList()).ToList();
            if (folds.Count >= 2 && folds.All(f => Usable(train.Except(f)))) return (folds, how);
        }
        return null;
    }

    /// <param name="Penalty">Chosen: the lowest loss on the recordings left out.</param>
    /// <param name="Threshold">Chosen: the highest F1 there (both kinds weighing the same).</param>
    public sealed record Choice(double Penalty, double Threshold, IReadOnlyList<(double Penalty, double Loss)> Losses, FrameCounts LeftOut);

    public static Choice CrossValidate(IReadOnlyList<List<BrushTrainTake>> folds, IReadOnlyList<BrushFeature> features, int context)
    {
        var all = folds.SelectMany(f => f).ToList();
        double brushWeight = 0.5 / all.Sum(t => t.Brushes), chordWeight = 0.5 / all.Sum(t => t.Chords);
        var results = Penalties.Select(penalty =>
        {
            var judged = new List<(double P, bool Brush)>();
            foreach (var fold in folds)
            {
                var c = Fit([.. all.Except(fold)], features, context, penalty);
                foreach (var t in fold) judged.AddRange(Judged(c, t));
            }
            double loss = judged.Sum(j => j.Brush ? -brushWeight * Math.Log(Math.Max(1e-12, j.P)) : -chordWeight * Math.Log(Math.Max(1e-12, 1 - j.P)));
            return (Penalty: penalty, Loss: loss, Judged: judged);
        }).ToList();
        var best = results.MinBy(r => r.Loss);
        FrameCounts At(double threshold) => Count(best.Judged.Select(j => (j.P > threshold, j.Brush)), brushWeight, chordWeight);
        double chosen = Enumerable.Range(1, 19).Select(i => i * 0.05).OrderByDescending(h => Math.Round(At(h).F1, 6)).ThenBy(h => Math.Abs(h - 0.5)).First();
        return new Choice(best.Penalty, Math.Round(chosen, 2), [.. results.Select(r => (r.Penalty, r.Loss))], At(chosen));
    }

    private static IEnumerable<(double P, bool Brush)> Judged(BrushClassifier c, BrushTrainTake t)
    {
        var p = c.Probabilities(t.Frames);
        for (int i = 0; i < p.Length; i++)
            if (t.Labels[i] != BrushLabels.Unused) yield return (p[i], t.Labels[i] == BrushLabels.Brush);
    }

    public static FrameCounts Count(IEnumerable<(bool Said, bool Brush)> frames, double brushWeight = 1, double chordWeight = 1)
    {
        double tp = 0, fp = 0, fn = 0, tn = 0;
        foreach (var (said, brush) in frames)
            if (brush) { if (said) tp += brushWeight; else fn += brushWeight; }
            else if (said) fp += chordWeight; else tn += chordWeight;
        return new FrameCounts(tp, fp, fn, tn);
    }
}
