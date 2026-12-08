using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Evaluation;
using ChordDetection.Core.Models;
using ChordDetection.Core.Signal;
using ChordDetection.Infrastructure.BasicPitch;

/// <summary>
/// Cross-validation and root experiment on GuitarSet (annotated beats, note filters off):
/// B. leave-one-player-out cross-validation of the five parameters; C. why Funk gets the root wrong;
/// D. root improvements D1–D3 compared by cross-validation; E. the "other" extra notes split further.
/// Every take is decided once per setting (beats, brush strokes and the beat chroma of every floor are found once per take);
/// each fold only adds up the per-take scores of its tuning players.
/// </summary>
public static partial class GuitarSetEval
{
    /// <summary>Floors whose beat chroma is computed per take (the search axes and their extension steps).</summary>
    private static readonly double[] CvFloors = [0.025, 0.05, 0.1, 0.15, 0.2, 0.25];

    /// <summary>One take ready for the search: features per floor and per-beat facts for the analyses.</summary>
    private sealed record CvTake(string Name, string Player, string Style, IReadOnlyList<MajMinSpan> Chords, double Duration,
        Dictionary<double, List<BeatFeature>> Features, int[] LowestDetected, List<HashSet<int>> Played, OveruseMetrics Overuse)
    {
        public bool IsTest => Player is "04" or "05";
    }

    /// <summary>One search axis: values, and the steps it may still be extended by (closest first).</summary>
    private sealed class Axis(string name, IEnumerable<double> values, IEnumerable<double> lower, IEnumerable<double> upper)
    {
        public string Name { get; } = name;
        public List<double> Values { get; } = [.. values.Order()];
        public Queue<double> Lower { get; } = new(lower);
        public Queue<double> Upper { get; } = new(upper);

        /// <summary>"lower" / "upper" when <paramref name="v"/> is an end of the axis, else null.</summary>
        public string? Edge(double v) => Values.Count < 2 ? null : v == Values[0] ? "下" : v == Values[^1] ? "上" : null;

        /// <summary>Extends by one step on the side of <paramref name="v"/> when it is an end; false when it cannot.</summary>
        public bool ExtendAt(double v)
        {
            if (Values.Count >= 2 && v == Values[0] && Lower.Count > 0) { Values.Insert(0, Lower.Dequeue()); return true; }
            if (Values.Count >= 2 && v == Values[^1] && Upper.Count > 0) { Values.Add(Upper.Dequeue()); return true; }
            return false;
        }

        public double Of(GridPoint p) => Name switch
        {
            "floor" => p.Floor, "s" => p.S, "bass_bonus" => p.BassBonus, "temp" => p.Temp, _ => p.Stay,
        };
    }

    private static List<GridPoint> Cartesian(IReadOnlyList<Axis> a) =>
        [.. from f in a[0].Values from s in a[1].Values from b in a[2].Values from t in a[3].Values from st in a[4].Values
            select new GridPoint(f, s, b, t, st)];

    /// <summary>The per-take scores of every setting tried with one set of D options.</summary>
    private sealed class CvEngine(List<CvTake> takes, BeatChordOptions baseOptions)
    {
        public Dictionary<GridPoint, MajMinMetrics[]> Cache { get; } = [];
        public BeatChordOptions BaseOptions { get; } = baseOptions;

        public void Ensure(IEnumerable<GridPoint> points, string label)
        {
            var missing = points.Distinct().Where(p => !Cache.ContainsKey(p)).ToList();
            if (missing.Count == 0) return;
            var groups = missing.GroupBy(p => (p.Floor, p.S, p.BassBonus, p.Temp)).Select(g => (Key: g.Key, Stays: g.ToList())).ToList();
            var scorers = groups.Select(g => g.Key).Select(k => (k.S, k.BassBonus, k.Temp)).Distinct()
                .ToDictionary(k => k, k => new BeatChordScorer(BaseOptions with { HarmonicDecay = k.S, BassRootBonus = k.BassBonus, Temperature = k.Temp }));
            var results = missing.ToDictionary(p => p, _ => new MajMinMetrics[takes.Count]);
            int done = 0;
            var started = DateTime.Now;
            Parallel.For(0, takes.Count, i =>
            {
                var t = takes[i];
                foreach (var (key, stays) in groups)
                {
                    var scorer = scorers[(key.S, key.BassBonus, key.Temp)];
                    var feats = t.Features[key.Floor];
                    var probs = feats.Select(scorer.Probabilities).ToList();
                    foreach (var p in stays)
                        results[p][i] = Measure(t, Labels(feats, probs, scorer, p.Apply(BaseOptions)));
                }
                int n = Interlocked.Increment(ref done);
                if (n % 30 == 0 || n == takes.Count) Console.WriteLine($"  {label}: {n}/{takes.Count} 曲（{missing.Count} 通り、{(DateTime.Now - started).TotalSeconds:0} 秒）");
            });
            foreach (var (p, r) in results) Cache[p] = r;
        }

        /// <summary>The per-beat labels of one take with one setting.</summary>
        public string[] LabelsOf(CvTake t, GridPoint p)
        {
            var o = p.Apply(BaseOptions);
            var scorer = new BeatChordScorer(o);
            var feats = t.Features[p.Floor];
            return Labels(feats, feats.Select(scorer.Probabilities).ToList(), scorer, o);
        }

        public MajMinMetrics Sum(GridPoint p, Func<CvTake, bool> use) =>
            MajMinMetrics.Sum(Enumerable.Range(0, takes.Count).Where(i => use(takes[i])).Select(i => Cache[p][i]));

        /// <summary>Highest accuracy on the takes selected (fewer changes per minute on a tie, then the text, so the choice is reproducible).</summary>
        public GridPoint Best(IEnumerable<GridPoint> points, Func<CvTake, bool> use) =>
            points.Select(p => (P: p, M: Sum(p, use)))
                .OrderByDescending(r => r.M.Accuracy).ThenBy(r => r.M.ChangesPerMinute).ThenBy(r => r.P.ToString(), StringComparer.Ordinal)
                .First().P;
    }

    /// <summary>
    /// Stages D and E of <see cref="BeatChordPipeline.Decide"/> (without the key) on ready features, as labels per beat:
    /// the same path and output classes, without building the chord objects.
    /// </summary>
    private static string[] Labels(List<BeatFeature> feats, List<double[]> probs, BeatChordScorer scorer, BeatChordOptions o)
    {
        bool sumFirst = scorer.HasExtraStates && o.ExtraStates == ExtraStateMode.SumThenViterbi;
        var input = sumFirst ? probs.Select(scorer.ToOutput).ToList() : probs;
        if (o.Stay != StayMode.Fixed)
            o = o with { SelfTransition = BeatChordPipeline.StayOf(scorer, feats, scorer.HasExtraStates ? [.. probs.Select(scorer.ToOutput)] : probs, o) };
        var path = BeatChordViterbi.Decode(input, sumFirst ? scorer.OutputStates : scorer.States, o);
        return [.. path.Select(i => MajMinLabels.FromChord((sumFirst ? scorer.OutputStates[i] : scorer.OutputStates[scorer.States[i].OutputIndex]).Chord))];
    }

    private static MajMinMetrics Measure(CvTake t, string[] labels)
    {
        var f = t.Features[CvFloors[0]];
        return MajMinEvaluator.Measure(t.Chords, [.. labels.Select((l, i) => (f[i].Start, f[i].End, l))], t.Duration);
    }

    /// <summary>The scored label with the longest overlap of [start, end); null when none.</summary>
    private static string? LabelAt(IReadOnlyList<MajMinSpan> spans, double start, double end)
    {
        string? best = null;
        double bestOverlap = 0;
        foreach (var s in spans)
        {
            double o = Math.Min(end, s.EndSeconds) - Math.Max(start, s.StartSeconds);
            if (o > bestOverlap) { bestOverlap = o; best = s.Label; }
        }
        return best;
    }

    /// <summary>
    /// Every take once (in parallel): beats and brush strokes from the annotated beats, the beat chroma of every floor in
    /// <see cref="CvFloors"/>, and per-beat facts with <paramref name="prevOptions"/>' floor. On the first take of every player
    /// the search shortcut is compared with the pipeline for every option set of <paramref name="checks"/>; mismatches go to <paramref name="verify"/>.
    /// </summary>
    private static List<CvTake> PrepareCvTakes(List<Take> takes, string cacheDir, BeatChordOptions baseOptions, BeatChordOptions prevOptions,
        StrokeQualityOptions strokes, IEnumerable<(string Name, BeatChordOptions O)> checks, ConcurrentBag<string> verify)
    {
        Console.WriteLine("準備: 全曲の拍・ブラッシング・各 floor の拍ごとの12音");
        var prepared = new CvTake[takes.Count];
        var pipeline = new BeatChordPipeline(baseOptions, null, strokes);
        int ready = 0;
        Parallel.For(0, takes.Count, i =>
        {
            var l = LoadOne(takes[i], cacheDir);
            var ctx = pipeline.Prepare(l.Activations, l.Mono, l.Duration, knownBeats: l.TrueBeats);
            var feats = new Dictionary<double, List<BeatFeature>>();
            foreach (double floor in CvFloors)
            {
                var o = baseOptions with { Floor = floor };
                feats[floor] = BeatAggregator.Aggregate(FrameChroma.FromActivations(l.Activations, o), ctx.Units, ctx.Onsets, l.Mono, ctx.Brushes, o);
            }
            // Per-beat notes with the previous best floor (no filters): lowest detected note, played notes, extra-note causes.
            var perUnit = NoteFilters.MedianPerUnit(FrameChroma.NoteMatrix(l.Activations, prevOptions), ctx.Units);
            var f0 = feats[prevOptions.Floor];
            var lowest = new int[ctx.Units.Count];
            var played = new List<HashSet<int>>(ctx.Units.Count);
            var overuse = new OveruseMetrics();
            var previous = new HashSet<int>();
            for (int u = 0; u < ctx.Units.Count; u++)
            {
                var (start, end) = ctx.Units[u];
                lowest[u] = RootStats.LowestDetected(perUnit[u]);
                var p = NoteOveruse.PlayedNotes(l.Take.Track.Notes, start, end);
                played.Add(p);
                overuse.Add(NoteOveruse.Measure(perUnit[u], f0[u].Chroma, p, previous, f0[u].IsBrushing));
                previous = p;
            }
            var take = new CvTake(l.Take.Name, l.Take.Player, Describe(l.Take.Name).Style, l.Take.Track.Chords, l.Duration, feats, lowest, played, overuse);
            prepared[i] = take;

            // The shortcut must give what the pipeline gives: checked on the first take of every player, with every D option.
            if (takes.IndexOf(takes.First(t => t.Player == l.Take.Player)) == i)
                foreach (var (name, d) in checks)
                {
                    var full = MajMinEvaluator.Measure(l.Take.Track.Chords,
                        new BeatChordPipeline(d, null, strokes).Decide(ctx, l.Activations, [], l.Mono, l.Duration).Chords, l.Duration);
                    var sc = new BeatChordScorer(d);
                    var fd = feats[d.Floor];
                    var fast = Measure(take, Labels(fd, fd.Select(sc.Probabilities).ToList(), sc, d));
                    if (Math.Abs(full.CorrectSeconds - fast.CorrectSeconds) > 1e-6 || full.Changes != fast.Changes)
                        verify.Add($"{l.Take.Name} {name}: 本体 {full.Accuracy:P2} / 近道 {fast.Accuracy:P2}");
                }
            int n = Interlocked.Increment(ref ready);
            if (n % 30 == 0 || n == takes.Count) Console.WriteLine($"  準備 {n}/{takes.Count} 曲");
        });
        return [.. prepared];
    }

    private static int RunRootCv(Settings settings, List<Take> takes)
    {
        string outDir = settings.RootCvOut!;
        // Never overwrite an earlier run: a new numbered folder when this one already has a report.
        for (int k = 2; File.Exists(Path.Combine(outDir, "report.md")); k++) outDir = settings.RootCvOut! + "_" + k;
        Directory.CreateDirectory(outDir);
        string cacheDir = Path.Combine(settings.Root, "cache");
        using (var model = new BasicPitchModel()) EnsureCache(takes, model, cacheDir); // reads only: every take is cached
        var strokes = DetectionProfiles.StrokeQuality(settings.Sensitivity);
        // A fixed stay, whatever the app's profile decides: the search sets the five parameters on top of this.
        var baseOptions = DetectionProfiles.BeatsLegacy(settings.Sensitivity) with { Stay = StayMode.Fixed };
        var prevOptions = PreviousBest(baseOptions);
        var prev = new GridPoint(prevOptions.Floor, prevOptions.HarmonicDecay, prevOptions.BassRootBonus, prevOptions.Temperature, prevOptions.SelfTransition);
        var report = new StringBuilder();
        void Out(string line = "") { Console.WriteLine(line); report.AppendLine(line); }
        var started = DateTime.Now;

        // ---- 0. every take once: beats, brush strokes, beat chroma of every floor, per-beat facts ----
        var verify = new ConcurrentBag<string>();
        var all = PrepareCvTakes(takes, cacheDir, baseOptions, prevOptions, strokes, DVariants(prevOptions), verify);
        var players = all.Select(t => t.Player).Distinct().Order().ToList();
        var styles = all.Select(t => t.Style).Distinct().Order().ToList();
        var folds = CrossValidation.LeaveOnePlayerOut(players);

        Out("# 交差検証とルート推定の改善");
        Out($"全 {all.Count} 曲（演奏者 {string.Join("・", players)}）、正解の拍、感度 {settings.Sensitivity}、ノイズフィルタ F1〜F5 はオフ。");
        Out($"前回の最良値: {prev}（演奏者 00〜03 で選んだもの）");
        Out(verify.IsEmpty ? "検算: 各演奏者の最初の曲で、探索用の近道とパイプライン本体の結果が D の全設定で一致した。"
            : "**検算で不一致あり**: " + string.Join("; ", verify.Order()));

        // ---- B. leave-one-player-out cross-validation ----
        var engine = new CvEngine(all, baseOptions);
        var axes = new List<Axis>
        {
            new("floor", [0.05, 0.1, 0.15, 0.2], [0.025], [0.25]),
            new("s", [0.05, 0.1, 0.2, 0.3, 0.45], [0.0], [0.6]),
            new("bass_bonus", [0.0, 0.1, 0.2, 0.4, 0.6], [], [0.8, 1.0]),
            new("temp", [0.03, 0.05, 0.1, 0.2], [0.02], [0.3]),
            new("stay", [0.6, 0.75, 0.85, 0.92, 0.97, 0.99], [0.5], [0.995]),
        };
        var extensions = new List<string>();
        List<(CrossValidationFold Fold, GridPoint Best)> chosen;
        while (true)
        {
            var grid = Cartesian(axes);
            engine.Ensure(grid, $"B 交差検証（{grid.Count} 通り）");
            chosen = [.. folds.Select(f => (f, engine.Best(grid, t => t.Player != f.Test)))];
            bool extended = false;
            foreach (var a in axes)
                foreach (double v in chosen.Select(c => a.Of(c.Best)).Distinct().ToList())
                    if (a.ExtendAt(v)) { extended = true; extensions.Add($"{a.Name} に {(v == a.Values[1] ? a.Values[0] : a.Values[^1]).ToString(CultureInfo.InvariantCulture)} を追加"); }
            if (!extended) break;
        }
        var finalGrid = Cartesian(axes);
        Out($"\n## B. 演奏者ごとの交差検証（6回、1回 = 1人を評価用・残り5人で調整）");
        Out($"探索範囲（{finalGrid.Count} 通り）: {string.Join("、", axes.Select(a => $"{a.Name} [{string.Join(", ", a.Values.Select(v => v.ToString(CultureInfo.InvariantCulture)))}]"))}");
        Out(extensions.Count > 0 ? $"選ばれた値が範囲の端だったので広げた: {string.Join("、", extensions)}" : "どの回でも、選ばれた値は範囲の内側か、これ以上広げられない端だった。");

        var heldOut = new List<(CvTake T, MajMinMetrics M)>();
        var foldCsv = new StringBuilder("test_player,floor,s,bass_bonus,temp,stay,tune_accuracy,test_accuracy,test_root_accuracy,edges\n");
        Out("\n| 評価用 | 選ばれたパラメータ | 端 | 調整用の正解率 | 評価用の正解率 | 評価用のルート正解率 |");
        Out("|---|---|---|---|---|---|");
        var foldAcc = new List<double>();
        foreach (var (fold, best) in chosen)
        {
            var tuneM = engine.Sum(best, t => t.Player != fold.Test);
            var testM = engine.Sum(best, t => t.Player == fold.Test);
            for (int i = 0; i < all.Count; i++) if (all[i].Player == fold.Test) heldOut.Add((all[i], engine.Cache[best][i]));
            foldAcc.Add(testM.Accuracy);
            string edges = string.Join(" ", axes.Where(a => a.Edge(a.Of(best)) is not null).Select(a => $"{a.Name}({a.Edge(a.Of(best))})"));
            Out($"| {fold.Test} | {best} | {(edges.Length > 0 ? "**" + edges + "**" : "—")} | {tuneM.Accuracy:P1} | {testM.Accuracy:P1} | {testM.RootAccuracy:P1} |");
            foldCsv.AppendLine(string.Create(CultureInfo.InvariantCulture,
                $"{fold.Test},{best.Floor},{best.S},{best.BassBonus},{best.Temp},{best.Stay},{F(tuneM.Accuracy)},{F(testM.Accuracy)},{F(testM.RootAccuracy)},{edges}"));
        }
        var pooled = MajMinMetrics.Sum(heldOut.Select(h => h.M));
        Out($"\n評価用の正解率: **平均 {foldAcc.Average():P1}、標準偏差 {CrossValidation.StandardDeviation(foldAcc) * 100:0.0} pt**（6回の単純平均と標本標準偏差）。時間で重み付けした合計では {pooled.Accuracy:P1}（ルート {pooled.RootAccuracy:P1}）。");
        File.WriteAllText(Path.Combine(outDir, "cv_folds.csv"), foldCsv.ToString(), new UTF8Encoding(true));

        // Same players with one setting: the previous best (chosen on 00–03) and the best for all six (in-sample).
        var globalBest = engine.Best(finalGrid, _ => true);
        engine.Ensure([prev], "前回の最良値");
        Out($"\n### 演奏者ごとの比較（調整しすぎの影響を見る）");
        Out($"全員で選んだ1つの設定: {globalBest}");
        Out("| 演奏者 | 交差検証（評価用） | 前回の最良値 | 全員で選んだ設定 | 前回の最良値での扱い |");
        Out("|---|---|---|---|---|");
        foreach (var p in players)
        {
            var cv = MajMinMetrics.Sum(heldOut.Where(h => h.T.Player == p).Select(h => h.M));
            Out($"| {p} | {cv.Accuracy:P1} | {engine.Sum(prev, t => t.Player == p).Accuracy:P1} | {engine.Sum(globalBest, t => t.Player == p).Accuracy:P1} | {(p is "04" or "05" ? "評価用" : "調整用")} |");
        }
        var prevTune = engine.Sum(prev, t => !t.IsTest);
        var prevTest = engine.Sum(prev, t => t.IsTest);
        var cvTune = MajMinMetrics.Sum(heldOut.Where(h => !h.T.IsTest).Select(h => h.M));
        var cvTest = MajMinMetrics.Sum(heldOut.Where(h => h.T.IsTest).Select(h => h.M));
        var gTune = engine.Sum(globalBest, t => !t.IsTest);
        var gTest = engine.Sum(globalBest, t => t.IsTest);
        Out($"| 00〜03 合計 | {cvTune.Accuracy:P1} | {prevTune.Accuracy:P1} | {gTune.Accuracy:P1} | |");
        Out($"| 04〜05 合計 | {cvTest.Accuracy:P1} | {prevTest.Accuracy:P1} | {gTest.Accuracy:P1} | |");
        Out($"\n差の切り分け: 前回の差 {Pt(prevTune.Accuracy - prevTest.Accuracy)} のうち、00〜03 を評価用に回したときの低下（調整しすぎの分）は {Pt(prevTune.Accuracy - cvTune.Accuracy)}。"
            + $"交差検証でも残る 00〜03 と 04〜05 の差（演奏者の違いの分）は {Pt(cvTune.Accuracy - cvTest.Accuracy)}。");

        Out("\n### 演奏者 × ジャンル（交差検証の評価用の正解率）");
        Out($"| 演奏者 | {string.Join(" | ", styles)} | 全体 |");
        Out($"|---|{string.Concat(styles.Select(_ => "---|"))}---|");
        var pgCsv = new StringBuilder("player,style,takes,accuracy,root_accuracy\n");
        foreach (var p in players.Append("全員"))
        {
            var rows = heldOut.Where(h => p == "全員" || h.T.Player == p).ToList();
            var cells = styles.Select(s => MajMinMetrics.Sum(rows.Where(h => h.T.Style == s).Select(h => h.M))).ToList();
            Out($"| {p} | {string.Join(" | ", cells.Select(c => $"{c.Accuracy:P1}"))} | {MajMinMetrics.Sum(rows.Select(h => h.M)).Accuracy:P1} |");
            foreach (var s in styles)
            {
                var r = rows.Where(h => h.T.Style == s).ToList();
                var m = MajMinMetrics.Sum(r.Select(h => h.M));
                pgCsv.AppendLine($"{p},{s},{r.Count},{F(m.Accuracy)},{F(m.RootAccuracy)}");
            }
        }
        File.WriteAllText(Path.Combine(outDir, "cv_player_genre.csv"), pgCsv.ToString(), new UTF8Encoding(true));

        var gridCsv = new StringBuilder("floor,s,bass_bonus,temp,stay," + string.Join(",", players.Select(p => "acc_" + p)) + ",acc_all\n");
        foreach (var g in finalGrid)
            gridCsv.AppendLine(string.Create(CultureInfo.InvariantCulture, $"{g.Floor},{g.S},{g.BassBonus},{g.Temp},{g.Stay},")
                + string.Join(",", players.Select(p => F(engine.Sum(g, t => t.Player == p).Accuracy))) + "," + F(engine.Sum(g, _ => true).Accuracy));
        File.WriteAllText(Path.Combine(outDir, "grid_all.csv"), gridCsv.ToString(), new UTF8Encoding(true));

        // ---- C. Funk root errors (previous best, annotated beats) ----
        FunkAnalysis(Out, outDir, all, engine, prev, baseOptions, styles);

        // ---- D. root improvements by cross-validation (±1 step around the previous best) ----
        var dGrid = Cartesian(
        [
            new("floor", [0.05, 0.1, 0.15], [], []), new("s", [0.05, 0.1, 0.2], [], []), new("bass_bonus", [0.2, 0.4, 0.6], [], []),
            new("temp", [0.03, 0.05, 0.1], [], []), new("stay", [0.92, 0.97, 0.99], [], []),
        ]);
        Out($"\n## D. ルート推定の改善（交差検証・前回の最良値の前後1段 {dGrid.Count} 通り）");
        Out($"D の新しい値は初期値で固定（bass_min_ratio={baseOptions.BassMinRatio}、低音域 MIDI {baseOptions.BassGateFrom}〜{baseOptions.BassGateTo}、rootless_weight={baseOptions.RootlessWeight}）。");
        var dResults = new List<(string Name, BeatChordOptions O, List<(CvTake T, MajMinMetrics M)> Held, List<GridPoint> Picks)>();
        (List<(CvTake, MajMinMetrics)>, List<GridPoint>) RunVariant(string name, BeatChordOptions o)
        {
            var e = new CvEngine(all, o);
            e.Ensure(dGrid, $"D {name}");
            var held = new List<(CvTake, MajMinMetrics)>();
            var picks = new List<GridPoint>();
            foreach (var fold in folds)
            {
                var best = e.Best(dGrid, t => t.Player != fold.Test);
                picks.Add(best);
                for (int i = 0; i < all.Count; i++) if (all[i].Player == fold.Test) held.Add((all[i], e.Cache[best][i]));
            }
            return (held, picks);
        }
        foreach (var (name, o) in DVariants(baseOptions))
        {
            var (held, picks) = RunVariant(name, o);
            dResults.Add((name, o, held, picks));
        }
        // Combination: the better D1 mode, the better D2 mode, and D3.
        MajMinMetrics Pool(int k) => MajMinMetrics.Sum(dResults[k].Held.Select(h => h.M));
        int d1 = Pool(1).Accuracy >= Pool(2).Accuracy ? 1 : 2, d2 = Pool(3).Accuracy >= Pool(4).Accuracy ? 3 : 4;
        var combo = dResults[d2].O with { BassGate = dResults[d1].O.BassGate, RootlessNinths = true };
        string comboName = $"組み合わせ（{dResults[d1].Name} + {dResults[d2].Name} + D3）";
        {
            var (held, picks) = RunVariant(comboName, combo);
            dResults.Add((comboName, combo, held, picks));
        }
        var none = MajMinMetrics.Sum(dResults[0].Held.Select(h => h.M));
        Out("| 案 | 正解率 | 差 | ルートの正解率 | 差 | " + string.Join(" | ", styles) + " | 採用 |");
        Out("|---|---|---|---|---|" + string.Concat(styles.Select(_ => "---|")) + "---|");
        var dCsv = new StringBuilder("variant,style,accuracy,root_accuracy,delta_accuracy\n");
        foreach (var (name, _, held, _) in dResults)
        {
            var m = MajMinMetrics.Sum(held.Select(h => h.M));
            var genre = styles.Select(s => (S: s, M: MajMinMetrics.Sum(held.Where(h => h.T.Style == s).Select(h => h.M)),
                N: MajMinMetrics.Sum(dResults[0].Held.Where(h => h.T.Style == s).Select(h => h.M)))).ToList();
            bool adopt = name != dResults[0].Name && m.Accuracy - none.Accuracy > MinGain && genre.All(g => g.M.Accuracy - g.N.Accuracy > -0.01);
            Out($"| {name} | {m.Accuracy:P1} | {Pt(m.Accuracy - none.Accuracy)} | {m.RootAccuracy:P1} | {Pt(m.RootAccuracy - none.RootAccuracy)} | "
                + string.Join(" | ", genre.Select(g => $"{g.M.Accuracy:P1}（{Pt(g.M.Accuracy - g.N.Accuracy)}）")) + $" | {(name == dResults[0].Name ? "—" : adopt ? "**採用**" : "不採用")} |");
            dCsv.AppendLine($"{Quote(name)},全体,{F(m.Accuracy)},{F(m.RootAccuracy)},{F(m.Accuracy - none.Accuracy)}");
            foreach (var g in genre) dCsv.AppendLine($"{Quote(name)},{g.S},{F(g.M.Accuracy)},{F(g.M.RootAccuracy)},{F(g.M.Accuracy - g.N.Accuracy)}");
        }
        Out("（採用の条件: 全体の正解率が 0.2 pt を超えて上がり、どのジャンルも 1 pt 以上下がらない。値は6回分の評価用の合計）");
        Out("\n各案で回ごとに選ばれたパラメータ:");
        foreach (var (name, _, _, picks) in dResults)
            Out($"- {name}: " + string.Join(" / ", picks.Select((p, i) => $"{folds[i].Test}: {p}")));
        File.WriteAllText(Path.Combine(outDir, "d_compare.csv"), dCsv.ToString(), new UTF8Encoding(true));

        // ---- E. extra notes split further (previous best, no filters) ----
        Out("\n## E. 余分な音の分類（前回の最良値・フィルタなし・正解の拍、余分な検出音の値の割合）");
        Out("### 12音単位（その音名が弾かれていなければ余分。⑦は定義上0）");
        CauseTablePc(Out, all, styles);
        Out("\n### MIDI 単位（その MIDI 番号が弾かれていなければ余分。⑦ = 弾いた音のオクターブ違い）");
        CauseTableMidi(Out, all, styles);
        var ovCsv = new StringBuilder("level,split,cause,share\n");
        foreach (var (split, sel) in Splits(all, styles))
        {
            var o = Total(all.Where(sel));
            foreach (var c in Enum.GetValues<ExtraCause>())
            {
                ovCsv.AppendLine($"pc,{split},{c},{F(o.CauseShare(c))}");
                ovCsv.AppendLine($"midi,{split},{c},{F(o.MidiCauseShare(c))}");
            }
        }
        File.WriteAllText(Path.Combine(outDir, "overuse.csv"), ovCsv.ToString(), new UTF8Encoding(true));

        Out($"\n（所要時間 {(DateTime.Now - started).TotalMinutes:0.0} 分）");
        File.WriteAllText(Path.Combine(outDir, "report.md"), report.ToString(), new UTF8Encoding(false));
        Console.WriteLine($"\n結果: {outDir}（report.md, cv_folds.csv, cv_player_genre.csv, grid_all.csv, funk_songs.csv, root_beats.csv, d_compare.csv, overuse.csv）");
        return 0;
    }

    /// <summary>"none", D1 (two modes), D2 (two modes) and D3 on top of <paramref name="o"/>.</summary>
    private static List<(string Name, BeatChordOptions O)> DVariants(BeatChordOptions o) =>
    [
        ("なし", o),
        ("D1 比率で判定", o with { BassGate = BassGateMode.Ratio }),
        ("D1 比率と明瞭さで比例", o with { BassGate = BassGateMode.Proportional }),
        ("D2(a) 61状態で HMM", o with { SeventhChords = true, ExtraStates = ExtraStateMode.ViterbiThenMap }),
        ("D2(b) 25クラスに合計して HMM", o with { SeventhChords = true, ExtraStates = ExtraStateMode.SumThenViterbi }),
        ("D3 ルートなし9th", o with { RootlessNinths = true }),
    ];

    private static void FunkAnalysis(Action<string> Out, string outDir, List<CvTake> all, CvEngine engine, GridPoint prev,
        BeatChordOptions baseOptions, List<string> styles)
    {
        Out("\n## C. Funk のルート違いの分析（前回の最良値・正解の拍）");
        var beatCsv = new StringBuilder("file,player,style,beat,start,end,true,pred,lowest_detected,played,root_played,root_lowest_played\n");
        // Per beat: true label (longest overlap), predicted label, lowest detected note, played notes.
        var beats = new List<(CvTake T, string True, string Pred, int Lowest, HashSet<int> Played)>();
        foreach (var t in all)
        {
            var labels = engine.LabelsOf(t, prev);
            var f = t.Features[prev.Floor];
            for (int u = 0; u < f.Count; u++)
            {
                string? truth = LabelAt(t.Chords, f[u].Start, f[u].End);
                if (truth is null) continue;
                beats.Add((t, truth, labels[u], t.LowestDetected[u], t.Played[u]));
                beatCsv.AppendLine(string.Join(",", t.Name, t.Player, Quote(t.Style), u, F(f[u].Start), F(f[u].End), truth, labels[u],
                    t.LowestDetected[u] >= 0 ? PitchClasses.MidiName(t.LowestDetected[u]) : "",
                    string.Join(" ", t.Played[u].Order().Select(PitchClasses.MidiName)),
                    RootStats.IsRootPlayed(truth, t.Played[u]) ? "1" : "0", RootStats.IsRootLowestPlayed(truth, t.Played[u]) ? "1" : "0"));
            }
        }
        File.WriteAllText(Path.Combine(outDir, "root_beats.csv"), beatCsv.ToString(), new UTF8Encoding(true));

        var prevIndex = all.Select((t, i) => (t, i)).ToDictionary(x => x.t.Name, x => x.i);
        var songCsv = new StringBuilder("file,player,test,accuracy,root_error_share,quality_share,missed_share\n");
        Out("### 1. 曲ごとの正解率とルート違いの割合（Funk 全36曲。★ = 最終評価用 04〜05）");
        Out("| 曲 | 正解率 | ルート違い | メジャー↔マイナー | コード→N |");
        Out("|---|---|---|---|---|");
        foreach (var t in all.Where(t => t.Style == "Funk").OrderBy(t => t.Name))
        {
            var m = engine.Cache[prev][prevIndex[t.Name]];
            Out($"| {t.Name}{(t.IsTest ? " ★" : "")} | {m.Accuracy:P1} | {m.Share(m.RootSeconds):P1} | {m.Share(m.QualitySeconds):P1} | {m.Share(m.MissedSeconds):P1} |");
            songCsv.AppendLine($"{t.Name},{t.Player},{(t.IsTest ? 1 : 0)},{F(m.Accuracy)},{F(m.Share(m.RootSeconds))},{F(m.Share(m.QualitySeconds))},{F(m.Share(m.MissedSeconds))}");
        }
        File.WriteAllText(Path.Combine(outDir, "funk_songs.csv"), songCsv.ToString(), new UTF8Encoding(true));
        foreach (var (name, sel) in new (string, Func<CvTake, bool>)[] { ("Funk 全36曲", t => t.Style == "Funk"), ("Funk 最終評価用12曲", t => t.Style == "Funk" && t.IsTest), ("全ジャンル（参考）", _ => true) })
        {
            var m = engine.Sum(prev, sel);
            Out($"- {name}: 正解率 {m.Accuracy:P1}、ルート違い {m.Share(m.RootSeconds):P1}、メジャー↔マイナー {m.Share(m.QualitySeconds):P1}、コード→N {m.Share(m.MissedSeconds):P1}");
        }

        string Hist(IEnumerable<int> values)
        {
            var l = values.ToList();
            var c = new int[12];
            foreach (int v in l) c[v]++;
            return string.Join(" | ", c.Select(x => l.Count > 0 ? $"{(double)x / l.Count:P0}" : "—")) + $" | {l.Count}";
        }
        string head = "| 対象 | " + string.Join(" | ", Enumerable.Range(0, 12).Select(i => i.ToString(CultureInfo.InvariantCulture))) + " | 拍数 |";
        string sep = "|---|" + string.Concat(Enumerable.Repeat("---|", 13));
        bool IsChord(string l) => MajMinLabels.Root(l) >= 0;
        var groups = new (string Name, Func<CvTake, bool> Sel)[] { ("Funk 全36曲", t => t.Style == "Funk"), ("Funk 最終評価用", t => t.Style == "Funk" && t.IsTest), ("Funk 以外", t => t.Style != "Funk") };

        Out("\n### 2. ルート違いの拍の「予測したルート − 正解のルート」（半音、0〜11）");
        Out(head); Out(sep);
        foreach (var (name, sel) in groups)
            Out($"| {name} | " + Hist(beats.Where(b => sel(b.T) && IsChord(b.True) && IsChord(b.Pred) && MajMinLabels.Root(b.Pred) != MajMinLabels.Root(b.True))
                .Select(b => RootStats.Interval(MajMinLabels.Root(b.Pred), MajMinLabels.Root(b.True)))) + " |");
        Out("（7 = 予測が正解の5度上、5 = 4度上、4 / 3 = 長3度 / 短3度上、9 / 8 = 6度上（相対調など））");

        Out("\n### 3. 検出した最低音 − 正解のルート（半音、0〜11。正解がコードの拍すべて / うちルート違いの拍）");
        Out(head); Out(sep);
        foreach (var (name, sel) in groups)
        {
            Out($"| {name}・全部 | " + Hist(beats.Where(b => sel(b.T) && IsChord(b.True) && b.Lowest >= 0).Select(b => RootStats.Interval(b.Lowest, MajMinLabels.Root(b.True)))) + " |");
            Out($"| {name}・ルート違い | " + Hist(beats.Where(b => sel(b.T) && IsChord(b.True) && IsChord(b.Pred) && b.Lowest >= 0 && MajMinLabels.Root(b.Pred) != MajMinLabels.Root(b.True))
                .Select(b => RootStats.Interval(b.Lowest, MajMinLabels.Root(b.True)))) + " |");
        }

        Out("\n### 4. ルートの演奏率（note_midi で、正解のルートの音名が弾かれている拍の割合）");
        Out("| ジャンル | 拍数 | ルートを弾いている | ルートが一番低い音 | 何も弾いていない拍 |");
        Out("|---|---|---|---|---|");
        foreach (var (name, sel) in styles.Select(s => (s, (Func<CvTake, bool>)(t => t.Style == s))).Append(("Funk 最終評価用", t => t.Style == "Funk" && t.IsTest)).Append(("全体", _ => true)))
        {
            var b = beats.Where(x => sel(x.T) && IsChord(x.True)).ToList();
            double Rate(Func<(CvTake T, string True, string Pred, int Lowest, HashSet<int> Played), bool> f) => b.Count > 0 ? (double)b.Count(f) / b.Count : double.NaN;
            Out($"| {name} | {b.Count} | {Rate(x => RootStats.IsRootPlayed(x.True, x.Played)):P1} | {Rate(x => RootStats.IsRootLowestPlayed(x.True, x.Played)):P1} | {Rate(x => x.Played.Count == 0):P1} |");
        }

        Out("\n### 5. bass_bonus を変えたときのジャンル別の正解率（全員、ほかは前回の最良値）");
        double[] bonuses = [0.0, 0.2, 0.4];
        var points = bonuses.Select(b => prev with { BassBonus = b }).ToList();
        engine.Ensure(points, "C bass_bonus");
        Out("| ジャンル | " + string.Join(" | ", bonuses.Select(b => $"bass_bonus={b.ToString(CultureInfo.InvariantCulture)}")) + " |");
        Out("|---|" + string.Concat(bonuses.Select(_ => "---|")));
        foreach (var s in styles.Append("全体"))
            Out($"| {s} | " + string.Join(" | ", points.Select(p => engine.Sum(p, t => s == "全体" || t.Style == s)).Select(m => $"{m.Accuracy:P1}（ルート {m.RootAccuracy:P1}）")) + " |");
    }

    private static IEnumerable<(string Split, Func<CvTake, bool> Sel)> Splits(List<CvTake> all, List<string> styles) =>
        new (string, Func<CvTake, bool>)[] { ("調整用 00〜03", t => !t.IsTest), ("最終評価用 04〜05", t => t.IsTest) }
            .Concat(styles.Select(s => (s, (Func<CvTake, bool>)(t => t.Style == s))));

    private static OveruseMetrics Total(IEnumerable<CvTake> takes)
    {
        var o = new OveruseMetrics();
        foreach (var t in takes) o.Add(t.Overuse);
        return o;
    }

    private static void CauseTablePc(Action<string> Out, List<CvTake> all, List<string> styles)
    {
        Out("| 対象 | ① ブラッシング | ② 倍音 | ③ 残り音 | ⑤ ±1半音 | ⑥ 開放弦 | ④ それ以外 | 余分エネルギー比 | 適合率 | 再現率 |");
        Out("|---|---|---|---|---|---|---|---|---|---|");
        foreach (var (split, sel) in Splits(all, styles))
        {
            var o = Total(all.Where(sel));
            Out($"| {split} | {o.CauseShare(ExtraCause.Brushing):P1} | {o.CauseShare(ExtraCause.Overtone):P1} | {o.CauseShare(ExtraCause.Ringing):P1} | {o.CauseShare(ExtraCause.Neighbor):P1} | {o.CauseShare(ExtraCause.OpenString):P1} | {o.CauseShare(ExtraCause.Other):P1} | {o.ExtraRatio:P1} | {o.Precision:P1} | {o.Recall:P1} |");
        }
    }

    private static void CauseTableMidi(Action<string> Out, List<CvTake> all, List<string> styles)
    {
        Out("| 対象 | ① ブラッシング | ② 倍音 | ③ 残り音 | ⑤ ±1半音 | ⑥ 開放弦 | ⑦ オクターブ違い | ④ それ以外 |");
        Out("|---|---|---|---|---|---|---|---|");
        foreach (var (split, sel) in Splits(all, styles))
        {
            var o = Total(all.Where(sel));
            Out($"| {split} | {o.MidiCauseShare(ExtraCause.Brushing):P1} | {o.MidiCauseShare(ExtraCause.Overtone):P1} | {o.MidiCauseShare(ExtraCause.Ringing):P1} | {o.MidiCauseShare(ExtraCause.Neighbor):P1} | {o.MidiCauseShare(ExtraCause.OpenString):P1} | {o.MidiCauseShare(ExtraCause.Octave):P1} | {o.MidiCauseShare(ExtraCause.Other):P1} |");
        }
    }
}
