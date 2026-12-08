using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Chords;
using ChordDetection.Core.Evaluation;
using ChordDetection.Core.Models;
using ChordDetection.Infrastructure.BasicPitch;

/// <summary>
/// Before the app's 拍ごと profile changes: does a stay probability decided per take (<see cref="StayMode"/>) keep GuitarSet
/// as good as the fixed 0.97, and does the triad + slash display change the scores? Recommended values, annotated beats,
/// leave-one-player-out cross-validation; players 04–05 also with estimated beats (as the app runs).
/// </summary>
public static partial class GuitarSetEval
{
    /// <summary>The values chosen by the cross-validation (eval_results/root_cv): floor, s, bass_bonus, temp; stay 0.97.</summary>
    private static readonly GridPoint Recommended = new(0.1, 0.1, 0.6, 0.05, 0.97);

    private static int RunStayCheck(Settings settings, List<Take> takes, Func<NoteActivations, double, float[], ChordAnalysis> oldPipeline)
    {
        string outDir = settings.StayCheckOut!;
        for (int k = 2; File.Exists(Path.Combine(outDir, "report.md")); k++) outDir = settings.StayCheckOut! + "_" + k;
        Directory.CreateDirectory(outDir);
        string cacheDir = Path.Combine(settings.Root, "cache");
        using (var model = new BasicPitchModel()) EnsureCache(takes, model, cacheDir);
        var strokes = DetectionProfiles.StrokeQuality(settings.Sensitivity);
        var baseOptions = Recommended.Apply(DetectionProfiles.BeatsLegacy(settings.Sensitivity) with { Stay = StayMode.Fixed });
        var report = new StringBuilder();
        void Out(string line = "") { Console.WriteLine(line); report.AppendLine(line); }
        var started = DateTime.Now;

        // Candidates: (family, label, options). The family's parameter is chosen inside each fold.
        var candidates = new List<(string Family, string Label, BeatChordOptions O)> { ("固定 0.97", "stay=0.97", baseOptions) };
        foreach (double s in new[] { 0.6, 0.75, 0.85, 0.92, 0.99 })
            candidates.Add(("固定（回ごとに選ぶ）", $"stay={s.ToString(CultureInfo.InvariantCulture)}", baseOptions with { SelfTransition = s }));
        candidates.Add(("固定（回ごとに選ぶ）", "stay=0.97", baseOptions));
        foreach (double g in new[] { 0.1, 0.25, 0.5, 0.75, 1.0, 1.5 })
            candidates.Add(("FromChanges", $"gain={g.ToString(CultureInfo.InvariantCulture)}", baseOptions with { Stay = StayMode.FromChanges, StayGain = g }));
        foreach (bool high in new[] { false, true })
            foreach (double p in new[] { 4.0, 8, 16, 32, 64, 128, 256 })
                candidates.Add((high ? "Estimated（0.97 から）" : "Estimated（0.5 から）", $"prior={p.ToString(CultureInfo.InvariantCulture)}",
                    baseOptions with { Stay = StayMode.Estimated, StayPriorBeats = p, StayStartHigh = high }));

        var verify = new ConcurrentBag<string>();
        var checks = candidates.Select(c => ($"{c.Family} {c.Label}", c.O)).DistinctBy(c => c.Item1).ToList();
        var all = PrepareCvTakes(takes, cacheDir, baseOptions, baseOptions, strokes, checks, verify);
        var players = all.Select(t => t.Player).Distinct().Order().ToList();
        var styles = all.Select(t => t.Style).Distinct().Order().ToList();
        var folds = CrossValidation.LeaveOnePlayerOut(players);

        Out("# stay の自動決定と、三和音＋分数コードの表示の確認（GuitarSet）");
        Out($"全 {all.Count} 曲、正解の拍、感度 {settings.Sensitivity}。土台: 推奨値 {Recommended}（交差検証で選んだもの）。");
        Out(verify.IsEmpty ? "検算: 各演奏者の最初の曲で、探索用の近道とパイプライン本体の結果が全候補で一致した。"
            : "**検算で不一致あり**: " + string.Join("; ", verify.Order()));

        // Per-take scores of every candidate (the five parameters fixed at the recommended values).
        var scores = new MajMinMetrics[candidates.Count][];
        for (int c = 0; c < candidates.Count; c++)
        {
            var e = new CvEngine(all, candidates[c].O);
            var point = new GridPoint(candidates[c].O.Floor, candidates[c].O.HarmonicDecay, candidates[c].O.BassRootBonus, candidates[c].O.Temperature, candidates[c].O.SelfTransition);
            e.Ensure([point], $"{candidates[c].Family} {candidates[c].Label}");
            scores[c] = e.Cache[point];
        }
        MajMinMetrics Sum(int c, Func<CvTake, bool> use) => MajMinMetrics.Sum(Enumerable.Range(0, all.Count).Where(i => use(all[i])).Select(i => scores[c][i]));

        // Each family by cross-validation: the parameter with the best tuning accuracy, measured on the held-out player.
        var families = candidates.Select(c => c.Family).Distinct().ToList();
        var held = new Dictionary<string, List<(CvTake T, MajMinMetrics M)>>();
        var picks = new Dictionary<string, List<string>>();
        foreach (var family in families)
        {
            var idx = Enumerable.Range(0, candidates.Count).Where(c => candidates[c].Family == family).ToList();
            held[family] = [];
            picks[family] = [];
            foreach (var fold in folds)
            {
                int best = idx.OrderByDescending(c => Sum(c, t => t.Player != fold.Test).Accuracy)
                    .ThenBy(c => Sum(c, t => t.Player != fold.Test).ChangesPerMinute).First();
                picks[family].Add($"{fold.Test}: {candidates[best].Label}");
                for (int i = 0; i < all.Count; i++) if (all[i].Player == fold.Test) held[family].Add((all[i], scores[best][i]));
            }
        }

        var reference = held["固定 0.97"];
        var refAll = MajMinMetrics.Sum(reference.Select(h => h.M));
        Out("\n## 1. stay の決め方の比較（交差検証の評価用の合計、正解の拍）");
        Out("| 決め方 | 正解率 | 差 | ルートの正解率 | 切り替え/分 | " + string.Join(" | ", styles) + " | 判定 |");
        Out("|---|---|---|---|---|" + string.Concat(styles.Select(_ => "---|")) + "---|");
        var passed = new List<(string Family, double Accuracy)>();
        var csv = new StringBuilder("family,style,accuracy,root_accuracy,changes_per_min,delta\n");
        foreach (var family in families)
        {
            var m = MajMinMetrics.Sum(held[family].Select(h => h.M));
            var genre = styles.Select(s => (S: s, M: MajMinMetrics.Sum(held[family].Where(h => h.T.Style == s).Select(h => h.M)),
                R: MajMinMetrics.Sum(reference.Where(h => h.T.Style == s).Select(h => h.M)))).ToList();
            bool isReference = family == "固定 0.97";
            bool ok = m.Accuracy - refAll.Accuracy > -MinGain && genre.All(g => g.M.Accuracy - g.R.Accuracy > -0.01);
            if (ok && !family.StartsWith("固定")) passed.Add((family, m.Accuracy));
            Out($"| {family} | {m.Accuracy:P1} | {Pt(m.Accuracy - refAll.Accuracy)} | {m.RootAccuracy:P1} | {m.ChangesPerMinute:0.0} | "
                + string.Join(" | ", genre.Select(g => $"{g.M.Accuracy:P1}（{Pt(g.M.Accuracy - g.R.Accuracy)}）"))
                + $" | {(isReference ? "基準" : family.StartsWith("固定") ? "参考" : ok ? "**合格**" : "不合格")} |");
            csv.AppendLine($"{Quote(family)},全体,{F(m.Accuracy)},{F(m.RootAccuracy)},{F(m.ChangesPerMinute)},{F(m.Accuracy - refAll.Accuracy)}");
            foreach (var g in genre) csv.AppendLine($"{Quote(family)},{g.S},{F(g.M.Accuracy)},{F(g.M.RootAccuracy)},{F(g.M.ChangesPerMinute)},{F(g.M.Accuracy - g.R.Accuracy)}");
        }
        Out($"（正解ラベルの切り替え: {refAll.ReferenceChangesPerMinute:0.0}/分。合格の条件: 固定 0.97 より全体が 0.2 pt を超えて下がらず、どのジャンルも 1 pt 以上下がらない）");
        Out("\n回ごとに選ばれた値:");
        foreach (var family in families.Where(f => f != "固定 0.97")) Out($"- {family}: {string.Join(" / ", picks[family])}");
        File.WriteAllText(Path.Combine(outDir, "stay_compare.csv"), csv.ToString(), new UTF8Encoding(true));

        Out("\n### 候補ごとの正解率（参考: 6人全員の合計、選定なし）");
        Out("| 決め方 | 値 | 正解率 | 差 | 切り替え/分 | " + string.Join(" | ", styles) + " |");
        Out("|---|---|---|---|---|" + string.Concat(styles.Select(_ => "---|")));
        var fixedAll = Sum(0, _ => true);
        for (int c = 0; c < candidates.Count; c++)
        {
            if (candidates[c].Family == "固定（回ごとに選ぶ）" && candidates[c].Label == "stay=0.97") continue;
            var m = Sum(c, _ => true);
            Out($"| {candidates[c].Family} | {candidates[c].Label} | {m.Accuracy:P1} | {Pt(m.Accuracy - fixedAll.Accuracy)} | {m.ChangesPerMinute:0.0} | "
                + string.Join(" | ", styles.Select(st => $"{Sum(c, t => t.Style == st).Accuracy:P1}")) + " |");
        }

        // The chosen way: the passing family with the higher accuracy, its parameter chosen on all six players.
        string? chosenFamily = passed.OrderByDescending(p => p.Accuracy).Select(p => p.Family).FirstOrDefault();
        BeatChordOptions? chosen = null;
        if (chosenFamily is not null)
        {
            int c = Enumerable.Range(0, candidates.Count).Where(c => candidates[c].Family == chosenFamily)
                .OrderByDescending(c => Sum(c, _ => true).Accuracy).First();
            chosen = candidates[c].O;
            Out($"\n**採用する決め方: {chosenFamily}（{candidates[c].Label}、6人全員で選んだ値）**");
        }
        else Out("\n**合格した決め方なし**: stay の自動決定はオプションとして残し、アプリの設定は変えない。");

        // ---- 2. the stay each take gets ----
        Out("\n## 2. 曲ごとに決まった stay（正解の拍）");
        Out("| 決め方 | ジャンル | 最小 | 25% | 中央値 | 75% | 最大 |");
        Out("|---|---|---|---|---|---|---|");
        foreach (var family in families.Where(f => !f.StartsWith("固定")))
        {
            int c = Enumerable.Range(0, candidates.Count).Where(c => candidates[c].Family == family).OrderByDescending(c => Sum(c, _ => true).Accuracy).First();
            var o = candidates[c].O;
            var scorer = new BeatChordScorer(o);
            var stays = all.Select(t =>
            {
                var f = t.Features[o.Floor];
                return (t.Style, Stay: BeatChordPipeline.StayOf(scorer, f, f.Select(scorer.Probabilities).ToList(), o));
            }).ToList();
            foreach (var s in styles.Append("全体"))
            {
                var v = stays.Where(x => s == "全体" || x.Style == s).Select(x => x.Stay).Order().ToList();
                double Q(double q) => v[(int)Math.Round(q * (v.Count - 1))];
                Out($"| {family}（{candidates[c].Label}） | {s} | {Q(0):0.00} | {Q(0.25):0.00} | {Q(0.5):0.00} | {Q(0.75):0.00} | {Q(1):0.00} |");
            }
        }

        // ---- 3. players 04–05 as the app runs: estimated beats; and the display styles ----
        Out("\n## 3. 演奏者 04〜05（アプリと同じく推定した拍）と、表示の違い");
        var test = takes.Where(t => t.Player is "04" or "05").ToList();
        var rows = new ConcurrentDictionary<string, ConcurrentBag<MajMinMetrics>>();
        var simplifier = new ChordSimplifier();
        var alsoShown = new HashSet<string>(StringComparer.Ordinal) { "7", "M7", "m7", "m7b5", "6", "add9", "sus4", "7sus4", "aug", "dim" };
        void Add(string key, IReadOnlyList<MajMinSpan> reference, IEnumerable<(double, double, string)> labels, double duration) =>
            rows.GetOrAdd(key, _ => []).Add(MajMinEvaluator.Measure(reference, labels.ToList(), duration));
        IEnumerable<(double, double, string)> Shown(ChordAnalysis a, bool triad) =>
            (triad ? simplifier.SimplifyTimeline(a.Chords, DisplayLevel.Basic, triadWithBass: true)
                   : simplifier.SimplifyTimeline(a.Chords, DisplayLevel.Basic, alsoShown: alsoShown))
            .Select(c => (c.StartSeconds, c.EndSeconds, MajMinLabels.FromChord(c.Chord)));
        IEnumerable<(double, double, string)> Raw(ChordAnalysis a) => a.Chords.Select(c => (c.StartSeconds, c.EndSeconds, MajMinLabels.FromChord(c.Chord)));
        Parallel.ForEach(test, t =>
        {
            var l = LoadOne(t, cacheDir);
            var settingsToRun = new List<(string, BeatChordOptions)> { ("拍ごと・固定 0.97", baseOptions) };
            if (chosen is not null) settingsToRun.Add(($"拍ごと・{chosenFamily}", chosen));
            foreach (var (name, o) in settingsToRun)
            {
                var a = new BeatChordPipeline(o, null, strokes).Analyze(l.Activations, [], l.Mono, l.Duration);
                Add($"{name}|解析結果", t.Track.Chords, Raw(a), l.Duration);
                Add($"{name}|標準の表示", t.Track.Chords, Shown(a, false), l.Duration);
                Add($"{name}|三和音と分数コード", t.Track.Chords, Shown(a, true), l.Duration);
            }
            var old = oldPipeline(l.Activations, l.Duration, l.Mono);
            Add("ストロークごと|解析結果", t.Track.Chords, Raw(old), l.Duration);
            Add("ストロークごと|標準の表示", t.Track.Chords, Shown(old, false), l.Duration);
            Add("ストロークごと|三和音と分数コード", t.Track.Chords, Shown(old, true), l.Duration);
        });
        Out("| 判定方式 | 解析結果 | 標準の表示 | 三和音と分数コード | 切り替え/分（解析結果） |");
        Out("|---|---|---|---|---|");
        foreach (var name in rows.Keys.Select(k => k.Split('|')[0]).Distinct().OrderBy(k => k, StringComparer.Ordinal))
        {
            MajMinMetrics M(string kind) => MajMinMetrics.Sum(rows[$"{name}|{kind}"]);
            Out($"| {name} | {M("解析結果").Accuracy:P1} | {M("標準の表示").Accuracy:P1} | {M("三和音と分数コード").Accuracy:P1} | {M("解析結果").ChangesPerMinute:0.0} |");
        }
        Out("（メジャー／マイナーの正解率。表示は名前の付け方だけを変え、隣どうしで同じ名前になった区間をまとめる）");

        Out($"\n（所要時間 {(DateTime.Now - started).TotalMinutes:0.0} 分）");
        File.WriteAllText(Path.Combine(outDir, "report.md"), report.ToString(), new UTF8Encoding(false));
        Console.WriteLine($"\n結果: {outDir}（report.md, stay_compare.csv）");
        return 0;
    }
}
