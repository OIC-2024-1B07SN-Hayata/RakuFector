using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Chords;
using ChordDetection.Core.Models;
using ChordDetection.Core.Signal;
using ChordDetection.Evaluation.Suite;
using ChordDetection.Infrastructure.Audio;
using ChordDetection.Infrastructure.BasicPitch;

/// <summary>
/// The trained brush-stroke detector (<see cref="BrushClassifier"/>): training and evaluation. Only brush strokes are learned.
///   --brush-train [dir]        recordings in datasets/own/brush_train/&lt;yyyyMMdd&gt;/: brush_only_*, chord_only_*, mix_* (+ mix_*.json)
///       [--context 3] [--features OnsetMax,NoteMax,…] [--silence-db -45] [--stroke-skip-ms 20] [--boundary-ms 20]
///       [--synth [--synth-strokes 40]]  made-up strokes instead of recordings: shows only that everything runs
///   --brush-clf-eval RUN       RUN = eval_results/brush_clf/&lt;run&gt;: frames of the recordings kept for it, own songs, GuitarSet [--limit N]
/// Results in eval_results/brush_clf/&lt;NNN&gt; (never overwritten).
/// </summary>
public static partial class GuitarSetEval
{
    private const string BrushClfOut = "eval_results/brush_clf", BrushTrainDir = "datasets/own/brush_train";

    private sealed record BrushRun(string Folder, bool Synthetic, bool Provisional, IReadOnlyList<BrushFeature> Features, int Context,
        BrushLabelOptions Labels, IReadOnlyList<string> Train, IReadOnlyList<string> Test, string SplitHow, string CrossValidation,
        double Penalty, double Threshold, int BrushFrames, int ChordFrames);

    private static readonly JsonSerializerOptions BrushJson = new()
    {
        WriteIndented = true, Converters = { new JsonStringEnumConverter() },
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    /// <summary>A recording with everything the frame-level evaluation needs.</summary>
    private sealed record BrushLoaded(BrushTrainTake Take, BrushTakeKind Kind, NoteActivations Activations, float[] Mono, double Duration,
        List<double> Strokes, BrushPattern? Pattern);

    /// <summary>Path of a recording inside its folder, with '/' ("20261211/brush_only_01.mp3").</summary>
    private static string BrushNameOf(string folder, string path) => Path.GetRelativePath(folder, path).Replace('\\', '/');

    private static BrushLoaded LoadBrushTake(string folder, string path, IPitchModel model, BrushLabelOptions labels)
    {
        var kind = BrushLabels.KindOf(path) ?? throw new InvalidDataException(path);
        string side = Path.ChangeExtension(path, ".json");
        if (kind == BrushTakeKind.Mix && !File.Exists(side)) throw new FileNotFoundException($"{side} が必要です（bpm・barOneSeconds・pattern、または ranges）");
        var pattern = kind == BrushTakeKind.Mix ? BrushPattern.Read(File.ReadAllText(side)) : null;
        var mono = new AudioPreprocessor().Process(SuiteAudio.Load(path));
        var act = model.Predict(mono);
        var frames = BrushFeatures.Compute(act, mono);
        var strokes = OnsetEnvelope.FromAudio(mono).Peaks(new BeatChordOptions().BrushOnsetQuantile);
        double[] level = [.. Enumerable.Range(0, frames.Count).Select(t => frames[t, BrushFeature.Level])];
        var take = new BrushTrainTake(BrushNameOf(folder, path), BrushLabels.DayOf(path), frames,
            BrushLabels.Of(kind, frames.Times, level, strokes, pattern, labels));
        return new BrushLoaded(take, kind, act, mono, (double)mono.Length / BasicPitchConstants.SampleRate, strokes, pattern);
    }

    /// <summary>The audio files under <paramref name="folder"/> (sub-folders too), in ordinal order.</summary>
    private static IEnumerable<string> AudioFilesIn(string folder) =>
        Directory.EnumerateFiles(folder, "*", SearchOption.AllDirectories).Order(StringComparer.Ordinal)
            .Where(p => SuiteAudio.Extensions.Contains(Path.GetExtension(p).ToLowerInvariant()));

    /// <summary>True for the made-up recordings of --brush-train --synth (a folder named synth_NNN on the path).</summary>
    private static bool IsSynthFolder(string folder) =>
        folder.Replace('\\', '/').Split('/').Any(s => s.StartsWith("synth_", StringComparison.Ordinal));

    public static int RunBrushTrain(string[] args)
    {
        double Number(string name, double v) => ArgOf(args, name) is { } s ? double.Parse(s, CultureInfo.InvariantCulture) : v;
        bool synth = args.Contains("--synth");
        var d = new BrushLabelOptions();
        // ArgOf refuses values starting with "--" only, so "-45" is fine.
        var labels = new BrushLabelOptions(Number("--silence-db", d.SilenceDb), Number("--stroke-skip-ms", d.StrokeSkip * 1000) / 1000, Number("--boundary-ms", d.BoundarySkip * 1000) / 1000);
        int context = (int)Number("--context", 3);
        var features = ArgOf(args, "--features") is { } list ? list.Split(',').Select(Enum.Parse<BrushFeature>).ToList() : [.. BrushFeatures.Default];

        string? outDir = null;
        string folder = ArgOf(args, "--brush-train") ?? BrushTrainDir;
        if (synth) { outDir = NextDir(BrushClfOut, "synth"); folder = Path.Combine(outDir, "audio"); WriteSynthBrushTakes(folder, (int)Number("--synth-strokes", 40)); }
        if (!Directory.Exists(folder)) { Console.WriteLine($"録音のフォルダがありません: {folder}"); return 1; }

        var loaded = new List<BrushLoaded>();
        using (var model = new BasicPitchModel())
            foreach (string path in AudioFilesIn(folder))
            {
                if (BrushLabels.KindOf(path) is null) { Console.WriteLine($"名前が brush_only_・chord_only_・mix_ のどれでもないため使わない: {BrushNameOf(folder, path)}"); continue; }
                loaded.Add(LoadBrushTake(folder, path, model, labels));
            }

        var log = new StringBuilder();
        void Out(string s = "") { Console.WriteLine(s); log.AppendLine(s); }
        Out("# ブラッシング検出器の学習");
        if (synth) Out("\n**合成音。動作の確認だけに使う。この重みと数値は、性能の根拠にしない。**");
        Out("\n| 録音 | 長さ（秒） | ブラッシングのフレーム | コードのフレーム | 使わないフレーム |");
        Out("|---|---|---|---|---|");
        foreach (var l in loaded)
            Out($"| {l.Take.Name} | {Inv(Math.Round(l.Duration, 1))} | {l.Take.Brushes} | {l.Take.Chords} | {l.Take.Labels.Length - l.Take.Brushes - l.Take.Chords} |");
        Out($"\n使わないフレーム = {Inv(labels.SilenceDb)}dB 未満、打弦の直後 {Inv(labels.StrokeSkip * 1000)}ms、ラベルの境目の前後 {Inv(labels.BoundarySkip * 1000)}ms。");

        var takes = loaded.Select(l => l.Take).ToList();
        if (!BrushTrainer.Usable(takes))
        {
            Out($"\n**学習できません**: ブラッシング {takes.Sum(t => t.Brushes)} フレーム、コード {takes.Sum(t => t.Chords)} フレーム。両方の録音が必要です"
                + $"（足りないもの: {(takes.Any(t => t.Brushes > 0) ? "" : "brush_only_* ")}{(takes.Any(t => t.Chords > 0) ? "" : "chord_only_*")}）。");
            return 1;
        }

        var (train, test, splitHow) = BrushTrainer.Split(takes);
        double penalty = BrushTrainer.FixedPenalty, threshold = BrushTrainer.FixedThreshold;
        bool provisional = test.Count == 0;
        string cvHow;
        Out($"\n分割: {splitHow}。学習 {train.Count} 本、評価用 {test.Count} 本{(test.Count > 0 ? "（" + string.Join("、", test.Select(t => t.Name)) + "）" : "")}");
        if (BrushTrainer.Folds(train) is { } cv)
        {
            var choice = BrushTrainer.CrossValidate(cv.Folds, features, context);
            (penalty, threshold) = (choice.Penalty, choice.Threshold);
            cvHow = $"{cv.How}、{cv.Folds.Count} 分割";
            Out($"\n## 交差検証（学習用の録音だけ、{cvHow}）");
            Out("| 正則化 | 対数損失（両方の種類を同じ重みで） | |");
            Out("|---|---|---|");
            foreach (var (p, loss) in choice.Losses) Out($"| {Inv(p)} | {loss:0.0000} | {(p == penalty ? "採用" : "")} |");
            Out($"\nしきい値 {Inv(threshold)}: 適合率 {P(choice.LeftOut.Precision)}、再現率 {P(choice.LeftOut.Recall)}、F1 {P(choice.LeftOut.F1)}（両方の種類を同じ重みで数えた値）");
        }
        else
        {
            provisional = true;
            cvHow = "なし（録音が足りない）";
            Out($"\n交差検証: {cvHow}。正則化 {Inv(penalty)} としきい値 {Inv(threshold)} は決めうちの値。");
        }
        if (provisional) Out("\n**仮の重み**: 録音が足りないため、学習に使っていない録音での性能は分からない。");

        outDir ??= NextDir(BrushClfOut, "run");
        string id = Path.GetFileName(outDir);
        var weights = BrushTrainer.Fit(train, features, context, penalty, threshold,
            (synth ? "SYNTHETIC, for checking only. " : provisional ? "Provisional. " : "") + $"run {id}, {train.Count} recordings");
        string file = Path.Combine(outDir, "weights.json");
        File.WriteAllText(file, weights.ToJson());
        var run = new BrushRun(folder.Replace('\\', '/'), synth, provisional, features, context, labels, [.. train.Select(t => t.Name)], [.. test.Select(t => t.Name)],
            splitHow, cvHow, penalty, threshold, train.Sum(t => t.Brushes), train.Sum(t => t.Chords));
        File.WriteAllText(Path.Combine(outDir, "config.json"), JsonSerializer.Serialize(run, BrushJson));

        var own = BrushTrainer.Count(train.SelectMany(t => weights.Probabilities(t.Frames).Zip(t.Labels, (p, l) => (P: p, L: l)).Where(x => x.L != BrushLabels.Unused)
            .Select(x => (x.P > threshold, x.L == BrushLabels.Brush))));
        Out($"\n学習に使ったフレーム: ブラッシング {run.BrushFrames}、コード {run.ChordFrames}。学習データ自身での F1 {P(own.F1)}（性能の根拠にはならない）");
        Out($"\n重み: {weights.Weights.Length + 1} 個、{new FileInfo(file).Length} バイト");
        Out("\n| 特徴量 | 重みの絶対値の合計（標準化後） |");
        Out("|---|---|");
        foreach (var (f, w) in features.Select((f, i) => (f, Enumerable.Range(0, 2 * context + 1).Sum(k => Math.Abs(weights.Weights[k * features.Count + i])))).OrderByDescending(x => x.Item2))
            Out($"| {f} | {w:0.000} |");
        File.WriteAllText(Path.Combine(outDir, "train.md"), log.ToString());
        Console.WriteLine($"→ {outDir}");
        return 0;
    }

    /// <summary>Two days of made-up recordings with every kind of file, so that the normal way through files and names is used.</summary>
    private static void WriteSynthBrushTakes(string folder, int strokes = 40)
    {
        int[][] shapes = [[40, 47, 52, 56, 59, 64], [45, 52, 57, 61, 64], [43, 47, 50, 55, 59, 67], [48, 52, 55, 60, 64]];
        double[] intervals = [0.08, 0.12, 0.20, 0.30];
        foreach (var (day, seed) in new[] { ("20000101", 1), ("20000102", 1000) })
        {
            string dir = Path.Combine(folder, day);
            Directory.CreateDirectory(dir);
            for (int i = 0; i < intervals.Length; i++)
                foreach (var (kind, pattern) in new[] { ("brush_only", "B"), ("chord_only", "C"), ("mix", "CBBB") })
                {
                    var (x, _) = StrokeTake(shapes[(i + seed) % shapes.Length], pattern, intervals[i], strokes, seed + 10 * i);
                    string wav = Path.Combine(dir, $"{kind}_{i + 1:00}.wav");
                    using (var w = new NAudio.Wave.WaveFileWriter(wav, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(BasicPitchConstants.SampleRate, 1))) w.WriteSamples(x, 0, x.Length);
                    if (kind == "mix")
                        File.WriteAllText(Path.ChangeExtension(wav, ".json"), JsonSerializer.Serialize(new { bpm = 15 / intervals[i], beatsPerBar = 4, barOneSeconds = 0.5, pattern }));
                }
        }
    }

    // ------------------------------------------------------------------ evaluation

    private static readonly (double From, double To, string Name)[] ClfIntervals =
        [(0, 0.10, "< 0.10秒"), (0.10, 0.14, "0.10〜0.14秒"), (0.14, 0.25, "0.14〜0.25秒"), (0.25, double.PositiveInfinity, "≥ 0.25秒")];

    private const string ClfNow = "今のアプリ", ClfHard = "(a) 硬い方式", ClfSoft = "(b) 柔らかい方式", ClfSoft2 = "(b2) 柔らかい方式＋確率も弱める";
    private static readonly string[] ClfSettings = [ClfNow, ClfHard, ClfSoft, ClfSoft2];

    /// <summary>The distance between the strokes around every frame: the 16th note for a mix_* recording with a pattern, else from the detected onsets.</summary>
    private static double[] IntervalOfFrames(BrushLoaded l)
    {
        var r = new double[l.Take.Frames.Count];
        for (int i = 0; i < r.Length; i++)
        {
            double t = l.Take.Frames.Times[i];
            if (l.Pattern is { Ranges: null } p) { r[i] = p.CellSeconds; continue; }
            int next = l.Strokes.FindIndex(s => s > t);
            // After the last stroke (or before the first) there is no next one: the longest group.
            r[i] = next <= 0 ? double.MaxValue : l.Strokes[next] - l.Strokes[next - 1];
        }
        return r;
    }

    /// <summary>(b2): the chord probabilities of a beat are also moved towards "all the same" by the share of it that is brush strokes.</summary>
    private static BeatScores TowardsUniform(BeatScores s) => s with
    {
        StateProbabilities = [.. s.StateProbabilities.Select((p, i) => p.Select(v => s.Features[i].FrameWeight * v + (1 - s.Features[i].FrameWeight) / p.Length).ToArray())],
    };

    /// <summary>The four settings on one take with the same beats.</summary>
    private static Dictionary<string, ChordAnalysis> ClfDecide(BeatChordOptions o, StrokeQualityOptions so, BrushClassifier weights, BeatContext now, BrushCurve curve,
        NoteActivations act, float[] mono, double duration)
    {
        var pipe = new BeatChordPipeline(o, null, so);
        var soft = pipe.Score(now with { Brushes = [], BrushCurve = curve }, act, [], mono, duration);
        return new Dictionary<string, ChordAnalysis>
        {
            [ClfNow] = pipe.Decide(now, act, [], mono, duration),
            [ClfHard] = pipe.Decide(now with { Brushes = curve.Spans(weights.Threshold) }, act, [], mono, duration),
            [ClfSoft] = pipe.Decode(soft),
            [ClfSoft2] = pipe.Decode(TowardsUniform(soft)),
        };
    }

    private sealed record ClfTake(Dictionary<string, SuiteScore> Scores, Dictionary<string, (int Beats, double Scored, double Right)> Uniform,
        FrameCounts NowAgreement, FrameCounts ClfAgreement);

    public static int RunBrushClfEval(string[] args, DetectionSensitivity sensitivity)
    {
        string runDir = ArgOf(args, "--brush-clf-eval") ?? throw new ArgumentException("--brush-clf-eval eval_results/brush_clf/run_NNN");
        if (!Directory.Exists(runDir)) runDir = Path.Combine(BrushClfOut, runDir);
        int limit = int.TryParse(ArgOf(args, "--limit"), out int lim) ? lim : 0;
        var run = JsonSerializer.Deserialize<BrushRun>(File.ReadAllText(Path.Combine(runDir, "config.json")), BrushJson)!;
        var weights = BrushClassifier.FromJson(File.ReadAllText(Path.Combine(runDir, "weights.json")));
        string outDir = NextDir(runDir, "eval");
        var log = new StringBuilder();
        void Out(string s = "") { Console.WriteLine(s); log.AppendLine(s); }
        var config = SuiteConfig.Load(DefaultSuiteConfig);
        var th = config.Thresholds;
        var o = DetectionProfiles.Beats(sensitivity);
        var so = DetectionProfiles.StrokeQuality(sensitivity);
        var verdicts = new List<(string Name, string Mark, string Why)>();

        Out($"# ブラッシング検出器の評価（{runDir.Replace('\\', '/')}）");
        if (run.Synthetic) Out("\n**合成音で学習した重み。動作の確認だけに使う。下の数値は性能の根拠にしない。**");
        else if (run.Provisional) Out("\n**仮の重み（録音が足りない）。採用の判定には使えない。**");
        if (limit > 0) Out($"\n**曲数を制限（--limit {limit}）。採用の判定には使えない。**");
        Out($"\n学習: {run.Train.Count} 本、ブラッシング {run.BrushFrames} フレーム、コード {run.ChordFrames} フレーム。分割: {run.SplitHow}。交差検証: {run.CrossValidation}。正則化 {Inv(run.Penalty)}、しきい値 {Inv(run.Threshold)}");

        // ---------- 1. frames ----------
        Out("\n## 1. フレーム単位（評価用の録音）");
        if (run.Test.Count == 0)
        {
            Out("評価用の録音がないため、測れない。");
            verdicts.Add(("フレーム: 0.10秒未満の再現率が今より高い", "未測定", "評価用の録音なし"));
            verdicts.Add(("フレーム: 0.25秒以上の適合率が下がらない", "未測定", "評価用の録音なし"));
        }
        else
        {
            if (!run.Synthetic) NoteTestUse(runDir, run, Out);
            var frames = new List<(double Interval, bool Brush, bool Now, bool Clf)>();
            using (var model = new BasicPitchModel())
                foreach (string name in run.Test)
                {
                    var l = LoadBrushTake(run.Folder, Path.Combine(run.Folder, name), model, run.Labels);
                    var now = new BeatChordPipeline(o, null, so).Prepare(l.Activations, l.Mono, l.Duration).Brushes;
                    var p = weights.Probabilities(l.Take.Frames);
                    var gaps = IntervalOfFrames(l);
                    for (int i = 0; i < p.Length; i++)
                        if (l.Take.Labels[i] != BrushLabels.Unused)
                            frames.Add((gaps[i], l.Take.Labels[i] == BrushLabels.Brush, now.Any(b => b.Start <= l.Take.Frames.Times[i] && l.Take.Frames.Times[i] < b.End), p[i] > weights.Threshold));
                }
            Out("打弦の間隔は、mix_ の録音では16分音符の長さ、ほかの録音では検出した打弦の間隔。");
            Out("\n| 打弦の間隔 | フレーム（ブラッシング / コード） | 今の判定 適合率 | 再現率 | F1 | 検出器 適合率 | 再現率 | F1 |");
            Out("|---|---|---|---|---|---|---|---|");
            (FrameCounts Now, FrameCounts Clf) Row(string name, Func<double, bool> pick)
            {
                var f = frames.Where(x => pick(x.Interval)).ToList();
                var (a, b) = (BrushTrainer.Count(f.Select(x => (x.Now, x.Brush))), BrushTrainer.Count(f.Select(x => (x.Clf, x.Brush))));
                Out($"| {name} | {f.Count(x => x.Brush)} / {f.Count(x => !x.Brush)} | {P(a.Precision)} | {P(a.Recall)} | {P(a.F1)} | {P(b.Precision)} | {P(b.Recall)} | {P(b.F1)} |");
                return (a, b);
            }
            var rows = ClfIntervals.Select(v => Row(v.Name, x => x >= v.From && x < v.To)).ToList();
            Row("全体", _ => true);
            void Compare(string name, double now, double clf, bool strictly) => verdicts.Add((name,
                double.IsNaN(now) || double.IsNaN(clf) ? "未測定" : (strictly ? clf > now : clf >= now - 1e-12) ? "合格" : "不合格", $"{P(now)} → {P(clf)}"));
            Compare("フレーム: 0.10秒未満の再現率が今より高い", rows[0].Now.Recall, rows[0].Clf.Recall, true);
            Compare("フレーム: 0.25秒以上の適合率が下がらない", rows[^1].Now.Precision, rows[^1].Clf.Precision, false);
        }

        // ---------- 2. own songs, per time through the progression ----------
        Out("\n## 2. コード判定：自分の録音（進行1周ごと）");
        var simplifier = new ChordSimplifier();
        var notes = new List<string>();
        var entry = config.Datasets.First(x => x.Kind == "own");
        string ownDir = entry.Path ?? "datasets/own";
        var songs = OwnSuiteTakes(entry, notes).Where(t => t.HasLabels).Select(t => (Take: t, Bars: LoopBars(ownDir, t.Name))).Where(x => x.Bars > 0 && x.Take.Beats is { Count: > 1 }).ToList();
        if (songs.Count == 0)
        {
            Out("正解（<名前>.chords.csv）と、<名前>.json の bpm・barOneSeconds・loopBars（1周の小節数）がそろった録音がないため、測れない。");
            foreach (string k in ClfSettings.Skip(1)) verdicts.Add(($"自分の録音 {k}", "未測定", "録音なし"));
        }
        else
        {
            EnsureSuiteCache(songs.Select(x => x.Take));
            var diffs = ClfSettings.ToDictionary(k => k, _ => new List<double>());
            Out("| 録音 | 周 | " + string.Join(" | ", ClfSettings) + " |");
            Out("|---|---|" + string.Concat(ClfSettings.Select(_ => "---|")));
            foreach (var (t, bars) in songs)
            {
                var l = LoadSuite(t);
                var now = new BeatChordPipeline(o, null, so).Prepare(l.Activations, l.Mono, l.Duration);
                var result = ClfDecide(o, so, weights, now, weights.Detect(l.Activations, l.Mono), l.Activations, l.Mono, l.Duration);
                double bar = (t.Beats![1] - t.Beats[0]) * t.BeatsPerBar, first = t.Beats[t.DownbeatIndex];
                for (int n = 0; first + (n + 1) * bars * bar <= l.Duration + 0.01; n++)
                {
                    double a = first + n * bars * bar, b = a + bars * bar;
                    var refs = t.Reference.Where(r => r.End > a && r.Start < b).Select(r => r with { Start = Math.Max(a, r.Start), End = Math.Min(b, r.End) }).ToList();
                    var acc = ClfSettings.Select(k => SuiteMetrics.Measure(refs, [.. result[k].Chords.Select(c => PredOf(simplifier, c))], t.Beats, l.Duration, config.Metrics).Accuracy).ToList();
                    if (double.IsNaN(acc[0])) continue;
                    Out($"| {t.Name} | {n + 1} | {string.Join(" | ", acc.Select(P))} |");
                    for (int k = 0; k < acc.Count; k++) diffs[ClfSettings[k]].Add(acc[k] - acc[0]);
                }
            }
            foreach (string k in ClfSettings.Skip(1))
            {
                var j = Verdict.SplicedTarget(diffs[k], th); // mean ≥ +1.0 pt and the interval above 0
                verdicts.Add(($"自分の録音 {k}", j.Mark, j.Reason.Replace("曲", "周")));
            }
        }

        // ---------- 3. GuitarSet ----------
        Out("\n## 3. コード判定：GuitarSet");
        var gs = GuitarSetSuiteTakes(config, limit, out var allTakes);
        var tracks = allTakes.ToDictionary(t => t.Name, t => t.Track);
        EnsureSuiteCache(gs);
        string[] genres = [.. gs.Select(t => t.Group).Distinct().Order()];
        var wrongRoute = new ConcurrentBag<string>();
        var agreement = new Dictionary<string, ClfTake[]>();
        foreach (var (mode, title) in new[] { ("true", "正解の拍"), ("est", "推定した拍") })
        {
            var r = new ClfTake[gs.Count];
            Parallel.For(0, gs.Count, i =>
            {
                var t = gs[i];
                var l = LoadSuite(t);
                var known = mode == "true" ? BeatTimeline.FromBeatTimes(t.Beats!, t.BeatsPerBar, t.DownbeatIndex) : null;
                var now = new BeatChordPipeline(o, null, so).Prepare(l.Activations, l.Mono, l.Duration, knownBeats: known);
                var frames = BrushFeatures.Compute(l.Activations, l.Mono);
                var curve = new BrushCurve(frames.Times, weights.Probabilities(frames));
                var result = ClfDecide(o, so, weights, now, curve, l.Activations, l.Mono, l.Duration);
                // The app's own way (the setting in the options) must give the same as the comparison made here.
                if (i % 20 == 0)
                    foreach (var (k, m) in new[] { (ClfHard, BrushDetectorMode.Hard), (ClfSoft, BrushDetectorMode.Soft) })
                        if (FirstMismatch(result[k].Chords, new BeatChordPipeline(o with { BrushDetector = m }, null, so) { BrushWeights = weights }
                                .Analyze(l.Activations, [], l.Mono, l.Duration, knownBeats: known).Chords, withConfidence: true) is { } why) wrongRoute.Add($"{t.Name} {k}: {why}");
                var simple = new ChordSimplifier();
                var scores = result.ToDictionary(x => x.Key, x => SuiteMetrics.Measure(t.Reference, [.. x.Value.Chords.Select(c => PredOf(simple, c))], t.Beats!, l.Duration, config.Metrics));
                var uniform = result.ToDictionary(x => x.Key, x =>
                {
                    var u = UnitScores(t.Reference, x.Value, now.Units).Where((_, b) => x.Value.BeatRows![b].IsBrushing).ToList();
                    return (u.Count, u.Sum(v => v.Scored), u.Sum(v => v.Right));
                });
                var approx = ApproximateBrushes(l.Activations, tracks[t.Name].Notes, MainRule, l.Mono, now.Units.Count > 0 ? now.Units[^1].End : 0, o.MaxBrushSeconds);
                bool In(List<(double Start, double End)> s, double x) => s.Any(b => b.Start <= x && x < b.End);
                var audible = Enumerable.Range(0, frames.Count).Where(f => frames[f, BrushFeature.Level] >= run.Labels.SilenceDb).ToList();
                r[i] = new ClfTake(scores, uniform,
                    BrushTrainer.Count(audible.Select(f => (In(now.Brushes, frames.Times[f]), In(approx, frames.Times[f])))),
                    BrushTrainer.Count(audible.Select(f => (curve.Probability[f] > weights.Threshold, In(approx, frames.Times[f])))));
            });
            agreement[mode] = r;
            var all = Enumerable.Range(0, gs.Count).Where(i => r[i].Scores[ClfNow].ScoredSeconds > 0).ToList();
            double Acc(string k, IEnumerable<int> idx) => SuiteScore.Sum(idx.Select(i => r[i].Scores[k])).Accuracy;
            Out($"\n### {title}（{all.Count} 曲）");
            Out("正解率は、今のアプリとの差（pt）を併記。全体の差の区間は、曲ごとの差の平均の95%区間。");
            Out("| 設定 | 全体 | 全体の差の区間 | " + string.Join(" | ", genres) + " | 全コード同じ確率になった拍（その拍の正解率） |");
            Out("|---|---|---|" + string.Concat(genres.Select(_ => "---|")) + "---|");
            foreach (string k in ClfSettings)
            {
                string Cell(List<int> idx) => k == ClfNow ? P(Acc(k, idx)) : $"{P(Acc(k, idx))}（{D(Acc(k, idx) - Acc(ClfNow, idx))}）";
                var diffs = all.Select(i => r[i].Scores[k].Accuracy - r[i].Scores[ClfNow].Accuracy).ToList();
                var (lo, hi) = Verdict.BootstrapMeanInterval(diffs, th.BootstrapResamples, th.BootstrapSeed, th.BootstrapLevel);
                double scored = all.Sum(i => r[i].Uniform[k].Scored), right = all.Sum(i => r[i].Uniform[k].Right);
                Out($"| {k} | {Cell(all)} | {(k == ClfNow ? "基準" : $"[{D(lo)}, {D(hi)}]")} | {string.Join(" | ", genres.Select(g => Cell([.. all.Where(i => gs[i].Group == g)])))} | {all.Sum(i => r[i].Uniform[k].Beats)}（{P(scored > 0 ? right / scored : double.NaN)}） |");
                if (k == ClfNow) continue;
                var guard = Verdict.GuitarSetGuard(Acc(k, all) - Acc(ClfNow, all),
                    genres.ToDictionary(g => g, g => { var gi = all.Where(i => gs[i].Group == g).ToList(); return Acc(k, gi) - Acc(ClfNow, gi); }), th);
                verdicts.Add(($"GuitarSet（{title}） {k}", guard.Mark, guard.Reason));
            }
            var csv = new List<string> { "take,group,setting,accuracy,scored_sec,correct_sec" };
            for (int i = 0; i < gs.Count; i++)
                foreach (var (k, s) in r[i].Scores) csv.Add(string.Create(CultureInfo.InvariantCulture, $"{gs[i].Name},{gs[i].Group},{k},{s.Accuracy:0.######},{s.ScoredSeconds:0.###},{s.CorrectSeconds:0.###}"));
            File.WriteAllLines(Path.Combine(outDir, $"guitarset_{mode}.csv"), csv);
        }
        Out($"\n- アプリの設定（Hard / Soft）で動かした出力との不一致: {wrongRoute.Count} {string.Join("、", wrongRoute.Take(3))}");

        Out("\n### 参考：近似のブラッシングとの一致（フレーム単位、音のある部分）");
        Out("近似は正解ではない（Basic Pitch の打弦のうち、注釈に音符がないもの。`--brush-study gs` と同じ作り方）。");
        Out("| 範囲 | 今の判定 適合率 | 再現率 | 検出器 適合率 | 再現率 |");
        Out("|---|---|---|---|---|");
        foreach (var (name, group) in new[] { ("Funk", (string?)"Funk"), ("全体", null) })
        {
            var r = agreement["true"].Where((_, i) => group is null || gs[i].Group == group).ToList();
            static FrameCounts Add(IEnumerable<FrameCounts> c) { var l = c.ToList(); return new(l.Sum(x => x.TruePositive), l.Sum(x => x.FalsePositive), l.Sum(x => x.FalseNegative), l.Sum(x => x.TrueNegative)); }
            var (a, b) = (Add(r.Select(x => x.NowAgreement)), Add(r.Select(x => x.ClfAgreement)));
            Out($"| {name} | {P(a.Precision)} | {P(a.Recall)} | {P(b.Precision)} | {P(b.Recall)} |");
        }

        Out("\n## 採用の基準（docs/evaluation-design.md）");
        if (run.Synthetic || run.Provisional || limit > 0) Out("**この実行は動作の確認・参考であり、採用の判定ではない。**\n");
        Out("| 基準 | 結果 | 値 |");
        Out("|---|---|---|");
        foreach (var (name, mark, why) in verdicts) Out($"| {name} | {mark} | {why} |");
        File.WriteAllText(Path.Combine(outDir, "report.md"), log.ToString());
        Console.WriteLine($"→ {outDir}");
        return wrongRoute.IsEmpty ? 0 : 1;
    }

    /// <summary>Bars of one time through the progression ("loopBars" in the song's JSON); 0 when not given.</summary>
    private static int LoopBars(string dir, string name)
    {
        string path = Path.Combine(dir, name + ".json");
        if (!File.Exists(path)) return 0;
        using var d = JsonDocument.Parse(File.ReadAllText(path));
        return d.RootElement.TryGetProperty("loopBars", out var v) && v.TryGetInt32(out int bars) ? bars : 0;
    }

    /// <summary>The recordings kept for the evaluation should decide once: every use is written down, and a second one is pointed out.</summary>
    private static void NoteTestUse(string runDir, BrushRun run, Action<string> log)
    {
        string path = Path.Combine(BrushClfOut, "test_use.csv"), key = string.Join(" ", run.Test.Order(StringComparer.Ordinal));
        int before = File.Exists(path) ? File.ReadLines(path).Count(l => l.Split(',').ElementAtOrDefault(2) == key) : 0;
        File.AppendAllText(path, $"{DateTime.Now:yyyy-MM-dd HH:mm},{Path.GetFileName(runDir)},{key}\n");
        if (before > 0) log($"\n**注意**: この評価用の録音は、すでに {before} 回使われている。結果を見て設定を変えた場合、下の値は良く出やすい。\n");
    }
}
