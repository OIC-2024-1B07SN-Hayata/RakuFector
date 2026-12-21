using System.Globalization;
using System.Text;
using ChordDetection.Core;
using ChordDetection.Core.Signal;
using ChordDetection.Evaluation.Suite;
using ChordDetection.Infrastructure.BasicPitch;

/// <summary>
/// Recording setup check (<see cref="BrushEnvCheck"/>): can the brush_only recordings of two days be told apart with the detector's
/// features and training?
///   --brush-env-check [dir]    dir as for --brush-train (default datasets/own/brush_train)
///       [--days A,B]           default: the last day with brush_only recordings against each earlier such day
///       [--train-share 0.7] [--gap-seconds 1] [--context 3] [--features …] [--silence-db -45] [--stroke-skip-ms 20] [--boundary-ms 20]
/// Results in eval_results/brush_clf/env_NNN (synth_env_NNN for made-up recordings; never overwritten).
/// </summary>
public static partial class GuitarSetEval
{
    public static int RunBrushEnvCheck(string[] args)
    {
        double Number(string name, double v) => ArgOf(args, name) is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : v;
        var d = new BrushLabelOptions();
        var labels = new BrushLabelOptions(Number("--silence-db", d.SilenceDb), Number("--stroke-skip-ms", d.StrokeSkip * 1000) / 1000, Number("--boundary-ms", d.BoundarySkip * 1000) / 1000);
        int context = (int)Number("--context", 3);
        var features = ArgOf(args, "--features") is { } list ? list.Split(',').Select(Enum.Parse<BrushFeature>).ToList() : [.. BrushFeatures.Default];
        double share = Number("--train-share", BrushTimeSplit.DefaultTrainShare), gap = Number("--gap-seconds", BrushTimeSplit.DefaultGapSeconds);
        string folder = ArgOf(args, "--brush-env-check") ?? BrushTrainDir;
        if (!Directory.Exists(folder)) { Console.WriteLine($"録音のフォルダがありません: {folder}"); return 1; }

        var byDay = AudioFilesIn(folder).Where(p => BrushLabels.KindOf(p) == BrushTakeKind.BrushOnly)
            .GroupBy(BrushLabels.DayOf).OrderBy(g => g.Key, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.ToList());
        List<(string A, string B)> pairs;
        if (ArgOf(args, "--days") is { } given)
        {
            var two = given.Split(',');
            pairs = [(two[0], two[1])];
        }
        else
        {
            var days = byDay.Keys.ToList();
            pairs = days.Count < 2 ? [] : [.. days.SkipLast(1).Select(x => (x, days[^1]))];
        }
        if (pairs.Count == 0 || pairs.Any(p => !byDay.ContainsKey(p.A) || !byDay.ContainsKey(p.B)))
        {
            Console.WriteLine("brush_only_* の録音がある日が2日以上必要です。");
            foreach (var (k, v) in byDay) Console.WriteLine($"  {k}: {string.Join("、", v.Select(p => Path.GetFileName(p)))}");
            return 1;
        }

        var loaded = new Dictionary<string, List<BrushTrainTake>>();
        using (var model = new BasicPitchModel())
            foreach (string day in pairs.SelectMany(p => new[] { p.A, p.B }).Distinct())
                loaded[day] = [.. byDay[day].Select(p => LoadBrushTake(folder, p, model, labels).Take)];

        bool synth = IsSynthFolder(folder);
        string outDir = NextDir(BrushClfOut, synth ? "synth_env" : "env");
        var log = new StringBuilder();
        void Out(string s = "") { Console.WriteLine(s); log.AppendLine(s); }
        int pct = (int)Math.Round(share * 100);
        Out("# 録音環境のチェック：日が違うブラッシングの録音を見分けられるか");
        if (synth) Out("\n**合成音。動作の確認だけに使う。この数値は、性能の根拠にしない。**");
        Out($"\n検出器と同じ特徴量（{string.Join(", ", features)}、前後 ±{context} フレーム）と同じ学習で、片方の日のブラッシングのフレームを 1、もう片方を 0 として学習した。"
            + $"各録音の前 {pct}% で学習し、後ろ {100 - pct}% で AUC を測る（区切りの前後 {Inv(gap)} 秒は使わない）。正則化 {Inv(BrushTrainer.FixedPenalty)}。");
        Out($"見分けやすさ = max(AUC, 1 − AUC)。0.5 なら見分けられない。{Inv(BrushEnvCheck.SuspectAuc)} 以上なら「録音環境を覚えているおそれあり」とする。");

        int code = 0;
        foreach (var (a, b) in pairs)
        {
            Out($"\n## {a} と {b}");
            Out($"- {a}: {string.Join("、", loaded[a].Select(t => $"{t.Name}（ブラッシング {t.Brushes} フレーム）"))}");
            Out($"- {b}: {string.Join("、", loaded[b].Select(t => $"{t.Name}（ブラッシング {t.Brushes} フレーム）"))}");
            BrushEnvResult r;
            try { r = BrushEnvCheck.Run(loaded[a], loaded[b], features, context, share, gap); }
            catch (InvalidOperationException e) { Out($"\n測れない: {e.Message}"); code = 1; continue; }
            Out($"\n学習のフレーム {r.TrainFrames}、評価のフレーム {r.TestFrames}");
            Out($"\n**AUC {r.Auc:0.000}（見分けやすさ {r.Separation:0.000}）: {(r.Suspect ? "録音環境を覚えているおそれあり" : "見分けやすさは基準未満")}**");
            Out("\n| 特徴量（1つだけ、学習なし、全フレーム） | AUC | 見分けやすさ |");
            Out("|---|---|---|");
            foreach (var (f, auc) in r.FeatureAucs.OrderByDescending(x => Math.Max(x.Auc, 1 - x.Auc)))
                Out($"| {f} | {auc:0.000} | {Math.Max(auc, 1 - auc):0.000} |");
        }
        File.WriteAllText(Path.Combine(outDir, "report.md"), log.ToString());
        Console.WriteLine($"→ {outDir}");
        return code;
    }
}
