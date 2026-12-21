using System.Globalization;
using System.Text;
using System.Text.Json;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Models;
using ChordDetection.Core.Signal;
using ChordDetection.Evaluation.Suite;
using ChordDetection.Infrastructure.Audio;
using ChordDetection.Infrastructure.BasicPitch;

/// <summary>
/// The brush-stroke detector trained and tested on the recordings of one day, cut in time (<see cref="BrushTimeSplit"/>):
///   --brush-time-split [dir]   dir as for --brush-train (default datasets/own/brush_train)
///       [--day yyyyMMdd]       default: the last day that has both brush strokes and chords
///       [--all-days]           every recording whatever its day; then also the clues that the detector did not learn the day
///       [--train-share 0.7] [--gap-seconds 1]
///       [--context 3] [--features …] [--silence-db -45] [--stroke-skip-ms 20] [--boundary-ms 20]
///   Also the chord settings compared on the test parts put together (<see cref="BrushSplice"/>): 今, (a), (b), (b2), (b)+(b2).
/// Results in eval_results/brush_clf/time_NNN (synth_time_NNN for made-up recordings; never overwritten). --brush-train and its runs are not changed. There is no
/// config.json in it, so --brush-clf-eval does not take it for a run whose whole recordings were kept out of the training.
/// </summary>
public static partial class GuitarSetEval
{
    private sealed record BrushTimeRun(string Folder, string Day, double TrainShare, double GapSeconds, IReadOnlyList<BrushFeature> Features,
        int Context, BrushLabelOptions Labels, IReadOnlyList<BrushCut> Cuts, double Penalty, double Threshold, int BrushFrames, int ChordFrames);

    public static int RunBrushTimeSplit(string[] args, DetectionSensitivity sensitivity)
    {
        double Number(string name, double v) => ArgOf(args, name) is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : v;
        var d = new BrushLabelOptions();
        var labels = new BrushLabelOptions(Number("--silence-db", d.SilenceDb), Number("--stroke-skip-ms", d.StrokeSkip * 1000) / 1000, Number("--boundary-ms", d.BoundarySkip * 1000) / 1000);
        int context = (int)Number("--context", 3);
        var features = ArgOf(args, "--features") is { } list ? list.Split(',').Select(Enum.Parse<BrushFeature>).ToList() : [.. BrushFeatures.Default];
        double share = Number("--train-share", BrushTimeSplit.DefaultTrainShare), gap = Number("--gap-seconds", BrushTimeSplit.DefaultGapSeconds);
        string folder = ArgOf(args, "--brush-time-split") ?? BrushTrainDir;
        if (!Directory.Exists(folder)) { Console.WriteLine($"録音のフォルダがありません: {folder}"); return 1; }

        var paths = AudioFilesIn(folder).Where(p => BrushLabels.KindOf(p) is not null).ToList();
        // Decided from the names before anything is loaded: a mix_ recording has both kinds.
        bool BothKinds(IEnumerable<string> ps) => ps.Any(p => BrushLabels.KindOf(p) is BrushTakeKind.BrushOnly or BrushTakeKind.Mix)
            && ps.Any(p => BrushLabels.KindOf(p) is BrushTakeKind.ChordOnly or BrushTakeKind.Mix);
        // --all-days: every recording, whatever its day (brush strokes and chords may then come from different days).
        bool allDays = args.Contains("--all-days");
        string? day = allDays ? string.Join("+", paths.Select(BrushLabels.DayOf).Distinct().Order(StringComparer.Ordinal)) : ArgOf(args, "--day")
            ?? paths.GroupBy(BrushLabels.DayOf).Where(g => BothKinds(g)).Select(g => g.Key).Order(StringComparer.Ordinal).LastOrDefault();
        var dayPaths = allDays ? paths : paths.Where(p => BrushLabels.DayOf(p) == day).ToList();
        if (day is null || !BothKinds(dayPaths))
        {
            Console.WriteLine($"ブラッシングとコードの録音がそろった日がありません{(day is null ? "" : $"（{day}）")}。同じ日のフォルダに brush_only_* と chord_only_*（または mix_*）が必要です。");
            foreach (var g in paths.GroupBy(BrushLabels.DayOf)) Console.WriteLine($"  {g.Key}: {string.Join("、", g.Select(p => Path.GetFileName(p)))}");
            return 1;
        }

        var loaded = new List<BrushLoaded>();
        using (var model = new BasicPitchModel())
            foreach (string path in dayPaths) loaded.Add(LoadBrushTake(folder, path, model, labels));
        var parts = loaded.Select(l => (Loaded: l, Split: BrushTimeSplit.Split(l.Take, share, gap))).ToList();
        var train = parts.Select(x => x.Split.Train).ToList();
        var test = parts.Select(x => x.Split.Test).ToList();

        var log = new StringBuilder();
        void Out(string s = "") { Console.WriteLine(s); log.AppendLine(s); }
        int pct = (int)Math.Round(share * 100);
        Out($"# ブラッシング検出器：同じ日の録音を時間で区切った評価（{day}）");
        bool crossDay = loaded.Select(l => l.Take.Day).Distinct().Count() > 1;
        if (crossDay)
            Out("\n**日の違う2本で学習した結果。録音環境は同じだが、日の違いを覚えていないかを下の手がかりで確かめる。手がかりに問題がなければ、傾向を見る根拠として使う。**");
        Out(crossDay
            ? "\n**仮の結果**: ブラッシングとコードが別の日の録音（各1本）。学習と評価が同じ録音の前と後ろなので、別の録音での性能より良く出やすい。採用の判定には使わない。"
            : "\n**仮の結果**: 録音は1日分だけ。学習と評価が同じ録音の前と後ろなので、別の日や別の録音での性能より良く出やすい。採用の判定には使わない。");
        Out($"\n各録音の音のある部分（最初から最後のラベル付きフレームまで）の前 {pct}% で学習し、後ろ {100 - pct}% で評価する。区切りの前後 {Inv(gap)} 秒（前に {Inv(gap / 2)} 秒、後ろに {Inv(gap / 2)} 秒）は学習にも評価にも使わない。");
        Out("\n| 録音 | 区切り（秒） | 学習の終わり | 評価の始まり | 学習のフレーム | 評価のフレーム | 区切りで捨てたフレーム |");
        Out("|---|---|---|---|---|---|---|");
        foreach (var (_, (_, _, c)) in parts)
            Out($"| {c.Name} | {c.Cut:0.00} | {c.TrainEnd:0.00} | {c.TestStart:0.00} | {c.TrainFrames} | {c.TestFrames} | {c.Dropped} |");
        Out($"\n使わないフレーム（区切りとは別）= {Inv(labels.SilenceDb)}dB 未満、打弦の直後 {Inv(labels.StrokeSkip * 1000)}ms、ラベルの境目の前後 {Inv(labels.BoundarySkip * 1000)}ms。");

        if (!BrushTrainer.Usable(train) || !BrushTrainer.Usable(test))
        {
            Out($"\n**学習・評価できません**: 学習側（ブラッシング {train.Sum(t => t.Brushes)}、コード {train.Sum(t => t.Chords)}）、評価側（ブラッシング {test.Sum(t => t.Brushes)}、コード {test.Sum(t => t.Chords)}）。両方の側に両方の種類が必要です。");
            return 1;
        }

        // Cross-validation is not possible inside one recording of each kind: the fixed values, as --brush-train uses then.
        double penalty = BrushTrainer.FixedPenalty, threshold = BrushTrainer.FixedThreshold;
        // The made-up recordings of --brush-train --synth (eval_results/brush_clf/synth_NNN/audio) only show that everything runs.
        bool synth = IsSynthFolder(folder);
        string outDir = NextDir(BrushClfOut, synth ? "synth_time" : "time");
        string id = Path.GetFileName(outDir);
        var weights = BrushTrainer.Fit(train, features, context, penalty, threshold, $"Provisional. {id}: first {pct}% of the recordings of {day}");
        if (synth) Out("\n**合成音。動作の確認だけに使う。この重みと数値は、性能の根拠にしない。**");
        Out($"\n学習: ブラッシング {train.Sum(t => t.Brushes)} フレーム、コード {train.Sum(t => t.Chords)} フレーム。正則化 {Inv(penalty)}、しきい値 {Inv(threshold)} は決めうちの値（この評価では交差検証で選ばない。録音が各1本だと録音単位の交差検証ができないため）。");

        var o = DetectionProfiles.Beats(sensitivity);
        var so = DetectionProfiles.StrokeQuality(sensitivity);
        var frames = new List<(string Name, double Interval, bool Brush, bool Now, double P)>();
        foreach (var (l, (_, t, _)) in parts)
        {
            var now = new BeatChordPipeline(o, null, so).Prepare(l.Activations, l.Mono, l.Duration).Brushes;
            var p = weights.Probabilities(l.Take.Frames);
            var gaps = IntervalOfFrames(l);
            for (int i = 0; i < p.Length; i++)
            {
                if (t.Labels[i] == BrushLabels.Unused) continue;
                double time = l.Take.Frames.Times[i];
                frames.Add((l.Take.Name, gaps[i], t.Labels[i] == BrushLabels.Brush, now.Any(b => b.Start <= time && time < b.End), p[i]));
            }
        }

        Out($"\n## 評価（後ろ {100 - pct}% のフレームだけ）");
        Out("打弦の間隔は、16分音符の並び（pattern）がある mix_ の録音では16分音符の長さ、ほかの録音では検出した打弦の間隔。");
        Out("\n| 打弦の間隔 | フレーム（ブラッシング / コード） | 今の判定 適合率 | 再現率 | F1 | 検出器 適合率 | 再現率 | F1 |");
        Out("|---|---|---|---|---|---|---|---|");
        void Row(string name, Func<double, bool> pick)
        {
            var f = frames.Where(x => pick(x.Interval)).ToList();
            var (a, b) = (BrushTrainer.Count(f.Select(x => (x.Now, x.Brush))), BrushTrainer.Count(f.Select(x => (x.P > threshold, x.Brush))));
            Out($"| {name} | {f.Count(x => x.Brush)} / {f.Count(x => !x.Brush)} | {P(a.Precision)} | {P(a.Recall)} | {P(a.F1)} | {P(b.Precision)} | {P(b.Recall)} | {P(b.F1)} |");
        }
        foreach (var v in ClfIntervals) Row(v.Name, x => x >= v.From && x < v.To);
        Row("全体", _ => true);

        double auc = BrushTimeSplit.Auc([.. frames.Select(x => (x.P, x.Brush))]);
        Out($"\n検出器の AUC（しきい値によらない見分けやすさ、評価のフレーム）: {auc:0.000}");
        Out("\n| 録音（評価の部分） | 種類 | フレーム | 今の判定でブラッシング | 検出器でブラッシング |");
        Out("|---|---|---|---|---|");
        foreach (var g in frames.GroupBy(x => x.Name))
            Out($"| {g.Key} | {(g.All(x => x.Brush) ? "ブラッシング" : g.All(x => !x.Brush) ? "コード" : "両方")} | {g.Count()} | {P(g.Average(x => x.Now ? 1.0 : 0))} | {P(g.Average(x => x.P > threshold ? 1.0 : 0))} |");

        DayClues(loaded, weights, o, so, context, crossDay, Out);
        SpliceComparison(parts.Select(x => (x.Loaded, x.Split.Test)).ToList(), weights, o, so, Out);

        File.WriteAllText(Path.Combine(outDir, "weights.json"), weights.ToJson());
        var run = new BrushTimeRun(folder.Replace('\\', '/'), day, share, gap, features, context, labels, [.. parts.Select(x => x.Split.Cut)], penalty, threshold,
            train.Sum(t => t.Brushes), train.Sum(t => t.Chords));
        File.WriteAllText(Path.Combine(outDir, "time_split.json"), JsonSerializer.Serialize(run, BrushJson));
        File.WriteAllText(Path.Combine(outDir, "report.md"), log.ToString());
        Console.WriteLine($"→ {outDir}");
        return 0;
    }

    private const string SpNow = "今", SpHard = "(a) 硬い", SpSoft = "(b) 柔らかい", SpUniform = "(b2) 確率だけ弱める", SpBoth = "(b)+(b2)";
    private static readonly string[] SpliceSettings = [SpNow, SpHard, SpSoft, SpUniform, SpBoth];

    /// <summary>
    /// The four ways of passing the detector on, and the app as it is, on the test parts of the chord-only and brush-only recordings
    /// put together: chord beats, then brush-stroke beats whose answer is the chord the app gives the last chord beat before them.
    /// (b2) alone keeps the app's brush spans and plain medians and only moves the chord probabilities of a beat towards "all the same"
    /// by its mean detector weight; (b)+(b2) is the weighted median with that as well.
    /// </summary>
    private static void SpliceComparison(List<(BrushLoaded Loaded, BrushTrainTake Test)> parts, BrushClassifier weights, BeatChordOptions o,
        StrokeQualityOptions so, Action<string> Out)
    {
        Out($"\n## 4方式の比較（評価の部分をつなぎ合わせた音）");
        var chordSide = parts.Where(p => p.Loaded.Kind == BrushTakeKind.ChordOnly).ToList();
        var brushSide = parts.Where(p => p.Loaded.Kind == BrushTakeKind.BrushOnly).ToList();
        double beat = BrushSplice.DefaultBeat;
        var plan = BrushSplice.Plan([.. chordSide.Select(p => p.Test)], [.. brushSide.Select(p => p.Test)], beat);
        if (plan.Count == 0)
        {
            Out("chord_only と brush_only の評価の部分から、つなぎ合わせる区間が取れないため、測れない。");
            return;
        }
        var sources = chordSide.Concat(brushSide).ToList();
        int sr = BasicPitchConstants.SampleRate;
        var audio = BrushSplice.Audio(plan, [.. sources.Select(p => p.Loaded.Mono)], sr);
        double duration = (double)audio.Length / sr;
        int brushWindows = plan.Where(p => p.Brush).Select(p => (p.Take, p.Source)).Distinct().Count();
        Out(string.Create(CultureInfo.InvariantCulture, $"拍は {beat} 秒の固定。評価の部分から、コード {plan[0].Length / beat:0} 拍（{plan[0].Length} 秒）と、ブラッシング {plan[1].Length / beat:0} 拍（{plan[1].Length} 秒）を交互につないだ（{plan.Count / 2} 回、{duration:0.0} 秒）。"
            + $"ブラッシングの区間は {brushWindows} 個{(brushWindows < plan.Count / 2 ? "で、足りない分は同じ区間をくり返し使った" : "")}。つなぎ目は 5ms で音量を上げ下げした。"));
        Out("各区間は、半分以上のフレームがその種類のラベルを持つところだけを使った。");
        Out("ブラッシング拍の正解は、直前のコード拍で今のアプリが確率1位にしたコード（ブラッシングの間は前のコードが続く）。そのコード拍が無音・ブラッシング扱いの回は数えない。");
        Out("(b2) は、今のブラッシング区間と通常の中央値のまま、拍の確率だけを検出器の重みで「全部同じ」へ寄せる。(b)+(b2) は重み付き中央値に加えて同じことをする。");

        NoteActivations act;
        using (var model = new BasicPitchModel()) act = model.Predict(audio);
        var pipe = new BeatChordPipeline(o, null, so);
        var now = pipe.Prepare(act, audio, duration, null, BrushSplice.Beats(plan, beat));
        var curve = weights.Detect(act, audio);
        var plain = pipe.Score(now, act, [], audio, duration);
        var soft = pipe.Score(now with { Brushes = [], BrushCurve = curve }, act, [], audio, duration);
        // The kept frames do not depend on the weights, so the weighted run on the app's spans gives the mean weight of the same frames.
        var weighted = pipe.Score(now with { BrushCurve = curve }, act, [], audio, duration);
        var uniformOnly = plain with { Features = [.. plain.Features.Select((f, i) => f with { FrameWeight = weighted.Features[i].FrameWeight })] };
        var results = new Dictionary<string, ChordAnalysis>
        {
            [SpNow] = pipe.Decode(plain),
            [SpHard] = pipe.Decide(now with { Brushes = curve.Spans(weights.Threshold) }, act, [], audio, duration),
            [SpSoft] = pipe.Decode(soft),
            [SpUniform] = pipe.Decode(TowardsUniform(uniformOnly)),
            [SpBoth] = pipe.Decode(TowardsUniform(soft)),
        };

        // The stroke interval of every brush window: the median over its brush frames of the take's interval.
        var intervals = sources.Select(p => IntervalOfFrames(p.Loaded)).ToList();
        double IntervalOf(SplicePiece piece)
        {
            var t = sources[piece.Take];
            var v = Enumerable.Range(0, t.Test.Labels.Length).Where(i => t.Test.Labels[i] == BrushLabels.Brush
                && t.Test.Frames.Times[i] >= piece.Source && t.Test.Frames.Times[i] < piece.Source + piece.Length).Select(i => intervals[piece.Take][i]).Order().ToList();
            return v.Count == 0 ? double.NaN : v[v.Count / 2];
        }

        var rowsNow = results[SpNow].BeatRows!.ToList();
        var judged = new List<(double Interval, Dictionary<string, (BrushSplice.Keep Keep, bool Shown)> By)>();
        var chordBeats = SpliceSettings.ToDictionary(k => k, _ => (Same: 0, All: 0));
        int skipped = 0;
        for (int k = 0; k < plan.Count; k += 2)
        {
            double cs = plan[k].At, bs = plan[k + 1].At, be = bs + plan[k + 1].Length;
            int lastChord = rowsNow.FindLastIndex(r => r.Start < bs - 1e-6 && r.Start >= cs - 1e-6);
            if (lastChord < 0 || rowsNow[lastChord].IsSilent || rowsNow[lastChord].IsBrushing) { skipped++; continue; }
            string answer = rowsNow[lastChord].Top1;
            double interval = IntervalOf(plan[k + 1]);
            for (int i = 0; i < rowsNow.Count; i++)
            {
                double s = rowsNow[i].Start;
                if (s >= cs - 1e-6 && s < bs - 1e-6)
                    foreach (string m in SpliceSettings)
                    {
                        var c = chordBeats[m];
                        chordBeats[m] = (c.Same + (results[m].BeatRows![i].FinalChord == results[SpNow].BeatRows![i].FinalChord ? 1 : 0), c.All + 1);
                    }
                if (s >= bs - 1e-6 && s < be - 1e-6)
                    judged.Add((interval, SpliceSettings.ToDictionary(m => m, m => (BrushSplice.Judge(results[m].BeatRows![i], answer), results[m].BeatRows![i].FinalChord == answer))));
            }
        }
        if (skipped > 0) Out($"直前のコード拍が無音・ブラッシング扱いで数えなかった回: {skipped}");
        if (judged.Count == 0) { Out("数えられるブラッシング拍がない。"); return; }

        void Table(string title, Func<(BrushSplice.Keep Keep, bool Shown), bool> pick)
        {
            Out($"\n### {title}");
            Out("| 打弦の間隔 | ブラッシング拍 | " + string.Join(" | ", SpliceSettings) + " |");
            Out("|---|---|" + string.Concat(SpliceSettings.Select(_ => "---|")));
            foreach (var (name, from, to) in ClfIntervals.Select(v => (v.Name, v.From, v.To)).Append(("全体", double.NegativeInfinity, double.PositiveInfinity)))
            {
                var g = judged.Where(j => name == "全体" || (j.Interval >= from && j.Interval < to)).ToList();
                if (g.Count == 0) { Out($"| {name} | 0 | " + string.Join(" | ", SpliceSettings.Select(_ => "—")) + " |"); continue; }
                Out($"| {name} | {g.Count} | " + string.Join(" | ", SpliceSettings.Select(m => P(g.Average(j => pick(j.By[m]) ? 1.0 : 0)))) + " |");
            }
        }
        Table("正解が確率1位に残るブラッシング拍の割合（同率1位は数えない）", x => x.Keep == BrushSplice.Keep.Kept);
        Table("1位が同率（「全部同じ」にされた）ブラッシング拍の割合", x => x.Keep == BrushSplice.Keep.Tied);
        Table("表示（Viterbi のあと）が正解のブラッシング拍の割合", x => x.Shown);
        Out("\n### コード拍への影響（今のアプリと同じ表示のコード拍の割合）");
        Out("| " + string.Join(" | ", SpliceSettings) + " |");
        Out("|" + string.Concat(SpliceSettings.Select(_ => "---|")));
        Out("| " + string.Join(" | ", SpliceSettings.Select(m => chordBeats[m].All == 0 ? "—" : P((double)chordBeats[m].Same / chordBeats[m].All))) + " |");
    }

    /// <summary>Clues for a detector trained on brush strokes and chords of different days: decided before the results were seen.</summary>
    private const string BrushCheckDir = "datasets/own/brush_check";
    private const double QuietFrom = -75, ClueSeparation = 0.9, ClueExtraShare = 0.10;
    private const int ClueMinFrames = 30;

    /// <summary>
    /// Did the detector learn the day instead of the brush strokes? (1) Quiet frames, where nothing is played: if the detector tells
    /// the days apart there, it uses the day. (2) A chord recording of a third day (code.wav, same player and setup): if it is taken as
    /// brush strokes much more often than the app does now, the detector has learned "this day = chords". (3) GuitarSet, for reference only.
    /// With one day only (<paramref name="crossDay"/> false) there is no (1); (2) then asks whether the detector learned that recording.
    /// </summary>
    private static void DayClues(List<BrushLoaded> loaded, BrushClassifier weights, BeatChordOptions o, StrokeQualityOptions so, int context, bool crossDay,
        Action<string> Out)
    {
        var marks = new List<bool?>();
        if (!crossDay)
        {
            Out("\n## 学習した録音を覚えていないかの手がかり");
            Out($"基準（結果を見る前に決めた）: (2) ブラッシングあり／なしを交互に弾いた確認用の録音（{BrushCheckDir}）の「なし」の区間で、検出器がブラッシングとしたフレームの割合が今の判定 +{Inv(ClueExtraShare * 100)}pt 以下。code.wav と (3) は参考。"
                + "（録音が1日分なので、日を見分ける (1) はない）");
        }
        else
        {
            Out("\n## 日の違いを覚えていないかの手がかり");
            Out($"基準（結果を見る前に決めた）: (1) 無音に近いフレームでの見分けやすさ max(AUC, 1 − AUC) が {Inv(ClueSeparation)} 未満、"
                + $"(2) ブラッシングあり／なしを交互に弾いた確認用の録音（{BrushCheckDir}）の「なし」の区間で、検出器がブラッシングとしたフレームの割合が今の判定 +{Inv(ClueExtraShare * 100)}pt 以下。code.wav と (3) は参考。");

            // (1) Quiet frames whose whole context is quiet too, so no played sound reaches the detector's input.
            var brushDays = loaded.Where(l => l.Kind == BrushTakeKind.BrushOnly).Select(l => l.Take.Day).ToHashSet();
            var quiet = new List<(double P, bool BrushDay, string Name)>();
            foreach (var l in loaded)
            {
                var f = l.Take.Frames;
                var p = weights.Probabilities(f);
                bool Quiet(int i) => f[i, BrushFeature.Level] >= QuietFrom && f[i, BrushFeature.Level] < -45;
                for (int i = context; i < f.Count - context; i++)
                    if (Enumerable.Range(i - context, 2 * context + 1).All(Quiet)) quiet.Add((p[i], brushDays.Contains(l.Take.Day) && l.Kind == BrushTakeKind.BrushOnly, l.Take.Name));
            }
            Out($"\n### (1) 無音に近いフレーム（{Inv(QuietFrom)}〜-45dB、前後 ±{context} フレームも同じ）");
            Out("| 録音 | フレーム | 検出器の確率の平均 | ブラッシングとした割合 |");
            Out("|---|---|---|---|");
            foreach (var g in quiet.GroupBy(q => q.Name))
                Out($"| {g.Key} | {g.Count()} | {g.Average(q => q.P):0.000} | {P(g.Average(q => q.P > weights.Threshold ? 1.0 : 0))} |");
            int nb = quiet.Count(q => q.BrushDay), nc = quiet.Count - nb;
            if (nb < ClueMinFrames || nc < ClueMinFrames)
            {
                Out($"\n判定: 未測定（無音に近いフレームが少ない: ブラッシングの日 {nb}、コードの日 {nc}。各 {ClueMinFrames} 以上が必要）");
                marks.Add(null);
            }
            else
            {
                double auc = BrushTimeSplit.Auc([.. quiet.Select(q => (q.P, q.BrushDay))]), sep = Math.Max(auc, 1 - auc);
                bool ok = sep < ClueSeparation;
                Out($"\n判定: AUC {auc:0.000}、見分けやすさ {sep:0.000} → **{(ok ? "問題なし" : "日の違いを覚えているおそれあり")}**");
                marks.Add(ok);
            }
        }

        // (2) and (3): the share of the sounding frames taken as brush strokes, now and by the detector.
        var config = SuiteConfig.Load(DefaultSuiteConfig);
        var (gs, code, _) = AppTakes(config, 0);
        double[] Shares(SuiteTake t)
        {
            var l = LoadSuite(t);
            var frames = BrushFeatures.Compute(l.Activations, l.Mono);
            var p = weights.Probabilities(frames);
            var now = new BeatChordPipeline(o, null, so).Prepare(l.Activations, l.Mono, l.Duration).Brushes;
            var sounding = Enumerable.Range(0, frames.Count).Where(i => frames[i, BrushFeature.Level] >= -45).ToList();
            if (sounding.Count == 0) return [double.NaN, double.NaN, 0];
            return [sounding.Average(i => now.Any(b => b.Start <= frames.Times[i] && frames.Times[i] < b.End) ? 1.0 : 0),
                sounding.Average(i => p[i] > weights.Threshold ? 1.0 : 0), sounding.Count];
        }
        // (2) The check recordings: sections with and without brush strokes played in turn (ranges B / C). Not for training.
        Out($"\n### (2) ブラッシングあり／なしの交互録音（確認だけに使う。{BrushCheckDir}）");
        var checks = Directory.Exists(BrushCheckDir)
            ? AudioFilesIn(BrushCheckDir).Where(x => File.Exists(Path.ChangeExtension(x, ".json"))).ToList()
            : [];
        if (checks.Count == 0)
        {
            Out("確認用の録音がない。判定: 未測定");
            marks.Add(null);
        }
        else
        {
            Out("| 録音 | 区間 | 音のあるフレーム | 今の判定でブラッシング | 検出器でブラッシング |");
            Out("|---|---|---|---|---|");
            var rows = new List<(string Name, double Now, double Clf, bool With)>();
            using (var model = new BasicPitchModel())
                foreach (string path in checks)
                {
                    var ranges = BrushPattern.Read(File.ReadAllText(Path.ChangeExtension(path, ".json")));
                    var mono = new AudioPreprocessor().Process(SuiteAudio.Load(path));
                    var act = model.Predict(mono);
                    var frames = BrushFeatures.Compute(act, mono);
                    var p = weights.Probabilities(frames);
                    var now = new BeatChordPipeline(o, null, so).Prepare(act, mono, (double)mono.Length / BasicPitchConstants.SampleRate).Brushes;
                    foreach (int i in Enumerable.Range(0, frames.Count))
                    {
                        double t = frames.Times[i];
                        char k = ranges.At(t);
                        if (k == '-' || frames[i, BrushFeature.Level] < -45) continue;
                        rows.Add((BrushNameOf(BrushCheckDir, path), now.Any(b => b.Start <= t && t < b.End) ? 1 : 0, p[i] > weights.Threshold ? 1 : 0, k == 'B'));
                    }
                }
            foreach (var (name, with) in rows.Select(r => r.Name).Distinct().Append("全体").SelectMany(n => new[] { (n, true), (n, false) }))
            {
                var g = rows.Where(r => r.With == with && (name == "全体" || r.Name == name)).ToList();
                Out($"| {name} | {(with ? "あり（参考）" : "なし")} | {g.Count} | {(g.Count == 0 ? "—" : P(g.Average(r => r.Now)))} | {(g.Count == 0 ? "—" : P(g.Average(r => r.Clf)))} |");
            }
            var without = rows.Where(r => !r.With).ToList();
            var withB = rows.Where(r => r.With).ToList();
            if (without.Count == 0) { Out("\n判定: 未測定（「なし」の区間に音のあるフレームがない）"); marks.Add(null); }
            else
            {
                double nowShare = without.Average(r => r.Now), clfShare = without.Average(r => r.Clf);
                bool ok = clfShare <= nowShare + ClueExtraShare + 1e-12;
                if (withB.Count > 0)
                    Out($"\n参考:「あり」−「なし」の差 今の判定 {(withB.Average(r => r.Now) - nowShare) * 100:+0.0;-0.0}pt、検出器 {(withB.Average(r => r.Clf) - clfShare) * 100:+0.0;-0.0}pt");
                Out($"\n判定: 「なし」で 今の判定 {P(nowShare)}、検出器 {P(clfShare)}（{(clfShare - nowShare) * 100:+0.0;-0.0}pt）→ **{(ok ? "問題なし" : "ブラッシングでないところを多くとりすぎ")}**");
                marks.Add(ok);
            }
        }

        var c = Shares(code);
        Out($"\n### 参考: {(crossDay ? "3日目" : "別の日")}のコードの録音（code.wav。ブラッシングも入っているので合否に使わない）");
        Out("| 録音 | 音のあるフレーム | 今の判定でブラッシング | 検出器でブラッシング |");
        Out("|---|---|---|---|");
        Out($"| code.wav | {c[2]} | {P(c[0])} | {P(c[1])} |");

        Out("\n### (3) 参考: GuitarSet（奏者ごとに1本、別の録音環境）");
        Out("| 録音 | 音のあるフレーム | 今の判定でブラッシング | 検出器でブラッシング |");
        Out("|---|---|---|---|");
        foreach (var t in gs.GroupBy(t => t.Player).Select(g => g.First()))
        {
            var s = Shares(t);
            Out($"| {t.Name} | {s[2]} | {P(s[0])} | {P(s[1])} |");
        }

        Out($"\n**手がかりのまとめ: {(marks.All(m => m == true) ? "問題なし。傾向を見る根拠として使える" : marks.Any(m => m == false) ? "問題あり。下の結果は傾向を見る根拠にもしない" : "未測定の手がかりがある。下の結果は参考まで")}**");
    }
}
