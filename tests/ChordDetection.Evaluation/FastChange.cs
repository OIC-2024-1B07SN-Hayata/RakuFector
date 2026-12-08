using System.Globalization;
using System.Text;
using System.Text.Json;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Evaluation;
using ChordDetection.Core.Signal;
using ChordDetection.Evaluation.Suite;

/// <summary>
/// Chords that change every beat (code.wav "D A D"). Only the evaluation tool and options that are off by default.
///   --fast-change-draft   rename the app's draft to code.chords.app-draft.csv, write the hand draft snapped to the app's beats
///                         (code.chords.draft.csv) and code.json; report the beat spacing. Results in eval_results/fast_change/draft_NNN.
///   --fast-change [--limit N]   C (κ lower), D (bass from the low band), E (weak key prior), F (bass sharpness) and their
///                         combinations: parameters chosen on the tuning data only (GuitarSet players 00–03, spliced tune), guards on
///                         GuitarSet (per-player cross-validation, annotated beats) and its brush-heavy takes, target on the spliced
///                         test sets (estimated beats), code.wav as reference. Results in eval_results/fast_change/run_NNN.
/// </summary>
public static partial class GuitarSetEval
{
    private const string FastOut = "eval_results/fast_change";
    private static readonly string[] Moises = "Bm A G A Bm A G A D/A A G A D/A A G A D A D G A D".Split(' ');

    // ------------------------------------------------------------------ draft

    public static int RunFastChangeDraft(string[] args, DetectionSensitivity sensitivity)
    {
        var inv = CultureInfo.InvariantCulture;
        var config = SuiteConfig.Load(DefaultSuiteConfig);
        var ownEntry = config.Datasets.First(d => d.Kind == "own");
        string dir = ownEntry.Path ?? "datasets/own";
        var take = OwnSuiteTakes(ownEntry, []).First(t => t.Name == "code");
        EnsureSuiteCache([take]);
        var l = LoadSuite(take);
        var o = SuiteBase(sensitivity);
        var ctx = new BeatChordPipeline(o, null, DetectionProfiles.StrokeQuality(sensitivity)).Prepare(l.Activations, l.Mono, l.Duration);
        var beats = ctx.Beats.Beats.ToList();
        string outDir = NextDir(FastOut, "draft");
        var log = new StringBuilder();
        void Out(string s = "") { Console.WriteLine(s); log.AppendLine(s); }
        string T(double v) => v.ToString("0.000", inv);

        // 1. Keep the app's draft under another name (never overwritten).
        string draft = Path.Combine(dir, "code.chords.draft.csv");
        if (File.Exists(draft) && File.ReadLines(draft).FirstOrDefault()?.Contains("アプリの今の設定") == true)
        {
            string keep = Path.Combine(dir, "code.chords.app-draft.csv");
            for (int k = 2; File.Exists(keep); k++) keep = Path.Combine(dir, $"code.chords.app-draft_{k}.csv");
            File.Move(draft, keep);
            Out($"- アプリの下書きを {keep} に移した");
        }

        // 2. The hand draft: boundaries snapped to the nearest app beat; ±0.3 s around the later boundaries become X.
        // Moved to the nearest app beat only when one lies within half a beat; otherwise the draft's time is kept.
        var unsnapped = new List<double>();
        double Snap(double t)
        {
            var (time, snapped) = DraftSnap.Snap(beats, t, 0.33);
            if (!snapped) unsnapped.Add(t);
            return time;
        }
        var front = new List<(double Start, string Name)> { (0, "N") };
        string[] fast = ["Bm", "A", "G", "A", "Bm|D/A", "A", "G", "A", "D/A", "A", "G", "A", "D/A", "A", "G", "A"];
        for (int k = 0; k < fast.Length; k++) front.Add((Snap(1.49 + k * 0.652), fast[k]));
        var later = new List<(double Start, string Name)> { (Snap(11.92), "D"), (Snap(14.5), "A"), (Snap(17.1), "D"), (Snap(19.7), "G"), (Snap(21.1), "A"), (Snap(22.3), "D"), (Snap(25.1), "N") };
        var marks = front.Concat(later).ToList();
        for (int i = 1; i < marks.Count; i++)
            if (marks[i].Start <= marks[i - 1].Start + 1e-9) throw new InvalidOperationException($"区切りが同じ拍に寄った: {marks[i - 1]} / {marks[i]}");
        var spans = new List<(double Start, double End, string Name)>();
        for (int i = 0; i < marks.Count; i++) spans.Add((marks[i].Start, i + 1 < marks.Count ? marks[i + 1].Start : l.Duration, marks[i].Name));
        // X around the boundaries from 14.5 s on (the later section; the 1-beat section and its end are beat-exact).
        var xs = later.Skip(1).Select(m => m.Start).ToList();
        var withX = new List<(double Start, double End, string Name)>();
        foreach (var s in spans)
        {
            var cuts = new SortedSet<double> { s.Start, s.End };
            foreach (var b in xs) { cuts.Add(Math.Clamp(b - 0.3, s.Start, s.End)); cuts.Add(Math.Clamp(b + 0.3, s.Start, s.End)); }
            var p = cuts.ToList();
            for (int i = 0; i + 1 < p.Count; i++)
            {
                if (p[i + 1] - p[i] < 1e-9) continue;
                double mid = (p[i] + p[i + 1]) / 2;
                bool inX = xs.Any(b => Math.Abs(mid - b) < 0.3);
                withX.Add((p[i], p[i + 1], inX ? SuiteLabels.Unknown : s.Name));
            }
        }
        var merged = new List<(double Start, double End, string Name)>();
        foreach (var s in withX)
            if (merged.Count > 0 && merged[^1].Name == s.Name && s.Name == SuiteLabels.Unknown) merged[^1] = (merged[^1].Start, s.End, s.Name);
            else merged.Add(s);
        Out($"- アプリの拍: {beats.Count} 拍、{T(beats.First())}〜{T(beats.Last())} 秒（音声 {T(l.Duration)} 秒）");
        if (unsnapped.Count > 0) Out($"- 近くにアプリの拍がなく、下書きの時刻のままにした区切り: {string.Join("、", unsnapped.Select(T))}");
        File.WriteAllText(draft, "# 下書き（耳コピ案の区切りをアプリの拍に合わせた。14.5秒以降の区切りの前後0.3秒は X）。聞いて直し、code.chords.csv として保存\n"
            + SuiteLabels.Write(merged));
        var problems = SuiteLabels.Validate(File.ReadLines(draft), l.Duration);
        Out($"- 下書きを書いた: {draft}（{merged.Count} 区間）{(problems.Count == 0 ? "、検証: 問題なし" : "、検証: " + string.Join("; ", problems))}");

        // 3. code.json (bpm 92, first downbeat on the app's beat).
        string json = Path.Combine(dir, "code.json");
        if (File.Exists(json)) Out($"- {json} はすでにあるので書かなかった");
        else
        {
            File.WriteAllText(json, JsonSerializer.Serialize(new { bpm = 92.0, beatsPerBar = 4, barOneSeconds = Math.Round(beats.First(b => b >= 1.4), 3), tags = new { speed = "fast", brushing = "", genre = "" } }, SuiteConfig.Json));
            Out($"- {json} を書いた（bpm 92、1拍目 {T(beats.First(b => b >= 1.4))} 秒）");
        }

        // 4. Beat spacing in the 1-beat section: residuals from a straight line through the app's beats 1.4–14 s.
        var sect = beats.Where(b => b >= 1.4 && b <= 14.0).ToList();
        double n = sect.Count, mx = (n - 1) / 2, my = sect.Average();
        double slope = Enumerable.Range(0, sect.Count).Sum(i => (i - mx) * (sect[i] - my)) / Enumerable.Range(0, sect.Count).Sum(i => (i - mx) * (i - mx));
        Out();
        Out($"## アプリの拍（1.4〜14秒、{sect.Count} 拍）：直線（等間隔 {slope:0.000} 秒 = {60 / slope:0.0} BPM）からのずれ");
        Out("| 拍 | 時刻 | 間隔 | 直線からのずれ |");
        Out("|---|---|---|---|");
        for (int i = 0; i < sect.Count; i++)
            Out($"| {i + 1} | {T(sect[i])} | {(i > 0 ? T(sect[i] - sect[i - 1]) : "")} | {(sect[i] - (my + slope * (i - mx))) * 1000:+0;-0} ms |");
        Out();
        Out("## 下書き");
        foreach (var s in merged) Out($"- {T(s.Start)}–{T(s.End)} {s.Name}");
        File.WriteAllText(Path.Combine(outDir, "report.md"), log.ToString());
        Console.WriteLine($"保存先: {outDir}");
        return 0;
    }

    private static string NextDir(string root, string prefix)
    {
        Directory.CreateDirectory(root);
        int k = 1;
        while (Directory.Exists(Path.Combine(root, $"{prefix}_{k:000}"))) k++;
        string d = Path.Combine(root, $"{prefix}_{k:000}");
        Directory.CreateDirectory(d);
        return d;
    }

    // ------------------------------------------------------------------ experiment

    /// <summary>One parameter point: κ, key-prior λ (0 = off), bass sharpness γ (1 = off), bass source.</summary>
    private sealed record FcPoint(double Kappa, double Lambda, double Gamma, BassSourceMode Source)
    {
        public string Key => string.Create(CultureInfo.InvariantCulture,
            $"κ={Kappa:0.000} λ={Lambda:0.00} γ={Gamma:0} 低音={(Source == BassSourceMode.BasicPitch ? "BP" : Source == BassSourceMode.LowBandFft ? "FFT" : "平均")}");
    }

    public static int RunFastChange(string[] args, DetectionSensitivity sensitivity)
    {
        string? Arg(string name) => ArgOf(args, name);
        int limit = int.TryParse(Arg("--limit"), out int lim) ? lim : 0;
        var inv = CultureInfo.InvariantCulture;
        string outDir = NextDir(FastOut, "run");
        var log = new StringBuilder();
        void Out(string s = "") { Console.WriteLine(s); log.AppendLine(s); }

        var config = SuiteConfig.Load(DefaultSuiteConfig);
        var th = config.Thresholds;
        var strokes = DetectionProfiles.StrokeQuality(sensitivity);
        var baseO = SuiteBase(sensitivity);
        double kb = ChangeSpeeds.KappaOf(baseO.Temperature, baseO.SelfTransition);
        BeatChordOptions OptionsOf(FcPoint p) => baseO with
        {
            SelfTransition = Math.Abs(p.Kappa - kb) < 1e-9 ? baseO.SelfTransition : ChangeSpeeds.StayFor(baseO.Temperature, p.Kappa),
            UseKeyPrior = p.Lambda > 0, KeyPriorLambda = p.Lambda > 0 ? p.Lambda : baseO.KeyPriorLambda,
            BassSharpness = p.Gamma, BassSource = p.Source,
        };

        // ---------- data ----------
        var gs = GuitarSetSuiteTakes(config, limit, out var gsTakes);
        string spDir = EnsureSpliced(config, gsTakes, s => Console.WriteLine(s));
        var sp = new Dictionary<string, List<SuiteTake>>();
        foreach (var name in new[] { "spliced-beat1-tune", "spliced-beat2-tune", "spliced-beat1-test", "spliced-beat2-test" })
            sp[name] = SplicedSuiteTakes(spDir, config.Datasets.First(d => d.Name == name), limit > 0 ? limit * 2 : 0);
        var ownEntry = config.Datasets.First(d => d.Kind == "own");
        var code = OwnSuiteTakes(ownEntry, []).First(t => t.Name == "code");
        string ownDir = ownEntry.Path ?? "datasets/own";
        bool draftLabels = !File.Exists(Path.Combine(ownDir, "code.chords.csv"));
        if (draftLabels)
        {
            string draft = Path.Combine(ownDir, "code.chords.draft.csv");
            if (!File.Exists(draft)) { Console.WriteLine("code.chords.draft.csv がありません。先に --fast-change-draft を実行してください"); return 1; }
            code = code with { Reference = SuiteLabels.Read(File.ReadLines(draft)).Spans, HasLabels = true };
        }
        EnsureSuiteCache(gs.Concat(sp.Values.SelectMany(x => x)).Append(code));

        // ---------- points and combinations ----------
        double[] kappas = [kb, 0.2, 0.13, 0.066, 0.033];
        double[] lambdas = [0.01, 0.02, 0.03];
        double[] gammas = [2, 3];
        BassSourceMode[] sources = [BassSourceMode.LowBandFft, BassSourceMode.Average];
        IEnumerable<FcPoint> Grid(double[] ks, double[] ls, double[] gs2, BassSourceMode[] ds) =>
            from k in ks from lam in ls from g in gs2 from d in ds select new FcPoint(k, lam, g, d);
        double[] off0 = [0], off1 = [1];
        BassSourceMode[] bp = [BassSourceMode.BasicPitch];
        var basePoint = new FcPoint(kb, 0, 1, BassSourceMode.BasicPitch);
        var combos = new List<(string Name, List<FcPoint> Points)>
        {
            ("C", [.. Grid(kappas, off0, off1, bp)]),
            ("C+E", [.. Grid(kappas, [0, .. lambdas], off1, bp)]),
            ("C+F", [.. Grid(kappas, off0, [1, .. gammas], bp)]),
            ("C+E+F（= 全部−D）", [.. Grid(kappas, [0, .. lambdas], [1, .. gammas], bp)]),
            ("C+D+E+F", [.. Grid(kappas, [0, .. lambdas], [1, .. gammas], [BassSourceMode.BasicPitch, .. sources])]),
            ("全部−C", [.. Grid([kb], [0, .. lambdas], [1, .. gammas], [BassSourceMode.BasicPitch, .. sources])]),
            ("全部−E", [.. Grid(kappas, off0, [1, .. gammas], [BassSourceMode.BasicPitch, .. sources])]),
            ("全部−F", [.. Grid(kappas, [0, .. lambdas], off1, [BassSourceMode.BasicPitch, .. sources])]),
        };
        var points = combos.SelectMany(c => c.Points).Append(basePoint).DistinctBy(p => p.Key).ToList();
        var settings = points.ToDictionary(p => p.Key, OptionsOf);
        Out("# 1拍ごとに変わるコード（C・D・E・F の比較）");
        Out(string.Create(inv, $"土台: 推奨値 {Recommended}（κ = {kb:0.000}）。設定 {points.Count} 通り。パラメータは調整用（GuitarSet 演奏者00〜03・正解の拍、再構成セット tune・推定した拍）だけで選ぶ。"));
        Out($"データ: GuitarSet {gs.Count} 曲（hex）、{string.Join("、", sp.Select(x => $"{x.Key} {x.Value.Count} 曲"))}、code.wav（正解: {(draftLabels ? "**下書き**" : "確定")}）");
        Out();

        // ---------- evaluate ----------
        var metrics = config.Metrics;
        var rGs = EvaluateSuite(gs, settings, "true", baseO, strokes, metrics, "GuitarSet");
        var rSp = sp.ToDictionary(x => x.Key, x => EvaluateSuite(x.Value, settings, "est", baseO, strokes, metrics, x.Key));
        var rCode = EvaluateSuite([code], settings, "est", baseO, strokes, metrics, "code.wav");

        // Brush-heavy GuitarSet takes: share of chroma energy on pitch classes not played, top 25 %.
        var extra = ExtraShares(gs, gsTakes, baseO, strokes);
        double cut = extra.Values.Order().ElementAt((int)Math.Floor(extra.Count * 0.75));
        var heavy = Enumerable.Range(0, gs.Count).Where(i => extra[gs[i].Name] >= cut).ToHashSet();

        // ---------- helpers ----------
        double Acc(SuiteResult[] r, IEnumerable<int> idx) => SuiteScore.Sum(idx.Select(i => r[i].Score)).Accuracy;
        List<double> Diffs(SuiteResult[] cand, SuiteResult[] basis, IEnumerable<int> idx) =>
            [.. idx.Where(i => basis[i].Score.ScoredSeconds > 0).Select(i => cand[i].Score.Accuracy - basis[i].Score.Accuracy)];
        var allGs = Enumerable.Range(0, gs.Count).ToList();
        string[] genres = [.. gs.Select(t => t.Group).Distinct().Order()];
        var baseGs = rGs[basePoint.Key];

        // GuitarSet guard on a set of takes for given per-take results.
        (bool Ok, string Text, double Mean) GsGuard(SuiteResult[] cand, List<int> idx)
        {
            double mean = Acc(cand, idx) - Acc(baseGs, idx);
            var ci = Verdict.BootstrapMeanInterval(Diffs(cand, baseGs, idx), th.BootstrapResamples, th.BootstrapSeed, th.BootstrapLevel);
            var fails = new List<string>();
            if (mean < -0.005 - 1e-12) fails.Add($"全体 {D(mean)} < −0.5");
            if (ci.Low < -0.010 - 1e-12) fails.Add($"95%区間の下限 {D(ci.Low)} < −1.0");
            var gtext = new List<string>();
            foreach (var g in genres)
            {
                var gi = idx.Where(i => gs[i].Group == g).ToList();
                if (gi.Count == 0) continue;
                double d = Acc(cand, gi) - Acc(baseGs, gi);
                gtext.Add($"{g} {D(d)}");
                if (d < -0.010 - 1e-12) fails.Add($"{g} {D(d)} < −1.0");
            }
            return (fails.Count == 0, $"全体 {D(mean)}（区間 [{D(ci.Low)}, {D(ci.High)}]）、{string.Join("、", gtext)}" + (fails.Count == 0 ? " → 守りを通る" : " → " + string.Join("、", fails)), mean);
        }

        double TuneGain(FcPoint p) =>
            new[] { "spliced-beat1-tune", "spliced-beat2-tune" }.SelectMany(n => Diffs(rSp[n][p.Key], rSp[n][basePoint.Key], Enumerable.Range(0, sp[n].Count))).DefaultIfEmpty(0).Average();

        // The point of a combination chosen on the given GuitarSet players and the spliced tune sets.
        FcPoint Choose(List<FcPoint> pts, Func<SuiteTake, bool> gsUse)
        {
            var idx = allGs.Where(i => gsUse(gs[i])).ToList();
            return pts.Where(p => p.Key == basePoint.Key || GsGuard(rGs[p.Key], idx).Ok)
                .OrderByDescending(TuneGain).ThenByDescending(p => p.Kappa).ThenBy(p => p.Key, StringComparer.Ordinal).FirstOrDefault() ?? basePoint;
        }

        // ---------- per combination ----------
        Out("## 組み合わせごとの結果");
        Out("守り: GuitarSet（演奏者ごとの交差検証。平均 ≥ −0.5pt、95%区間の下限 ≥ −1.0pt、各ジャンル ≥ −1.0pt）、ブラッシングの多い曲（余分な音の割合 上位25%）の1拍ちらつき ≤ 基点×1.2。"
            + $"目的: 再構成セット最終評価用 1拍ごと・2拍ごとの両方で平均 ≥ +{th.SplicedMinMeanGainPt}pt かつ95%区間の下限 > 0。");
        Out();
        var summary = new List<(string Combo, FcPoint Chosen, bool Pass, double Target, double GsMean)>();
        var codeRows = new List<(string Label, FcPoint Point)> { ("基点（推奨値）", basePoint) };
        foreach (var (name, pts) in combos)
        {
            var chosen = Choose(pts, t => t.Player is "00" or "01" or "02" or "03");
            // Cross-validated guard: each player judged with the point chosen on the other players (+ spliced tune).
            var cv = new SuiteResult[gs.Count];
            var picks = new List<string>();
            foreach (var p in new[] { "00", "01", "02", "03", "04", "05" })
            {
                var pick = Choose(pts, t => t.Player != p);
                picks.Add($"{p}→{pick.Key}");
                for (int i = 0; i < gs.Count; i++) if (gs[i].Player == p) cv[i] = rGs[pick.Key][i];
            }
            var guard = GsGuard(cv, allGs);
            int fBase = heavy.Sum(i => baseGs[i].Score.Flickers), fCand = heavy.Sum(i => cv[i].Score.Flickers);
            bool brushOk = fCand <= fBase * 1.2 + 1e-9;
            var targets = new List<(string Name, Judgement J, double Mean)>();
            foreach (var n in new[] { "spliced-beat1-test", "spliced-beat2-test" })
            {
                var diffs = Diffs(rSp[n][chosen.Key], rSp[n][basePoint.Key], Enumerable.Range(0, sp[n].Count));
                targets.Add((n, Verdict.SplicedTarget(diffs, th), diffs.DefaultIfEmpty(0).Average()));
            }
            bool pass = guard.Ok && brushOk && targets.All(t => t.J.Outcome == Outcome.Pass);
            summary.Add((name, chosen, pass, targets.Average(t => t.Mean), guard.Mean));
            codeRows.Add((name, chosen));

            Out($"### {name}：{(pass ? "合格" : "不合格")}");
            Out($"- 調整用で選んだ点: {chosen.Key}（再構成セット tune の平均の差 {D(TuneGain(chosen))} pt）");
            Out($"- 交差検証の各演奏者の点: {string.Join(" / ", picks)}");
            Out($"- 守り GuitarSet: {guard.Text}");
            Out($"- 守り ブラッシングの多い {heavy.Count} 曲: 1拍ちらつき {fBase} → {fCand} 回 → {(brushOk ? "通る" : "超えた（基点×1.2）")}");
            foreach (var t in targets) Out($"- 目的 {t.Name}: {t.J.Mark}（{t.J.Reason}）");
            Out("| データ | 正解率 基点 → 選んだ点 | ルート正解率 | 切り替え比 | 1拍ちらつき/分 |");
            Out("|---|---|---|---|---|");
            void Row(string label, SuiteResult[] b, SuiteResult[] c, IEnumerable<int> idx)
            {
                var sb = SuiteScore.Sum(idx.Select(i => b[i].Score)); var sc = SuiteScore.Sum(idx.Select(i => c[i].Score));
                Out($"| {label} | {P(sb.Accuracy)} → {P(sc.Accuracy)} | {P(sb.RootAccuracy)} → {P(sc.RootAccuracy)} | {R(sb.ChangeRatio)} → {R(sc.ChangeRatio)} | {sb.FlickersPerMinute:0.0} → {sc.FlickersPerMinute:0.0} |");
            }
            Row("GuitarSet（交差検証）", baseGs, cv, allGs);
            Row("GuitarSet ブラッシング多", baseGs, cv, heavy);
            foreach (var (n, takes) in sp) Row(n, rSp[n][basePoint.Key], rSp[n][chosen.Key], Enumerable.Range(0, takes.Count));
            Row($"code.wav（{(draftLabels ? "下書き" : "確定")}の正解、参考）", rCode[basePoint.Key], rCode[chosen.Key], [0]);
            Out();
        }

        var passing = summary.Where(s => s.Pass).OrderByDescending(s => s.Target).ToList();
        Out("## 推奨");
        Out(passing.Count == 0
            ? "- 合格した組み合わせはない。基点（推奨値）のままにする（理由は各組み合わせの判定を参照）"
            : $"- **{passing[0].Combo}：{passing[0].Chosen.Key}**（再構成セット最終評価用の平均 {D(passing[0].Target)} pt、GuitarSet {D(passing[0].GsMean)} pt）");
        Out();

        // ---------- κ grid alone: GuitarSet change ratio per genre, code.wav per κ ----------
        Out("## C だけ：κ ごとの GuitarSet（全180曲・正解の拍）");
        Out("| κ | stay | 正解率 | 比（全体） | " + string.Join(" | ", genres.Select(g => g + " 比")) + " |");
        Out("|---|---|---|---|" + string.Concat(genres.Select(_ => "---|")));
        foreach (var k in kappas)
        {
            var key = new FcPoint(k, 0, 1, BassSourceMode.BasicPitch).Key;
            var all = SuiteScore.Sum(rGs[key].Select(r => r.Score));
            Out(string.Create(inv, $"| {k:0.000} | {OptionsOf(new FcPoint(k, 0, 1, BassSourceMode.BasicPitch)).SelfTransition:0.0000} | {P(all.Accuracy)} | {R(all.ChangeRatio)} | ")
                + string.Join(" | ", genres.Select(g => R(SuiteScore.Sum(allGs.Where(i => gs[i].Group == g).Select(i => rGs[key][i].Score)).ChangeRatio))) + " |");
        }
        Out();
        Out("## code.wav（推定した拍、参考）");
        Out($"Moises（参考表示のみ）: {string.Join(" ", Moises)}");
        Out($"下書きの正解: {string.Join(" ", code.Reference.Where(r => !r.Unknown && r.MajMin != "N").Select(r => r.Name))}");
        Out();
        Out("| 設定 | 時間正解率（分数無視・別解あり） | 切り替え 回/分 | Moises との編集距離（分数無視） | 6.7〜11.8秒に A と G | 出力 |");
        Out("|---|---|---|---|---|---|");
        var codeKeys = kappas.Select(k => ($"C だけ κ={k:0.000}", new FcPoint(k, 0, 1, BassSourceMode.BasicPitch))).Concat(codeRows).DistinctBy(x => x.Item1);
        foreach (var (label, p) in codeKeys)
        {
            var r = rCode[p.Key][0];
            var seq = r.Names.Where(x => x.Name != "N").Select(x => x.Name).ToList();
            int dist = EditDistance(seq.Select(StripSlash).ToList(), Moises.Select(StripSlash).ToList());
            var mid = r.Names.Where(x => x.End > 6.75 && x.Start < 11.75).Select(x => x.Name).ToList();
            string ag = mid.Contains("A") && mid.Contains("G") ? "出る" : mid.Contains("A") ? "A だけ" : mid.Contains("G") ? "G だけ" : "出ない";
            double perMin = Math.Max(0, r.Names.Count - 1) / (code.Reference.Max(x => x.End) / 60);
            Out($"| {label}（{p.Key}） | {P(r.Score.Accuracy)} | {perMin:0.0} | {dist} | {ag} | {string.Join(" ", r.Names.Select(x => string.Create(inv, $"{x.Start:0.00}:{x.Name}")))} |");
        }
        Out();

        // ---------- the Bm beats: scores of Bm and D with every γ and bass source ----------
        Out("## Bm の拍（1.43秒・4.11秒）：Bm と D のスコア");
        var lc = LoadSuite(code);
        var ctx = new BeatChordPipeline(baseO, null, strokes).Prepare(lc.Activations, lc.Mono, lc.Duration);
        var feats = BeatAggregator.Aggregate(FrameChroma.FromActivations(lc.Activations, baseO), ctx.Units, ctx.Onsets, lc.Mono, ctx.Brushes, baseO);
        Out("| 拍 | 低音の取り方 | γ | 低音 B | 低音 D | 低音 A | Bm | D | Bm − D |");
        Out("|---|---|---|---|---|---|---|---|---|");
        foreach (double at in new[] { 1.43, 4.11 })
        {
            int bi = feats.FindIndex(f => f.Start <= at + 0.05 && at + 0.05 < f.End);
            if (bi < 0) continue;
            foreach (var src in new[] { BassSourceMode.BasicPitch, BassSourceMode.LowBandFft, BassSourceMode.Average })
            {
                var f = LowBandBass.Apply(feats, lc.Mono, BasicPitchConstants.SampleRate, src)[bi];
                foreach (double g in new[] { 1.0, 2, 3 })
                {
                    var sc = new BeatChordScorer(baseO with { BassSharpness = g });
                    var s = sc.Scores(f);
                    int iBm = sc.States.ToList().FindIndex(x => x.Name == "Bm"), iD = sc.States.ToList().FindIndex(x => x.Name == "D");
                    var bass = BeatChordScorer.Sharpen(f.Bass, g); double bs = Math.Max(1e-12, bass.Sum());
                    Out(string.Create(inv, $"| {f.Start:0.00} | {src} | {g:0} | {bass[11] / bs:0.00} | {bass[2] / bs:0.00} | {bass[9] / bs:0.00} | {s[iBm]:0.000} | {s[iD]:0.000} | {s[iBm] - s[iD]:+0.000;-0.000} |"));
                }
            }
        }
        Out("（低音の B・D・A は、γ 乗したあとの低音クロマの合計に対する割合）");

        File.WriteAllText(Path.Combine(outDir, "report.md"), log.ToString());
        var csv = new List<string> { "dataset,setting,take,player,group,accuracy,root_accuracy,pred_changes,ref_changes,flickers,evaluated_seconds" };
        void Csv(string ds, List<SuiteTake> takes, Dictionary<string, SuiteResult[]> res)
        {
            foreach (var (k, arr) in res)
                for (int i = 0; i < takes.Count; i++)
                {
                    var s = arr[i].Score;
                    csv.Add(string.Join(",", ds, $"\"{k}\"", takes[i].Name, takes[i].Player, takes[i].Group, s.Accuracy.ToString("0.####", inv),
                        s.RootAccuracy.ToString("0.####", inv), s.PredChanges, s.RefChanges, s.Flickers, s.EvaluatedSeconds.ToString("0.##", inv)));
                }
        }
        Csv("guitarset", gs, rGs);
        foreach (var (n, takes) in sp) Csv(n, takes, rSp[n]);
        Csv("own", [code], rCode);
        File.WriteAllLines(Path.Combine(outDir, "per_take.csv"), csv);
        File.WriteAllLines(Path.Combine(outDir, "brush_heavy.csv"), ["take,extra_share,heavy", .. gs.Select((t, i) => $"{t.Name},{extra[t.Name].ToString("0.####", inv)},{(heavy.Contains(i) ? 1 : 0)}")]);
        Console.WriteLine($"保存先: {outDir}");
        return 0;
    }

    private static string StripSlash(string name) => name.Contains('/') ? name[..name.IndexOf('/')] : name;

    public static int EditDistance(IReadOnlyList<string> a, IReadOnlyList<string> b)
    {
        var d = new int[a.Count + 1, b.Count + 1];
        for (int i = 0; i <= a.Count; i++) d[i, 0] = i;
        for (int j = 0; j <= b.Count; j++) d[0, j] = j;
        for (int i = 1; i <= a.Count; i++)
            for (int j = 1; j <= b.Count; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
        return d[a.Count, b.Count];
    }

    /// <summary>Per GuitarSet take: chroma energy on pitch classes not played ÷ all (annotated beats, the recommended floor, no filters).</summary>
    private static Dictionary<string, double> ExtraShares(List<SuiteTake> gs, List<Take> takes, BeatChordOptions o, StrokeQualityOptions strokes)
    {
        var byName = takes.ToDictionary(t => t.Name);
        var result = new System.Collections.Concurrent.ConcurrentDictionary<string, double>();
        var pipeline = new BeatChordPipeline(o, null, strokes);
        Parallel.ForEach(gs, st =>
        {
            var t = byName[st.Name];
            var l = LoadSuite(st);
            var known = BeatTimeline.FromBeatTimes(t.Track.Beats.Select(b => b.Seconds).ToList(), t.Track.BeatsPerBar, t.Track.DownbeatIndex);
            var ctx = pipeline.Prepare(l.Activations, l.Mono, l.Duration, knownBeats: known);
            var feats = BeatAggregator.Aggregate(FrameChroma.FromActivations(l.Activations, o), ctx.Units, ctx.Onsets, l.Mono, ctx.Brushes, o);
            var perUnit = NoteFilters.MedianPerUnit(FrameChroma.NoteMatrix(l.Activations, o), ctx.Units);
            var m = new OveruseMetrics();
            var previous = new HashSet<int>();
            for (int u = 0; u < ctx.Units.Count; u++)
            {
                var (start, end) = ctx.Units[u];
                var played = NoteOveruse.PlayedNotes(t.Track.Notes, start, end);
                m.Add(NoteOveruse.Measure(perUnit[u], feats[u].Chroma, played, previous, feats[u].IsBrushing));
                previous = played;
            }
            result[st.Name] = m.TotalEnergy > 0 ? m.ExtraEnergy / m.TotalEnergy : 0;
        });
        return new Dictionary<string, double>(result);
    }
}
