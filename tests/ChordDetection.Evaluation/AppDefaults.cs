using System.Globalization;
using System.Text;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Chords;
using ChordDetection.Core.Evaluation;
using ChordDetection.Evaluation.Suite;

/// <summary>
/// The app's beat-wise defaults (<see cref="DetectionProfiles.Beats"/>, recommended values + key prior + ふつう) against the old
/// ones (<see cref="DetectionProfiles.BeatsLegacy"/>), and the check that the app's service gives exactly what this tool
/// evaluates for every change speed.
///   --app-consistency            only the check on code.wav (and one GuitarSet take per player); exit code 1 on a mismatch
///   --app-defaults [--limit N]   the check, code.wav as the app shows it, GuitarSet old vs new, the 6th-bass display.
/// Results in eval_results/fast_change/app_defaults_NNN.
/// </summary>
public static partial class GuitarSetEval
{
    private static readonly ChangeSpeed[] Speeds = [ChangeSpeed.Slow, ChangeSpeed.Normal, ChangeSpeed.Fast];
    private static string SpeedName(ChangeSpeed s) => s switch { ChangeSpeed.Slow => "ゆっくり", ChangeSpeed.Normal => "ふつう", ChangeSpeed.Fast => "速い", _ => "既定" };

    /// <summary>The app's service on the cached activations (the pitch model is never called).</summary>
    private static ChordDetectionService AppBeatService(DetectionSensitivity sensitivity) =>
        DetectionProfiles.CreateService(new SilentPitchModel(), sensitivity, ChordCatalog.Default, DetectionPipeline.Beats);

    /// <summary>
    /// The app's output (service → <see cref="ChordDetectionService.Redecode"/>) against this tool's (<see cref="SuiteBase"/> with
    /// the key prior and the preset, the pipeline run directly) for each change speed; returns the mismatches.
    /// </summary>
    private static List<string> AppConsistency(IEnumerable<SuiteTake> takes, DetectionSensitivity sensitivity, Action<string> log)
    {
        var service = AppBeatService(sensitivity);
        var strokes = DetectionProfiles.StrokeQuality(sensitivity);
        // SuiteBase always has the recommended floor 0.1, which is 標準's; 厳しめ and 緩め have floors of their own in the app.
        var baseO = SuiteBase(sensitivity) with
        {
            Floor = DetectionProfiles.BeatsLegacy(sensitivity).Floor,
            UseKeyPrior = true, KeyPriorLambda = ChangeSpeeds.KeyPriorLambda,
        };
        var prepare = new BeatChordPipeline(baseO, null, strokes);
        var bad = new List<string>();
        int n = 0;
        foreach (var t in takes)
        {
            var l = LoadSuite(t);
            var raw = service.AnalyzeActivations(l.Activations, l.Duration, l.Mono);
            var ctx = prepare.Prepare(l.Activations, l.Mono, l.Duration);
            foreach (var speed in Speeds)
            {
                var app = service.Redecode(raw, speed);
                var tool = new BeatChordPipeline(ChangeSpeeds.Apply(baseO, speed), null, strokes).Decide(ctx, l.Activations, [], l.Mono, l.Duration);
                string? why = app is null ? "スコアが保存されていない" : FirstMismatch(app.Chords, tool.Chords);
                if (why is not null) { bad.Add($"{t.Name} {SpeedName(speed)}: {why}"); log($"- **不一致** {t.Name} {SpeedName(speed)}: {why}"); }
            }
            n++;
        }
        log($"- アプリのサービス経由の出力と評価ツールの出力: {n} 曲 × {Speeds.Length} 設定、不一致 {bad.Count}");
        return bad;
    }

    private static (List<SuiteTake> Gs, SuiteTake Code, bool Draft) AppTakes(SuiteConfig config, int limit)
    {
        var gs = GuitarSetSuiteTakes(config, limit, out _);
        var ownEntry = config.Datasets.First(d => d.Kind == "own");
        string ownDir = ownEntry.Path ?? "datasets/own";
        var code = OwnSuiteTakes(ownEntry, []).First(t => t.Name == "code");
        bool draft = !File.Exists(Path.Combine(ownDir, "code.chords.csv"));
        if (draft) code = code with { Reference = SuiteLabels.Read(File.ReadLines(Path.Combine(ownDir, "code.chords.draft.csv"))).Spans, HasLabels = true };
        EnsureSuiteCache(gs.Append(code));
        return (gs, code, draft);
    }

    public static int RunAppConsistency(DetectionSensitivity sensitivity)
    {
        var (gs, code, _) = AppTakes(SuiteConfig.Load(DefaultSuiteConfig), 0);
        var bad = AppConsistency(gs.GroupBy(t => t.Player).Select(g => g.First()).Prepend(code), sensitivity, Console.WriteLine);
        Console.WriteLine(bad.Count == 0 ? "PASS アプリと評価ツールの出力は一致" : "FAIL アプリと評価ツールの出力が一致しない");
        return bad.Count == 0 ? 0 : 1;
    }

    public static int RunAppDefaults(string[] args, DetectionSensitivity sensitivity)
    {
        string? Arg(string name) => ArgOf(args, name);
        int limit = int.TryParse(Arg("--limit"), out int lim) ? lim : 0;
        var inv = CultureInfo.InvariantCulture;
        string outDir = NextDir(FastOut, "app_defaults");
        var log = new StringBuilder();
        void Out(string s = "") { Console.WriteLine(s); log.AppendLine(s); }

        var config = SuiteConfig.Load(DefaultSuiteConfig);
        var th = config.Thresholds;
        var metrics = config.Metrics;
        var strokes = DetectionProfiles.StrokeQuality(sensitivity);
        var (gs, code, draft) = AppTakes(config, limit);
        var newO = DetectionProfiles.Beats(sensitivity);
        var oldO = DetectionProfiles.BeatsLegacy(sensitivity);

        Out("# アプリの既定値を推奨値に変える（拍ごと）");
        Out(string.Create(inv, $"- 新既定値: floor={newO.Floor} s={newO.HarmonicDecay} 低音={newO.BassRootBonus} 温度={newO.Temperature} stay={newO.SelfTransition:0.0000}（ふつう κ=0.333）調の情報 λ={newO.KeyPriorLambda}（{(newO.UseKeyPrior ? "有効" : "無効")}）"));
        Out(string.Create(inv, $"- 旧既定値: floor={oldO.Floor} s={oldO.HarmonicDecay} 低音={oldO.BassRootBonus} 温度={oldO.Temperature} stay={oldO.SelfTransition}（κ={ChangeSpeeds.KappaOf(oldO.Temperature, oldO.SelfTransition):0.000}）調の情報 {(oldO.UseKeyPrior ? "有効" : "無効")}"));
        Out($"- 切り替えの速さ: " + string.Join("、", Speeds.Select(s => string.Create(inv, $"{SpeedName(s)} κ={ChangeSpeeds.Kappa(s)} stay={ChangeSpeeds.StayFor(newO.Temperature, ChangeSpeeds.Kappa(s)!.Value):0.0000}"))));
        Out($"- code.wav の正解: {(draft ? "**下書き**（code.chords.csv はまだない。4.11秒・8.05秒は未確認）" : "確定")}");
        Out();

        Out("## 一致の確認（アプリのサービス経由 = 評価ツール）");
        var bad = AppConsistency(gs.GroupBy(t => t.Player).Select(g => g.First()).Prepend(code), sensitivity, Out);
        Out();

        // ---------- code.wav as the app shows it ----------
        Out($"## code.wav のアプリ表示（感度 {sensitivity switch { DetectionSensitivity.Strict => "厳しめ", DetectionSensitivity.Loose => "緩め", _ => "標準" }}）");
        Out($"Moises（参考表示のみ）: {string.Join(" ", Moises)}");
        Out($"正解（{(draft ? "下書き" : "確定")}）: {string.Join(" ", code.Reference.Where(r => !r.Unknown && r.MajMin != "N").Select(r => r.Name))}");
        Out();
        var service = AppBeatService(sensitivity);
        var simplifier = new ChordSimplifier(ChordCatalog.Default);
        var lc = LoadSuite(code);
        var raw = service.AnalyzeActivations(lc.Activations, lc.Duration, lc.Mono);
        var codeBeats = raw.BeatScores!.Context.Beats.Beats;
        string Line(IEnumerable<DisplayedChord> c) => string.Join(" ", c.Select(x => string.Create(inv, $"{x.StartSeconds:0.00}:{(x.Chord.IsNoChord ? "N.C." : x.Name)}")));
        Out("| 設定 | 6度の低音の言い換え | 時間正解率 | 低音を含む正解率 | 切り替え 回/分 | 1.43秒の表示 |");
        Out("|---|---|---|---|---|---|");
        var lines = new List<string>();
        foreach (var speed in Speeds)
        {
            var a = service.Redecode(raw, speed)!;
            foreach (bool sixth in new[] { false, true })
            {
                var preds = a.Chords.Select(c => PredOf(simplifier, c, sixth)).ToList();
                var s = SuiteMetrics.Measure(code.Reference, preds, codeBeats, lc.Duration, metrics);
                var shown = simplifier.SimplifyTimeline(a.Chords, DisplayLevel.Basic, triadWithBass: true, sixthBassAsMinor: sixth);
                string at = shown.FirstOrDefault(x => x.StartSeconds <= 1.6 && 1.6 < x.EndSeconds)?.Name ?? "—";
                double perMin = Math.Max(0, shown.Count(x => !x.Chord.IsNoChord) - 1) / (lc.Duration / 60);
                Out($"| {SpeedName(speed)} | {(sixth ? "あり" : "なし")} | {P(s.Accuracy)} | {P(s.BassAccuracy)} | {perMin:0.0} | {at} |");
                if (!sixth) lines.Add($"- **{SpeedName(speed)}**（標準）: {Line(simplifier.SimplifyTimeline(a.Chords, DisplayLevel.Basic, alsoShown: AppAlsoShown))}");
                lines.Add($"- {SpeedName(speed)}（三和音と分数コード、言い換え{(sixth ? "あり" : "なし")}）: {Line(shown)}");
            }
        }
        Out();
        foreach (var x in lines) Out(x);
        Out();

        // ---------- GuitarSet: old vs new defaults ----------
        var rOld = EvaluateSuite(gs, new Dictionary<string, BeatChordOptions> { ["旧既定値"] = oldO }, "true", oldO, strokes, metrics, "GuitarSet 旧既定値");
        var newSet = Speeds.ToDictionary(SpeedName, s => ChangeSpeeds.Apply(newO, s));
        var rNew = EvaluateSuite(gs, newSet, "true", newO, strokes, metrics, "GuitarSet 新既定値");
        var rSix = EvaluateSuite(gs, newSet, "true", newO, strokes, metrics, "GuitarSet 新既定値＋言い換え", sixthBassAsMinor: true);
        var rOldE = EvaluateSuite(gs, new Dictionary<string, BeatChordOptions> { ["旧既定値"] = oldO }, "est", oldO, strokes, metrics, "GuitarSet 旧既定値・推定した拍");
        var rNewE = EvaluateSuite(gs, new Dictionary<string, BeatChordOptions> { ["ふつう"] = newO }, "est", newO, strokes, metrics, "GuitarSet 新既定値・推定した拍");

        var all = Enumerable.Range(0, gs.Count).ToList();
        string[] genres = [.. gs.Select(t => t.Group).Distinct().Order()];
        SuiteScore Sum(SuiteResult[] r, IEnumerable<int> idx) => SuiteScore.Sum(idx.Select(i => r[i].Score));
        string Ci(SuiteResult[] c, SuiteResult[] b, Func<SuiteScore, double> f)
        {
            var diffs = all.Where(i => !double.IsNaN(f(b[i].Score)) && !double.IsNaN(f(c[i].Score))).Select(i => f(c[i].Score) - f(b[i].Score)).ToList();
            var ci = Verdict.BootstrapMeanInterval(diffs, th.BootstrapResamples, th.BootstrapSeed, th.BootstrapLevel);
            return $"[{D(ci.Low)}, {D(ci.High)}]";
        }

        Out($"## GuitarSet（{gs.Count} 曲・正解の拍）：旧既定値 → 新既定値");
        Out("| ジャンル | 設定 | 正解率 | ルート正解率 | 低音を含む正解率 | 切り替え比 | 1拍ちらつき/分 |");
        Out("|---|---|---|---|---|---|---|");
        foreach (var g in genres.Append("全体"))
        {
            var gi = g == "全体" ? all : all.Where(i => gs[i].Group == g).ToList();
            void Row(string name, SuiteScore s) => Out($"| {g} | {name} | {P(s.Accuracy)} | {P(s.RootAccuracy)} | {P(s.BassAccuracy)} | {R(s.ChangeRatio)} | {s.FlickersPerMinute:0.0} |");
            Row("旧既定値", Sum(rOld["旧既定値"], gi));
            foreach (var k in newSet.Keys) Row(k, Sum(rNew[k], gi));
        }
        Out();
        var o = rOld["旧既定値"]; var nN = rNew["ふつう"];
        Out($"- 新既定値（ふつう）− 旧既定値: 正解率 {D(Sum(nN, all).Accuracy - Sum(o, all).Accuracy)} pt（曲ごとの差の95%区間 {Ci(nN, o, s => s.Accuracy)}）、"
            + $"低音を含む正解率 {D(Sum(nN, all).BassAccuracy - Sum(o, all).BassAccuracy)} pt {Ci(nN, o, s => s.BassAccuracy)}、切り替え比 {R(Sum(o, all).ChangeRatio)} → {R(Sum(nN, all).ChangeRatio)}");
        foreach (var g in genres)
        {
            var gi = all.Where(i => gs[i].Group == g).ToList();
            Out($"  - {g}: {D(Sum(nN, gi).Accuracy - Sum(o, gi).Accuracy)} pt");
        }
        var eo = rOldE["旧既定値"]; var en = rNewE["ふつう"];
        Out($"- 推定した拍: 旧既定値 {P(Sum(eo, all).Accuracy)} → 新既定値 {P(Sum(en, all).Accuracy)}（{D(Sum(en, all).Accuracy - Sum(eo, all).Accuracy)} pt、区間 {Ci(en, eo, s => s.Accuracy)}）、切り替え比 {R(Sum(eo, all).ChangeRatio)} → {R(Sum(en, all).ChangeRatio)}");
        Out();

        Out("## 6度の低音の言い換え（D/B → Bm など、既定は無効）：GuitarSet 正解の拍");
        Out("| 設定 | 低音を含む正解率: なし → あり | 差（区間） | 正解率: なし → あり | 判定（低音を含む正解率が下がらない） |");
        Out("|---|---|---|---|---|");
        foreach (var k in newSet.Keys)
        {
            double b0 = Sum(rNew[k], all).BassAccuracy, b1 = Sum(rSix[k], all).BassAccuracy;
            Out($"| {k} | {P(b0)} → {P(b1)} | {D(b1 - b0)} {Ci(rSix[k], rNew[k], s => s.BassAccuracy)} | {P(Sum(rNew[k], all).Accuracy)} → {P(Sum(rSix[k], all).Accuracy)} | {(b1 >= b0 - 1e-12 ? "下がらない" : "下がる")} |");
        }
        Out("| ジャンル（ふつう） | 低音を含む正解率: なし → あり | | 正解率: なし → あり | |");
        foreach (var g in genres)
        {
            var gi = all.Where(i => gs[i].Group == g).ToList();
            Out($"| {g} | {P(Sum(rNew["ふつう"], gi).BassAccuracy)} → {P(Sum(rSix["ふつう"], gi).BassAccuracy)} | | {P(Sum(rNew["ふつう"], gi).Accuracy)} → {P(Sum(rSix["ふつう"], gi).Accuracy)} | |");
        }

        File.WriteAllText(Path.Combine(outDir, "report.md"), log.ToString());
        var csv = new List<string> { "beats,setting,sixth,take,group,accuracy,root_accuracy,bass_accuracy,pred_changes,ref_changes" };
        void Csv(string beats, string sixth, Dictionary<string, SuiteResult[]> res)
        {
            foreach (var (k, arr) in res)
                for (int i = 0; i < gs.Count; i++)
                {
                    var s = arr[i].Score;
                    csv.Add(string.Join(",", beats, k, sixth, gs[i].Name, gs[i].Group, s.Accuracy.ToString("0.####", inv), s.RootAccuracy.ToString("0.####", inv),
                        s.BassAccuracy.ToString("0.####", inv), s.PredChanges, s.RefChanges));
                }
        }
        Csv("true", "off", rOld); Csv("true", "off", rNew); Csv("true", "on", rSix); Csv("est", "off", rOldE); Csv("est", "off", rNewE);
        File.WriteAllLines(Path.Combine(outDir, "per_take.csv"), csv);
        Console.WriteLine($"保存先: {outDir}");
        return bad.Count == 0 ? 0 : 1;
    }
}
