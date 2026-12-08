using System.Globalization;
using System.Text;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Evaluation;
using ChordDetection.Evaluation.Suite;

/// <summary>
/// The change-speed presets (ゆっくり / ふつう / 速い, <see cref="ChangeSpeeds"/>) and the beat regularisation, on the recommended
/// values. Each preset has its own pass rule (they are only used when the user picks them). code.wav is judged with the draft
/// labels until code.chords.csv exists. Results in eval_results/fast_change/presets_NNN.
///   --speed-presets [--limit N]
/// </summary>
public static partial class GuitarSetEval
{
    public static int RunSpeedPresets(string[] args, DetectionSensitivity sensitivity)
    {
        string? Arg(string name) => ArgOf(args, name);
        int limit = int.TryParse(Arg("--limit"), out int lim) ? lim : 0;
        var inv = CultureInfo.InvariantCulture;
        string outDir = NextDir(FastOut, "presets");
        var log = new StringBuilder();
        void Out(string s = "") { Console.WriteLine(s); log.AppendLine(s); }

        var config = SuiteConfig.Load(DefaultSuiteConfig);
        var th = config.Thresholds;
        var metrics = config.Metrics;
        var strokes = DetectionProfiles.StrokeQuality(sensitivity);
        var baseO = SuiteBase(sensitivity);
        var regO = baseO with { BeatRegularize = true };
        const string B = "基点（推奨値）", Slow = "ゆっくり", Normal = "ふつう", Fast = "速い";
        // The presets as the app runs them: the weak key prior on, then κ per speed.
        var keyO = baseO with { UseKeyPrior = true, KeyPriorLambda = ChangeSpeeds.KeyPriorLambda };
        var settings = new Dictionary<string, BeatChordOptions>
        {
            [B] = baseO,
            [Slow] = ChangeSpeeds.Apply(keyO, ChangeSpeed.Slow),
            [Normal] = ChangeSpeeds.Apply(keyO, ChangeSpeed.Normal),
            [Fast] = ChangeSpeeds.Apply(keyO, ChangeSpeed.Fast),
        };

        // ---------- data ----------
        var gs = GuitarSetSuiteTakes(config, limit, out var gsTakes);
        string spDir = EnsureSpliced(config, gsTakes, s => Console.WriteLine(s));
        var sp = new Dictionary<string, List<SuiteTake>>();
        foreach (var name in new[] { "spliced-beat1-test", "spliced-beat2-test" })
            sp[name] = SplicedSuiteTakes(spDir, config.Datasets.First(d => d.Name == name), limit > 0 ? limit * 2 : 0);
        var ownEntry = config.Datasets.First(d => d.Kind == "own");
        string ownDir = ownEntry.Path ?? "datasets/own";
        var code = OwnSuiteTakes(ownEntry, []).First(t => t.Name == "code");
        bool draftLabels = !File.Exists(Path.Combine(ownDir, "code.chords.csv"));
        if (draftLabels) code = code with { Reference = SuiteLabels.Read(File.ReadLines(Path.Combine(ownDir, "code.chords.draft.csv"))).Spans, HasLabels = true };
        EnsureSuiteCache(gs.Concat(sp.Values.SelectMany(x => x)).Append(code));

        Out("# 切り替えの速さ（ゆっくり／ふつう／速い）と拍の補正");
        Out(string.Create(inv, $"土台: 推奨値 {Recommended}。速い κ={ChangeSpeeds.Kappa(ChangeSpeed.Fast)}、ふつう κ={ChangeSpeeds.Kappa(ChangeSpeed.Normal)}、ゆっくり κ={ChangeSpeeds.Kappa(ChangeSpeed.Slow)}、どれも弱い調の情報 λ={ChangeSpeeds.KeyPriorLambda}（温度は 0.05 のまま、stay を κ から計算）。"));
        Out($"データ: GuitarSet {gs.Count} 曲（hex）、{string.Join("、", sp.Select(x => $"{x.Key} {x.Value.Count} 曲"))}、code.wav（正解: {(draftLabels ? "**下書き**" : "確定")}）");
        Out();

        // ---------- the kept scores give the same result as a full run (what the app's Redecode relies on) ----------
        int checkedTakes = 0, mismatches = 0;
        var basePipe = new BeatChordPipeline(baseO, null, strokes);
        foreach (var t in gs.GroupBy(t => t.Player).Select(g => g.First()).Append(code))
        {
            var l = LoadSuite(t);
            var ctx = basePipe.Prepare(l.Activations, l.Mono, l.Duration);
            var scores = basePipe.Score(ctx, l.Activations, [], l.Mono, l.Duration);
            foreach (var (k, o) in settings)
            {
                var full = new BeatChordPipeline(o, null, strokes).Decide(ctx, l.Activations, [], l.Mono, l.Duration);
                var fast = basePipe.Decode(scores, o);
                if (FirstMismatch(full.Chords, fast.Chords, withConfidence: true) is not null) { mismatches++; Out($"- **不一致**: {t.Name} {k}"); }
            }
            checkedTakes++;
        }
        Out($"- 保存したスコアから Viterbi だけ再実行した結果と、最初から計算した結果の比較: {checkedTakes} 曲 × {settings.Count} 設定、不一致 {mismatches}");
        Out();

        // ---------- evaluate ----------
        var rGs = EvaluateSuite(gs, settings, "true", baseO, strokes, metrics, "GuitarSet 正解の拍");
        var rGsEst = EvaluateSuite(gs, settings, "est", baseO, strokes, metrics, "GuitarSet 推定した拍");
        var rGsReg = EvaluateSuite(gs, settings, "est", regO, strokes, metrics, "GuitarSet 推定した拍＋補正");
        var rSp = sp.ToDictionary(x => x.Key, x => EvaluateSuite(x.Value, settings, "est", baseO, strokes, metrics, x.Key));
        var rSpReg = sp.ToDictionary(x => x.Key, x => EvaluateSuite(x.Value, settings, "est", regO, strokes, metrics, x.Key + "＋補正"));
        var rCode = EvaluateSuite([code], settings, "est", baseO, strokes, metrics, "code.wav");
        var rCodeReg = EvaluateSuite([code], settings, "est", regO, strokes, metrics, "code.wav＋補正");
        var extra = ExtraShares(gs, gsTakes, baseO, strokes);
        double cut = extra.Values.Order().ElementAt((int)Math.Floor(extra.Count * 0.75));
        var heavy = Enumerable.Range(0, gs.Count).Where(i => extra[gs[i].Name] >= cut).ToList();

        var all = Enumerable.Range(0, gs.Count).ToList();
        string[] genres = [.. gs.Select(t => t.Group).Distinct().Order()];
        double Acc(SuiteResult[] r, IEnumerable<int> idx) => SuiteScore.Sum(idx.Select(i => r[i].Score)).Accuracy;
        List<double> Diffs(SuiteResult[] c, SuiteResult[] b, IEnumerable<int> idx) =>
            [.. idx.Where(i => b[i].Score.ScoredSeconds > 0).Select(i => c[i].Score.Accuracy - b[i].Score.Accuracy)];
        (double Mean, double Low, double High, Dictionary<string, double> Genre) GsDiff(SuiteResult[] c, SuiteResult[] b)
        {
            var ci = Verdict.BootstrapMeanInterval(Diffs(c, b, all), th.BootstrapResamples, th.BootstrapSeed, th.BootstrapLevel);
            return (Acc(c, all) - Acc(b, all), ci.Low, ci.High,
                genres.ToDictionary(g => g, g => { var gi = all.Where(i => gs[i].Group == g).ToList(); return Acc(c, gi) - Acc(b, gi); }));
        }
        string GsText((double Mean, double Low, double High, Dictionary<string, double> Genre) d) =>
            $"全体 {D(d.Mean)} pt（区間 [{D(d.Low)}, {D(d.High)}]）、" + string.Join("、", d.Genre.Select(g => $"{g.Key} {D(g.Value)}"));
        (Judgement J, double Mean) Target(string n, string k, Dictionary<string, Dictionary<string, SuiteResult[]>> r)
        {
            var diffs = Diffs(r[n][k], r[n][B], Enumerable.Range(0, sp[n].Count));
            return (Verdict.SplicedTarget(diffs, th), diffs.DefaultIfEmpty(0).Average());
        }
        double Ratio(SuiteResult[] r, IEnumerable<int> idx) => SuiteScore.Sum(idx.Select(i => r[i].Score)).ChangeRatio;

        // ---------- judgements per preset ----------
        Out("## 設定ごとの判定");
        double baseRatio = Ratio(rGs[B], all);
        foreach (var k in new[] { Fast, Normal, Slow })
        {
            var d = GsDiff(rGs[k], rGs[B]);
            var fails = new List<string>();
            var lines = new List<string> { $"- GuitarSet（正解の拍）: {GsText(d)}、切り替え比 {R(baseRatio)} → {R(Ratio(rGs[k], all))}" };
            var t1 = Target("spliced-beat1-test", k, rSp); var t2 = Target("spliced-beat2-test", k, rSp);
            lines.Add($"- 1拍ごと 最終評価用: {t1.J.Reason}");
            lines.Add($"- 2拍ごと 最終評価用: {t2.J.Reason}");
            int fB = heavy.Sum(i => rGs[B][i].Score.Flickers), fC = heavy.Sum(i => rGs[k][i].Score.Flickers);
            lines.Add($"- ブラッシングの多い {heavy.Count} 曲の1拍ちらつき: {fB} → {fC} 回");
            string rule;
            switch (k)
            {
                case Fast:
                    rule = "1拍ごと・2拍ごとの最終評価用で +1.0pt 以上（区間の下限 > 0）。GuitarSet は参考（全体 −1.0pt 以内なら可）";
                    if (t1.J.Outcome != Outcome.Pass) fails.Add("1拍ごと: " + t1.J.Reason);
                    if (t2.J.Outcome != Outcome.Pass) fails.Add("2拍ごと: " + t2.J.Reason);
                    if (d.Mean < -0.010 - 1e-12) fails.Add($"GuitarSet 全体 {D(d.Mean)} < −1.0");
                    break;
                case Normal:
                    rule = "守り: GuitarSet 平均 ≥ −0.5pt・区間の下限 ≥ −1.0pt・各ジャンル ≥ −1.0pt、ブラッシングの多い曲のちらつき ≤ 基点×1.2。目的: 1拍ごと・2拍ごとで +1.0pt 以上（区間の下限 > 0）";
                    if (d.Mean < -0.005 - 1e-12) fails.Add($"GuitarSet 全体 {D(d.Mean)} < −0.5");
                    if (d.Low < -0.010 - 1e-12) fails.Add($"GuitarSet 区間の下限 {D(d.Low)} < −1.0");
                    foreach (var (g, v) in d.Genre) if (v < -0.010 - 1e-12) fails.Add($"{g} {D(v)} < −1.0");
                    if (fC > fB * 1.2 + 1e-9) fails.Add($"ちらつき {fB} → {fC}（基点×1.2 を超えた）");
                    if (t1.J.Outcome != Outcome.Pass) fails.Add("1拍ごと: " + t1.J.Reason);
                    if (t2.J.Outcome != Outcome.Pass) fails.Add("2拍ごと: " + t2.J.Reason);
                    break;
                default:
                    rule = $"GuitarSet で全体 −0.5pt 以内、切り替え比が {R(baseRatio)} より 1 に近づく";
                    if (d.Mean < -0.005 - 1e-12) fails.Add($"GuitarSet 全体 {D(d.Mean)} < −0.5");
                    double r = Ratio(rGs[k], all);
                    if (!(Math.Abs(r - 1) < Math.Abs(baseRatio - 1))) fails.Add($"切り替え比 {R(r)} が {R(baseRatio)} より 1 に近づいていない");
                    break;
            }
            Out($"### {k}：{(fails.Count == 0 ? "合格" : "不合格")}");
            Out($"- 条件: {rule}");
            foreach (var x in lines) Out(x);
            if (fails.Count > 0) Out($"- 理由: {string.Join("、", fails)}");
            Out();
        }

        // ---------- per genre ----------
        Out("## GuitarSet ジャンル別（全180曲・正解の拍）");
        Out("| ジャンル | 設定 | 正解率 | ルート正解率 | 切り替え比 | 1拍ちらつき/分 |");
        Out("|---|---|---|---|---|---|");
        foreach (var g in genres.Append("全体"))
        {
            var gi = g == "全体" ? all : all.Where(i => gs[i].Group == g).ToList();
            foreach (var k in settings.Keys)
            {
                var s = SuiteScore.Sum(gi.Select(i => rGs[k][i].Score));
                Out($"| {g} | {k} | {P(s.Accuracy)} | {P(s.RootAccuracy)} | {R(s.ChangeRatio)} | {s.FlickersPerMinute:0.0} |");
            }
        }
        Out();
        Out("## 再構成セット（最終評価用・推定した拍）");
        Out("| データ | 設定 | 正解率 | 切り替え比 | 1拍ちらつき/分 |");
        Out("|---|---|---|---|---|");
        foreach (var (n, takes) in sp)
            foreach (var k in settings.Keys)
            {
                var s = SuiteScore.Sum(rSp[n][k].Select(r => r.Score));
                Out($"| {n} | {k} | {P(s.Accuracy)} | {R(s.ChangeRatio)} | {s.FlickersPerMinute:0.0} |");
            }
        Out();

        // ---------- beat regularisation ----------
        Out("## 拍の補正（BeatRegularize、しきい値 拍の長さの20%）");
        int replaced = 0;
        var pipeReg = new BeatChordPipeline(regO, null, strokes);
        foreach (var t in gs)
        {
            var l = LoadSuite(t);
            var a = basePipe.Prepare(l.Activations, l.Mono, l.Duration).Beats;
            var b2 = pipeReg.Prepare(l.Activations, l.Mono, l.Duration).Beats;
            if (!a.Beats.SequenceEqual(b2.Beats)) replaced++;
        }
        Out($"- GuitarSet で等間隔に置き換わった曲: {replaced} / {gs.Count}");
        Out("| 設定 | GuitarSet 推定した拍: 補正なし → あり | 差（全体・ジャンル別） | 1拍ごと: なし → あり | 2拍ごと: なし → あり | 判定（GuitarSet 全体 −0.5pt 以内） |");
        Out("|---|---|---|---|---|---|");
        foreach (var k in settings.Keys)
        {
            var d = GsDiff(rGsReg[k], rGsEst[k]);
            string Sp(string n) => $"{P(SuiteScore.Sum(rSp[n][k].Select(r => r.Score)).Accuracy)} → {P(SuiteScore.Sum(rSpReg[n][k].Select(r => r.Score)).Accuracy)}";
            Out($"| {k} | {P(Acc(rGsEst[k], all))} → {P(Acc(rGsReg[k], all))} | {GsText(d)} | {Sp("spliced-beat1-test")} | {Sp("spliced-beat2-test")} | {(d.Mean >= -0.005 - 1e-12 ? "通る" : "超えた")} |");
        }
        Out();

        // ---------- code.wav ----------
        Out("## code.wav（推定した拍、参考）");
        Out($"Moises（参考表示のみ）: {string.Join(" ", Moises)}");
        Out($"下書きの正解: {string.Join(" ", code.Reference.Where(r => !r.Unknown && r.MajMin != "N").Select(r => r.Name))}");
        Out();
        Out("| 設定 | 拍の補正 | 時間正解率（分数無視・別解あり） | 切り替え 回/分 | Moises との編集距離 | 11.16〜11.81秒の拍 | 出力 |");
        Out("|---|---|---|---|---|---|---|");
        double codeLen = code.Reference.Max(x => x.End);
        foreach (var (reg, res) in new[] { ("なし", rCode), ("あり", rCodeReg) })
            foreach (var k in settings.Keys)
            {
                var r = res[k][0];
                var seq = r.Names.Where(x => x.Name != "N").Select(x => x.Name).ToList();
                int dist = EditDistance(seq.Select(StripSlash).ToList(), Moises.Select(StripSlash).ToList());
                string at = r.Names.FirstOrDefault(x => x.Start <= 11.48 && 11.48 < x.End).Name ?? "—";
                double perMin = Math.Max(0, r.Names.Count - 1) / (codeLen / 60);
                Out($"| {k} | {reg} | {P(r.Score.Accuracy)} | {perMin:0.0} | {dist} | {at} | {string.Join(" ", r.Names.Select(x => string.Create(inv, $"{x.Start:0.00}:{x.Name}")))} |");
            }
        Out();
        var lc = LoadSuite(code);
        var beatsA = basePipe.Prepare(lc.Activations, lc.Mono, lc.Duration).Beats.Beats;
        var beatsB = pipeReg.Prepare(lc.Activations, lc.Mono, lc.Duration).Beats.Beats;
        BeatRegularizer.Regularize(beatsA, regO.BeatRegularizeMaxDeviation, out double worst);
        Out($"- code.wav の拍: 直線からの最大のずれ {worst:P0}（拍の長さに対して）→ {(ReferenceEquals(beatsA, beatsB) || beatsA.SequenceEqual(beatsB) ? "置き換えない" : "等間隔に置き換える")}");
        Out($"- 補正前 10〜12.5秒: {string.Join(" ", beatsA.Where(b => b > 10 && b < 12.5).Select(b => b.ToString("0.000", inv)))}");
        Out($"- 補正後 10〜12.5秒: {string.Join(" ", beatsB.Where(b => b > 10 && b < 12.5).Select(b => b.ToString("0.000", inv)))}");

        File.WriteAllText(Path.Combine(outDir, "report.md"), log.ToString());
        var csv = new List<string> { "dataset,beats,setting,take,group,accuracy,root_accuracy,pred_changes,ref_changes,flickers" };
        void Csv(string ds, string beats, List<SuiteTake> takes, Dictionary<string, SuiteResult[]> res)
        {
            foreach (var (k, arr) in res)
                for (int i = 0; i < takes.Count; i++)
                {
                    var s = arr[i].Score;
                    csv.Add(string.Join(",", ds, beats, k, takes[i].Name, takes[i].Group, s.Accuracy.ToString("0.####", inv), s.RootAccuracy.ToString("0.####", inv), s.PredChanges, s.RefChanges, s.Flickers));
                }
        }
        Csv("guitarset", "true", gs, rGs); Csv("guitarset", "est", gs, rGsEst); Csv("guitarset", "est+reg", gs, rGsReg);
        foreach (var (n, takes) in sp) { Csv(n, "est", takes, rSp[n]); Csv(n, "est+reg", takes, rSpReg[n]); }
        File.WriteAllLines(Path.Combine(outDir, "per_take.csv"), csv);
        Console.WriteLine($"保存先: {outDir}");
        return 0;
    }
}
