using System.Globalization;
using System.Text;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Evaluation;
using ChordDetection.Evaluation.Suite;

/// <summary>
/// (1) One κ for every beat, finely: 0.2 … 0.333, judged by the ふつう rules of 2026-12-11 against ふつう (κ = 0.333).
/// (2) Material for 案② (a one-beat override): the local margin "best other chord − the chord ふつう chose" on the beats where
///     ふつう lost a one-beat chord, next to the same margin on beats where the chord does not change (ふつう right there).
/// Read-only: the app and ChordDetection.Core are not changed; the Viterbi is the one of BeatPositionStudy.cs
/// (checked equal to the app's).
///   --kappa-study [--limit N]
/// Results in eval_results/fast_change/kappa_sweep_NNN.
/// </summary>
public static partial class GuitarSetEval
{
    private static readonly double[] SweepKappas = [0.2, 0.22, 0.25, 0.28, 0.3, 0.333];
    private static readonly double[] GapThresholds = [0, 0.05, 0.1, 0.15, 0.2, 0.25, 0.3, 0.333, 0.4, 0.5, 0.666];

    public static int RunKappaStudy(string[] args, DetectionSensitivity sensitivity)
    {
        int limit = int.TryParse(ArgOf(args, "--limit"), out int lim) ? lim : 0;
        var inv = CultureInfo.InvariantCulture;
        string outDir = NextDir(FastOut, "kappa_sweep");
        var log = new StringBuilder();
        void Out(string s = "") { Console.WriteLine(s); log.AppendLine(s); }

        var config = SuiteConfig.Load(DefaultSuiteConfig);
        var gs = GuitarSetSuiteTakes(config, limit, out var gsTakes);
        string spDir = EnsureSpliced(config, gsTakes, s => Console.WriteLine(s));
        List<SuiteTake> Spliced(string name) => SplicedSuiteTakes(spDir, config.Datasets.First(d => d.Name == name), limit > 0 ? limit * 2 : 0);
        var own = OwnWithDraft(config);
        var sets = new List<(string Name, string Mode, List<SuiteTake> Takes)>
        {
            ("GuitarSet（正解の拍）", "true", gs),
            ("GuitarSet（推定した拍）", "est", gs),
            ("spliced-beat1-test（正解の拍）", "true", Spliced("spliced-beat1-test")),
            ("spliced-beat1-test（推定した拍）", "est", Spliced("spliced-beat1-test")),
            ("spliced-beat2-test（正解の拍）", "true", Spliced("spliced-beat2-test")),
            ("spliced-beat2-test（推定した拍）", "est", Spliced("spliced-beat2-test")),
            ("code.wav（正解の拍）", "true", own),
            ("code.wav（推定した拍）", "est", own),
        };
        EnsureSuiteCache(sets.SelectMany(s => s.Takes).DistinctBy(t => t.Name));

        var options = DetectionProfiles.Beats(sensitivity);
        if (options.Unit != BeatUnit.Beat || options.UseKey) throw new InvalidOperationException("study assumes Unit = Beat and UseKey = false");
        var strokes = DetectionProfiles.StrokeQuality(sensitivity);
        var pipe = new BeatChordPipeline(options, null, strokes);
        var stateLabels = pipe.States.Select(s => MajMinLabels.FromChord(s.Chord)).ToArray();
        double T = options.Temperature;

        var data = new Dictionary<string, List<PosTake>>();
        foreach (var (name, mode, takes) in sets)
        {
            var list = new PosTake[takes.Count];
            Parallel.For(0, takes.Count, i => list[i] = Prepare(pipe, takes[i], mode, stateLabels, T));
            data[name] = [.. list.Where(p => p.Units.Count > 1 && p.Ref.Any(r => r is not null))];
        }

        // The 45 brush-heavy GuitarSet takes of the ふつう rules (same choice as presets_001: top quarter of the extra-note share).
        var extra = ExtraShares(gs, gsTakes, SuiteBase(sensitivity), strokes);
        double cut = extra.Values.Order().ElementAt((int)Math.Floor(extra.Count * 0.75));
        var heavy = extra.Where(e => e.Value >= cut).Select(e => e.Key).ToHashSet();

        // ---- (1) κ sweep ----
        var res = new Dictionary<string, SuiteScore[][]>(); // set → κ → take
        foreach (var (name, _, _) in sets)
        {
            var takes = data[name];
            var r = SweepKappas.Select(_ => new SuiteScore[takes.Count]).ToArray();
            Parallel.For(0, takes.Count, k =>
            {
                for (int c = 0; c < SweepKappas.Length; c++)
                {
                    double kap = SweepKappas[c];
                    r[c][k] = Score(takes[k], PosPath(takes[k], _ => kap, T), stateLabels, config.Metrics);
                }
            });
            res[name] = r;
        }
        int iN = Array.IndexOf(SweepKappas, KappaNormal);
        string gsT = sets[0].Name, gsE = sets[1].Name;
        var genres = data[gsT].Select(p => p.Take.Group).Distinct().Order().ToList();
        double Acc(string set, int c, Func<PosTake, bool>? w = null) => SuiteScore.Sum(res[set][c].Where((_, k) => w?.Invoke(data[set][k]) ?? true)).Accuracy;
        int HeavyFlickers(string set, int c) => res[set][c].Where((_, k) => heavy.Contains(data[set][k].Take.Name)).Sum(s => s.Flickers);
        double FlickPerMin(string set, int c) => SuiteScore.Sum(res[set][c]).FlickersPerMinute;

        List<string> Fails(string set, int c)
        {
            var f = new List<string>();
            double d = Acc(set, c) - Acc(set, iN);
            if (d < -0.002 - 1e-12) f.Add($"全体 {D(d)}");
            foreach (var g in genres)
            {
                double dg = Acc(set, c, p => p.Take.Group == g) - Acc(set, iN, p => p.Take.Group == g);
                if (dg < -0.01 - 1e-12) f.Add($"{g} {D(dg)}");
            }
            int f0 = HeavyFlickers(set, iN), f1 = HeavyFlickers(set, c);
            if (f1 > f0 * 1.2 + 1e-9) f.Add($"ちらつき {f0}→{f1}（{(f0 > 0 ? (double)f1 / f0 : double.NaN):0.00}倍）");
            return f;
        }

        Out("# 全拍同じ κ を細かく変えたときの合否と、案②（1拍だけの上書き）の材料");
        Out($"アプリの既定値（`DetectionProfiles.Beats({sensitivity})`、T={T}）のスコアを曲ごとに1回計算し、Viterbi だけを κ ごとにかけ直した（評価ツール内の Viterbi。κ を全拍同じにしたときアプリの経路と一致することを beat_position_001 と本実行で確認）。アプリとコアは変えていない。");
        Out("基点は**ふつう（κ=0.333、今のアプリの既定値）**。合格基準は 2026-12-11 の「ふつう」の基準：GuitarSet 全体 −0.2pt 以内、各ジャンル −1.0pt 以内、ブラッシングの多い45曲の1拍ちらつきが 1.2 倍以内（45曲の選び方は presets_001 と同じ）。正解の拍・推定した拍のそれぞれで判定した。");
        Out($"ブラッシングの多い曲: {heavy.Count} 曲");
        Out();
        Out("## 確認：アプリの経路との一致");
        foreach (var (name, _, _) in sets) Out($"- {name}: {data[name].Count} 曲、不一致 {data[name].Sum(p => p.Mismatch)} 拍");
        Out();
        Out("## 1. κ ごとの合否");
        Out("| κ | GS 正解の拍 | GS 推定した拍 | 45曲ちらつき（正解の拍） | 45曲ちらつき（推定した拍） | 判定（正解の拍） | 落ちた基準（正解の拍） | 判定（推定した拍） | 落ちた基準（推定した拍） |");
        Out("|---|---|---|---|---|---|---|---|---|");
        for (int c = 0; c < SweepKappas.Length; c++)
        {
            var fT = Fails(gsT, c); var fE = Fails(gsE, c);
            string Cell(string set) => c == iN ? P(Acc(set, c)) : $"{P(Acc(set, c))}（{D(Acc(set, c) - Acc(set, iN))}）";
            Out(string.Create(inv, $"| {SweepKappas[c]:0.###} | {Cell(gsT)} | {Cell(gsE)} | {HeavyFlickers(gsT, c)} | {HeavyFlickers(gsE, c)} | {(c == iN ? "基点" : fT.Count == 0 ? "合格" : "不合格")} | {(fT.Count == 0 ? "—" : string.Join("、", fT))} | {(c == iN ? "基点" : fE.Count == 0 ? "合格" : "不合格")} | {(fE.Count == 0 ? "—" : string.Join("、", fE))} |"));
        }
        Out();
        Out("### GuitarSet ジャンル別（ふつうとの差、正解の拍 / 推定した拍）");
        Out("| κ | " + string.Join(" | ", genres) + " | 全曲の1拍ちらつき/分（正解 / 推定） |");
        Out("|---|" + string.Concat(genres.Select(_ => "---|")) + "---|");
        for (int c = 0; c < SweepKappas.Length; c++)
        {
            var cells = genres.Select(g =>
            {
                double t = Acc(gsT, c, p => p.Take.Group == g), e = Acc(gsE, c, p => p.Take.Group == g);
                return c == iN ? $"{P(t)} / {P(e)}" : $"{D(t - Acc(gsT, iN, p => p.Take.Group == g))} / {D(e - Acc(gsE, iN, p => p.Take.Group == g))}";
            });
            Out(string.Create(inv, $"| {SweepKappas[c]:0.###} | {string.Join(" | ", cells)} | {FlickPerMin(gsT, c):0.00} / {FlickPerMin(gsE, c):0.00} |"));
        }
        Out();
        Out("### 速い曲のセット（参考。spliced は合成なので性能の根拠にしない）");
        var others = sets.Where(s => !s.Name.StartsWith("GuitarSet")).Select(s => s.Name).ToList();
        Out("| κ | " + string.Join(" | ", others) + " |");
        Out("|---|" + string.Concat(others.Select(_ => "---|")));
        for (int c = 0; c < SweepKappas.Length; c++)
            Out(string.Create(inv, $"| {SweepKappas[c]:0.###} | ") + string.Join(" | ", others.Select(o => c == iN ? P(Acc(o, c)) : $"{P(Acc(o, c))}（{D(Acc(o, c) - Acc(o, iN))}）")) + " |");
        Out();

        // ---- (2) margins ----
        Out("## 2. 案②の材料：点差 m の分布");
        Out($"m = その拍だけを見たときの「ふつうが選んだコード以外で一番高いコード」−「ふつうが選んだコード」（スコア単位、T·ln(確率比)、κ と同じ単位）。");
        Out("ふつうが拍単体でも1位を選んでいる拍では m = 2位 − 1位（0以下）。ふつうが1位以外を選んでいる拍では m = 1位 − 選んだコード（正）。");
        Out("- **消えた1拍コード**: 正解で前後と違うラベルの拍で、ふつうが正解と違う拍。うち「拍単体の1位が正解」のものだけが、1位に上書きする案②で直せる。");
        Out("- **変わらない拍**: 正解で前・その拍・後が同じラベルで、ふつうが正解している拍。ここで上書きが起きると誤りになる。");
        Out("どちらもブラッシング・無音の拍は除く。案② = 「m > θ なら、その1拍だけ拍単体の1位に置き換える」と仮定し、直る拍数と壊れる拍数を θ ごとに数えた（Viterbi のかけ直しはしていない概算）。");
        Out();
        double[] bins = [-0.2, -0.1, -0.05, 0, 0.1, 0.2, 0.333, 0.5];
        string BinLabel(int b) => b == 0 ? $"≤{bins[0]}" : b == bins.Length ? $">{bins[^1]}" : $"{bins[b - 1]}〜{bins[b]}";
        var gapCsv = new StringBuilder("set,take,time_sec,group,ref,normal,local_top1,m\n");
        foreach (var (name, _, _) in sets)
        {
            var lost = new List<(double M, bool Fixable)>();
            var stable = new List<double>();
            foreach (var p in data[name])
            {
                var path = PosPath(p, _ => KappaNormal, T);
                for (int t = 1; t + 1 < p.Units.Count; t++)
                {
                    if (!p.Countable[t] || p.Ref[t] is not string r || p.Ref[t - 1] is not string a || p.Ref[t + 1] is not string b) continue;
                    string chosen = stateLabels[path[t]];
                    var pr = p.Probs[t];
                    // Probability per label (the 25 states are one per label; max in case a label had more).
                    var byLabel = new Dictionary<string, double>();
                    for (int s = 0; s < pr.Length; s++) byLabel[stateLabels[s]] = Math.Max(byLabel.GetValueOrDefault(stateLabels[s]), pr[s]);
                    double pc = byLabel[chosen];
                    var (topLabel, topP) = byLabel.Where(kv => kv.Key != chosen).MaxBy(kv => kv.Value);
                    double m = T * Math.Log(Math.Max(topP, 1e-12) / Math.Max(pc, 1e-12));
                    string localTop1 = byLabel.MaxBy(kv => kv.Value).Key;
                    if (r != a && r != b && chosen != r)
                    {
                        lost.Add((m, localTop1 == r));
                        gapCsv.AppendLine(string.Create(inv, $"{name},{p.Take.Name},{p.Units[t].Start:0.###},lost,{r},{chosen},{localTop1},{m:0.####}"));
                    }
                    else if (r == a && r == b && chosen == r)
                    {
                        stable.Add(m);
                        if (m > 0) gapCsv.AppendLine(string.Create(inv, $"{name},{p.Take.Name},{p.Units[t].Start:0.###},stable,{r},{chosen},{localTop1},{m:0.####}"));
                    }
                }
            }
            Out($"### {name}：消えた1拍コード {lost.Count} 拍（うち1位が正解 {lost.Count(x => x.Fixable)}）、変わらない拍 {stable.Count} 拍");
            if (stable.Count == 0 && lost.Count == 0) { Out(); continue; }
            string Dist(IReadOnlyCollection<double> v)
            {
                if (v.Count == 0) return string.Concat(Enumerable.Range(0, bins.Length + 1).Select(_ => " — |"));
                var counts = new int[bins.Length + 1];
                foreach (var x in v) { int b = 0; while (b < bins.Length && x > bins[b]) b++; counts[b]++; }
                return string.Concat(counts.Select(c => $" {(double)c / v.Count:P1} |"));
            }
            Out("| 群 | 拍数 | " + string.Join(" | ", Enumerable.Range(0, bins.Length + 1).Select(BinLabel)) + " | 中央値 |");
            Out("|---|---|" + string.Concat(Enumerable.Range(0, bins.Length + 1).Select(_ => "---|")) + "---|");
            string Med(IEnumerable<double> v) { var s = v.Order().ToList(); return s.Count == 0 ? "—" : s[s.Count / 2].ToString("0.000", inv); }
            Out($"| 消えた1拍コード（全部） | {lost.Count} |{Dist([.. lost.Select(x => x.M)])} {Med(lost.Select(x => x.M))} |");
            Out($"| 　うち1位が正解（直せる） | {lost.Count(x => x.Fixable)} |{Dist([.. lost.Where(x => x.Fixable).Select(x => x.M)])} {Med(lost.Where(x => x.Fixable).Select(x => x.M))} |");
            Out($"| 変わらない拍 | {stable.Count} |{Dist(stable)} {Med(stable)} |");
            // AUC: fixable lost vs stable (how well m alone separates them).
            var pos = lost.Where(x => x.Fixable).Select(x => x.M).ToList();
            double auc = BrushTimeSplit.Auc([.. pos.Select(m => (m, true)), .. stable.Select(m => (m, false))]);
            Out($"- 「直せる消えた1拍コード」と「変わらない拍」の分けやすさ AUC = {(double.IsNaN(auc) ? "—" : auc.ToString("0.000", inv))}（1 = 完全に分かれる、0.5 = 分けられない）");
            Out();
            Out("| θ | 直る拍 | 壊れる拍 | 差し引き | 壊れる拍の割合（変わらない拍のうち） |");
            Out("|---|---|---|---|---|");
            foreach (var th in GapThresholds)
            {
                int fix = lost.Count(x => x.Fixable && x.M > th), brk = stable.Count(x => x > th);
                Out(string.Create(inv, $"| {th:0.###} | {fix} | {brk} | {fix - brk:+0;-0;0} | {Pct(brk, stable.Count)} |"));
            }
            Out();
        }
        Out("code.wav の正解は下書き。spliced は合成の切り貼りで参考扱い。");

        File.WriteAllText(Path.Combine(outDir, "report.md"), log.ToString());
        File.WriteAllText(Path.Combine(outDir, "margins.csv"), gapCsv.ToString());
        var csv = new StringBuilder("set,kappa,take,group,brush_heavy,accuracy,scored_seconds,flickers\n");
        foreach (var (name, _, _) in sets)
            for (int c = 0; c < SweepKappas.Length; c++)
                for (int k = 0; k < data[name].Count; k++)
                {
                    var s = res[name][c][k]; var t = data[name][k].Take;
                    csv.AppendLine(string.Create(inv, $"{name},{SweepKappas[c]},{t.Name},{t.Group},{(heavy.Contains(t.Name) ? 1 : 0)},{s.Accuracy:0.######},{s.ScoredSeconds:0.###},{s.Flickers}"));
                }
        File.WriteAllText(Path.Combine(outDir, "per_take.csv"), csv.ToString());
        Console.WriteLine($"→ {outDir}");
        return 0;
    }
}
