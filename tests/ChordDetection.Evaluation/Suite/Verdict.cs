using System.Globalization;

namespace ChordDetection.Evaluation.Suite;

/// <summary>Every limit of the pass rules (points = percentage points of accuracy). Read from eval_suite.json.</summary>
public sealed record Thresholds
{
    /// <summary>Target, spliced set (final split): mean paired gain at least this…</summary>
    public double SplicedMinMeanGainPt { get; init; } = 1.0;
    /// <summary>…and the lower end of the bootstrap interval above this.</summary>
    public double SplicedCiLowerAbovePt { get; init; } = 0.0;
    /// <summary>Target, own recordings: at least this share of the songs as good or better…</summary>
    public double OwnMinShareNotWorse { get; init; } = 0.7;
    /// <summary>…"as good" = not more than this many points worse…</summary>
    public double OwnEqualTolerancePt { get; init; } = 0.2;
    /// <summary>…and no song this many points worse or more.</summary>
    public double OwnMaxSongLossPt { get; init; } = 5.0;
    /// <summary>Fewer own songs than this: shown as reference only.</summary>
    public int OwnMinSongs { get; init; } = 3;
    /// <summary>Guard, GuitarSet (per-player cross-validation): overall loss at most this…</summary>
    public double GuitarSetMaxOverallLossPt { get; init; } = 0.5;
    /// <summary>…and in every genre at most this.</summary>
    public double GuitarSetMaxGenreLossPt { get; init; } = 1.0;
    /// <summary>Guard, any other data: the mean paired loss at most this.</summary>
    public double OtherGuardMaxMeanLossPt { get; init; } = 0.5;
    public int BootstrapResamples { get; init; } = 1000;
    public int BootstrapSeed { get; init; } = 20261204;
    public double BootstrapLevel { get; init; } = 0.95;
}

public enum Outcome { Pass, Fail, Reference }

public sealed record Judgement(Outcome Outcome, string Reason)
{
    public string Mark => Outcome switch { Outcome.Pass => "合格", Outcome.Fail => "不合格", _ => "参考値" };
}

/// <summary>The pass rules of the suite. Differences are paired (the same song, candidate − baseline), as fractions.</summary>
public static class Verdict
{
    private static string Pt(double fraction) => (fraction * 100).ToString("+0.00;-0.00;±0.00", CultureInfo.InvariantCulture) + " pt";

    /// <summary>Percentile interval of the mean, resampling whole songs with replacement (a fixed seed gives the same interval).</summary>
    public static (double Low, double High) BootstrapMeanInterval(IReadOnlyList<double> values, int resamples, int seed, double level = 0.95)
    {
        if (values.Count == 0) return (double.NaN, double.NaN);
        var rng = new Random(seed);
        var means = new double[resamples];
        for (int b = 0; b < resamples; b++)
        {
            double sum = 0;
            for (int i = 0; i < values.Count; i++) sum += values[rng.Next(values.Count)];
            means[b] = sum / values.Count;
        }
        Array.Sort(means);
        double alpha = (1 - level) / 2;
        int lo = Math.Clamp((int)Math.Floor(alpha * resamples), 0, resamples - 1);
        int hi = Math.Clamp((int)Math.Ceiling((1 - alpha) * resamples) - 1, 0, resamples - 1);
        return (means[lo], means[hi]);
    }

    /// <summary>Target on the spliced set: mean gain ≥ the limit and the interval's lower end above its limit.</summary>
    public static Judgement SplicedTarget(IReadOnlyList<double> diffs, Thresholds t)
    {
        if (diffs.Count == 0) return new Judgement(Outcome.Reference, "評価できる曲なし");
        double mean = diffs.Average();
        var (lo, hi) = BootstrapMeanInterval(diffs, t.BootstrapResamples, t.BootstrapSeed, t.BootstrapLevel);
        string facts = $"平均 {Pt(mean)}、{t.BootstrapLevel:P0}区間 [{Pt(lo)}, {Pt(hi)}]、{diffs.Count} 曲";
        var failed = new List<string>();
        if (mean < t.SplicedMinMeanGainPt / 100 - 1e-12) failed.Add($"平均が +{t.SplicedMinMeanGainPt} pt 未満");
        if (lo <= t.SplicedCiLowerAbovePt / 100) failed.Add($"区間の下限が {t.SplicedCiLowerAbovePt} pt 以下");
        return failed.Count == 0 ? new Judgement(Outcome.Pass, facts) : new Judgement(Outcome.Fail, string.Join("、", failed) + "（" + facts + "）");
    }

    /// <summary>Target on own recordings: share as good or better, and no song much worse; too few songs → reference only.</summary>
    public static Judgement OwnTarget(IReadOnlyList<double> diffs, Thresholds t)
    {
        if (diffs.Count == 0) return new Judgement(Outcome.Reference, "正解のある曲なし");
        int notWorse = diffs.Count(d => d >= -t.OwnEqualTolerancePt / 100 - 1e-12);
        double worst = diffs.Min();
        string facts = $"同等以上 {notWorse}/{diffs.Count} 曲、最も下がった曲 {Pt(worst)}";
        if (diffs.Count < t.OwnMinSongs) return new Judgement(Outcome.Reference, $"{t.OwnMinSongs} 曲未満のため判定しない（{facts}）");
        var failed = new List<string>();
        if ((double)notWorse / diffs.Count < t.OwnMinShareNotWorse - 1e-12) failed.Add($"同等以上が {t.OwnMinShareNotWorse:P0} 未満");
        if (worst <= -t.OwnMaxSongLossPt / 100 + 1e-12) failed.Add($"{t.OwnMaxSongLossPt} pt 以上下がった曲あり");
        return failed.Count == 0 ? new Judgement(Outcome.Pass, facts) : new Judgement(Outcome.Fail, string.Join("、", failed) + "（" + facts + "）");
    }

    /// <summary>Guard on GuitarSet: the pooled overall and per-genre accuracy differences.</summary>
    public static Judgement GuitarSetGuard(double overallDiff, IReadOnlyDictionary<string, double> genreDiffs, Thresholds t)
    {
        var worstGenre = genreDiffs.OrderBy(g => g.Value).FirstOrDefault();
        string facts = $"全体 {Pt(overallDiff)}" + (genreDiffs.Count > 0 ? $"、最も下がったジャンル {worstGenre.Key} {Pt(worstGenre.Value)}" : "");
        var failed = new List<string>();
        if (overallDiff < -t.GuitarSetMaxOverallLossPt / 100 - 1e-12) failed.Add($"全体が {t.GuitarSetMaxOverallLossPt} pt を超えて低下");
        var bad = genreDiffs.Where(g => g.Value < -t.GuitarSetMaxGenreLossPt / 100 - 1e-12).Select(g => g.Key).ToList();
        if (bad.Count > 0) failed.Add($"{string.Join("・", bad)} が {t.GuitarSetMaxGenreLossPt} pt を超えて低下");
        return failed.Count == 0 ? new Judgement(Outcome.Pass, facts) : new Judgement(Outcome.Fail, string.Join("、", failed) + "（" + facts + "）");
    }

    /// <summary>Guard on any other data: the mean paired difference must not fall by the limit or more.</summary>
    public static Judgement OtherGuard(IReadOnlyList<double> diffs, Thresholds t)
    {
        if (diffs.Count == 0) return new Judgement(Outcome.Reference, "評価できる曲なし");
        double mean = diffs.Average();
        string facts = $"平均 {Pt(mean)}、{diffs.Count} 曲";
        return mean <= -t.OtherGuardMaxMeanLossPt / 100 + 1e-12
            ? new Judgement(Outcome.Fail, $"平均が {t.OtherGuardMaxMeanLossPt} pt 以上低下（{facts}）")
            : new Judgement(Outcome.Pass, facts);
    }

    /// <summary>
    /// The whole experiment: every guard must pass; the targets that are judged (not reference only) must all pass
    /// ("all") or at least one must ("any"); with no judged target at all the result is reference only.
    /// </summary>
    public static Judgement Overall(IReadOnlyList<(string Name, Judgement J)> targets, IReadOnlyList<(string Name, Judgement J)> guards, string targetRule = "all")
    {
        var failedGuards = guards.Where(g => g.J.Outcome == Outcome.Fail).Select(g => g.Name).ToList();
        var judged = targets.Where(t => t.J.Outcome != Outcome.Reference).ToList();
        var failedTargets = judged.Where(t => t.J.Outcome == Outcome.Fail).Select(t => t.Name).ToList();
        var reasons = new List<string>();
        if (failedGuards.Count > 0) reasons.Add("守りで不合格: " + string.Join("、", failedGuards));
        if (judged.Count == 0) reasons.Add("判定できる目的なし");
        else if (targetRule == "any" ? failedTargets.Count == judged.Count : failedTargets.Count > 0)
            reasons.Add("目的で不合格: " + string.Join("、", failedTargets));
        if (reasons.Count == 0) return new Judgement(Outcome.Pass, "目的: " + string.Join("、", judged.Where(t => t.J.Outcome == Outcome.Pass).Select(t => t.Name)) + " で合格、守りもすべて合格");
        if (judged.Count == 0 && failedGuards.Count == 0) return new Judgement(Outcome.Reference, reasons[0]);
        return new Judgement(Outcome.Fail, string.Join("／", reasons));
    }
}
