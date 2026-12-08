using System.Globalization;
using System.Text;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Evaluation;
using ChordDetection.Core.Models;
using ChordDetection.Evaluation.Suite;

/// <summary>
/// Step 1 of the structured rework: read-only measurements with the recommended beat-wise settings.
///   --structured-probe [--out eval_results/structured]
/// Writes, in a new run_NNN folder: code_beats.csv (own recording, per beat: chroma, bass chroma, 25 scores, top1−top2, output)
/// and guitarset_genres.md (players 00–03: top1−top2 per genre, changes per minute predicted / reference).
/// </summary>
public static partial class GuitarSetEval
{
    public static int RunStructuredProbe(string[] args, DetectionSensitivity sensitivity)
    {
        string outRoot = args.SkipWhile(a => a != "--out").Skip(1).FirstOrDefault() ?? "eval_results/structured";
        string dir = NextDir(outRoot, "probe");

        var config = SuiteConfig.Load(DefaultSuiteConfig);
        var o = SuiteBase(sensitivity);
        var strokes = DetectionProfiles.StrokeQuality(sensitivity);
        var scorer = new BeatChordScorer(o);
        var pipeline = new BeatChordPipeline(o, null, strokes);
        var inv = CultureInfo.InvariantCulture;
        string F(double v) => v.ToString("0.####", inv);
        double kappa = ChangeSpeeds.KappaOf(o.Temperature, o.SelfTransition, scorer.States.Count);
        var report = new StringBuilder();
        report.AppendLine("# ステップ1 測定（推奨値・拍ごとの方式）");
        report.AppendLine(string.Create(inv, $"設定: floor={o.Floor} s={o.HarmonicDecay} bass_bonus={o.BassRootBonus} temp={o.Temperature} stay={o.SelfTransition}、κ = temp × ln(24·stay/(1−stay)) = {kappa:0.###}"));
        report.AppendLine();

        // ---- own recording(s): per beat CSV (estimated beats, as in the app)
        var notes = new List<string>();
        var own = OwnSuiteTakes(config.Datasets.First(d => d.Kind == "own"), notes);
        EnsureSuiteCache(own);
        foreach (var t in own)
        {
            var l = LoadSuite(t);
            var ctx = pipeline.Prepare(l.Activations, l.Mono, l.Duration);
            var frames = FrameChroma.FromActivations(l.Activations, o);
            var features = BeatAggregator.Aggregate(frames, ctx.Units, ctx.Onsets, l.Mono, ctx.Brushes, o);
            var analysis = pipeline.Decide(ctx, l.Activations, [], l.Mono, l.Duration);
            var names = scorer.States.Select(s => s.IsNoChord ? "N" : s.Chord.Name).ToList();
            var csv = new List<string>
            {
                "start,end,silent,brushing," + string.Join(",", Enumerable.Range(0, 12).Select(pc => $"chroma_{PitchClasses.Name(pc)}"))
                + "," + string.Join(",", Enumerable.Range(0, 12).Select(pc => $"bass_{PitchClasses.Name(pc)}"))
                + "," + string.Join(",", names.Select(x => $"score_{x}")) + ",top1,top2,margin,output",
            };
            var margins = new List<double>();
            foreach (var f in features)
            {
                var s = scorer.Scores(f);
                var order = Enumerable.Range(0, s.Length).OrderByDescending(i => s[i]).ToList();
                double margin = s[order[0]] - s[order[1]];
                if (!f.IsSilent && !f.IsBrushing) margins.Add(margin);
                double mid = (f.Start + f.End) / 2;
                var c = analysis.Chords.FirstOrDefault(c => c.StartSeconds <= mid && mid < c.EndSeconds);
                string output = c is null ? "" : c.Chord.IsNoChord ? "N" : c.Chord.Name;
                csv.Add(string.Join(",", [F(f.Start), F(f.End), f.IsSilent ? "1" : "0", f.IsBrushing ? "1" : "0",
                    .. Normalize(f.Chroma).Select(F), .. Normalize(f.Bass).Select(F), .. s.Select(F),
                    names[order[0]], names[order[1]], F(margin), output]));
            }
            File.WriteAllLines(Path.Combine(dir, $"{t.Name}_beats.csv"), csv);
            var q = Quartiles(margins);
            int changes = Names(analysis).Count - 1;
            report.AppendLine($"## 自分の録音 {t.Name}（推定した拍 {features.Count} 拍）");
            report.AppendLine(string.Create(inv, $"- 1位と2位の差（ブラッシング・無音を除く {margins.Count} 拍）: 中央値 {q.Median:0.###}、四分位 [{q.Q1:0.###}, {q.Q3:0.###}]、κ 未満の拍 {margins.Count(m => m < kappa) * 100.0 / Math.Max(1, margins.Count):0}%"));
            report.AppendLine(string.Create(inv, $"- 予測の切り替え {changes} 回 / {l.Duration:0.0} 秒 = {changes / (l.Duration / 60):0.0} 回/分"));
            // 2nd place with another root (the parallel major / minor left out): how far the nearest real alternative is.
            var rootMargins = new List<double>();
            foreach (var f in features.Where(f => !f.IsSilent && !f.IsBrushing))
            {
                var sc = scorer.Scores(f);
                int top = Array.IndexOf(sc, sc.Max());
                var st = scorer.States;
                double other = Enumerable.Range(0, sc.Length).Where(i => i != top && (st[i].IsNoChord || st[top].IsNoChord || st[i].Chord.Root != st[top].Chord.Root)).Max(i => sc[i]);
                rootMargins.Add(sc[top] - other);
            }
            var rq = Quartiles(rootMargins);
            report.AppendLine(string.Create(inv, $"- 1位とルートが違う最上位との差: 中央値 {rq.Median:0.###}、四分位 [{rq.Q1:0.###}, {rq.Q3:0.###}]"));
            // Output timelines: recommended values and the app's defaults (beat-wise method, estimated beats).
            var appO = DetectionProfiles.BeatsLegacy(sensitivity);
            var appA = new BeatChordPipeline(appO, null, strokes);
            var appCtx = appA.Prepare(l.Activations, l.Mono, l.Duration);
            foreach (var (label, a) in new[] { ("推奨値", analysis), (string.Create(inv, $"アプリ既定値（s={appO.HarmonicDecay} bass={appO.BassRootBonus} temp={appO.Temperature} stay={appO.SelfTransition} {appO.Stay}）"), appA.Decide(appCtx, l.Activations, [], l.Mono, l.Duration)) })
                report.AppendLine($"- 出力（{label}）: " + string.Join(" ", Names(a).Select(x => string.Create(inv, $"{x.Start:0.00}–{x.End:0.00} {x.Name}"))));
            report.AppendLine();
        }

        // ---- GuitarSet players 00–03: margins and changes per genre, annotated and estimated beats
        var gs = GuitarSetSuiteTakes(config, 0, out _).Where(t => t.Player is "00" or "01" or "02" or "03").ToList();
        var rows = new System.Collections.Concurrent.ConcurrentBag<(string Genre, string Mode, double Minutes, int Pred, int Ref, List<double> Margins)>();
        Parallel.ForEach(gs, t =>
        {
            var l = LoadSuite(t);
            var refSpans = t.Reference.Where(r => !r.Unknown).OrderBy(r => r.Start).ToList();
            int refChanges = 0;
            for (int i = 1; i < refSpans.Count; i++) if (refSpans[i].MajMin != refSpans[i - 1].MajMin) refChanges++;
            foreach (var mode in new[] { "true", "est" })
            {
                var known = mode == "true" && t.Beats is { Count: > 1 } b ? BeatTimeline.FromBeatTimes(b, t.BeatsPerBar, t.DownbeatIndex) : null;
                var ctx = pipeline.Prepare(l.Activations, l.Mono, l.Duration, knownBeats: known);
                var frames = FrameChroma.FromActivations(l.Activations, o);
                var features = BeatAggregator.Aggregate(frames, ctx.Units, ctx.Onsets, l.Mono, ctx.Brushes, o);
                var margins = new List<double>();
                foreach (var f in features.Where(f => !f.IsSilent && !f.IsBrushing))
                {
                    var s = scorer.Scores(f).OrderDescending().ToArray();
                    margins.Add(s[0] - s[1]);
                }
                var a = pipeline.Decide(ctx, l.Activations, [], l.Mono, l.Duration);
                var labels = a.Chords.OrderBy(c => c.StartSeconds).Select(c => MajMinLabels.FromChord(c.Chord)).ToList();
                int pred = 0;
                for (int i = 1; i < labels.Count; i++) if (labels[i] != labels[i - 1]) pred++;
                rows.Add((t.Group, mode, l.Duration / 60, pred, refChanges, margins));
            }
        });
        foreach (var mode in new[] { "true", "est" })
        {
            report.AppendLine($"## GuitarSet 演奏者00〜03（{gs.Count} 曲、{BeatName(mode)}）");
            report.AppendLine("| ジャンル | 拍数 | 差の中央値 | 第1四分位 | 第3四分位 | κ 未満の拍 | 予測 回/分 | 正解 回/分 | 比（予測÷正解） |");
            report.AppendLine("|---|---|---|---|---|---|---|---|---|");
            var sel = rows.Where(r => r.Mode == mode).ToList();
            foreach (var g in sel.GroupBy(r => r.Genre).OrderBy(g => g.Key).Append(sel.GroupBy(_ => "全体").First()))
            {
                var m = g.SelectMany(r => r.Margins).ToList();
                var q = Quartiles(m);
                double minutes = g.Sum(r => r.Minutes), p = g.Sum(r => r.Pred) / minutes, rf = g.Sum(r => r.Ref) / minutes;
                report.AppendLine(string.Create(inv,
                    $"| {g.Key} | {m.Count} | {q.Median:0.###} | {q.Q1:0.###} | {q.Q3:0.###} | {m.Count(x => x < kappa) * 100.0 / Math.Max(1, m.Count):0}% | {p:0.0} | {rf:0.0} | {p / rf:0.00} |"));
            }
            report.AppendLine();
        }
        report.AppendLine("差 = その拍の25クラスのスコア（コサイン類似度 + 低音ボーナス、N は固定値）の1位 − 2位。ブラッシング・無音の拍は除く。");
        report.AppendLine("切り替え回数はメジャー/マイナーにまとめたラベルが変わった回数（正解は X を除く）。");
        foreach (var x in notes) report.AppendLine($"- {x}");
        File.WriteAllText(Path.Combine(dir, "report.md"), report.ToString());
        Console.WriteLine(report.ToString());
        Console.WriteLine($"保存先: {dir}");
        return 0;
    }

    private static double[] Normalize(double[] v)
    {
        double max = v.Length == 0 ? 0 : v.Max();
        return max > 0 ? [.. v.Select(x => x / max)] : [.. v];
    }

    private static (double Q1, double Median, double Q3) Quartiles(List<double> v)
    {
        if (v.Count == 0) return (double.NaN, double.NaN, double.NaN);
        var s = v.Order().ToArray();
        double At(double p) { double i = p * (s.Length - 1); int lo = (int)Math.Floor(i); int hi = Math.Min(s.Length - 1, lo + 1); return s[lo] + (s[hi] - s[lo]) * (i - lo); }
        return (At(0.25), At(0.5), At(0.75));
    }
}
