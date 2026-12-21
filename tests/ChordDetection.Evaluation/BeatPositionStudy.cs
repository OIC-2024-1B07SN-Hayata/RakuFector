using System.Globalization;
using System.Text;
using System.Text.Json;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Evaluation;
using ChordDetection.Evaluation.Suite;

/// <summary>
/// Where in the bar chords change, and how much a change cost κ per beat position (案①) could gain at most.
/// Read-only study: the app and ChordDetection.Core are not changed. The Viterbi of <see cref="BeatChordViterbi.Decode"/> is
/// rerun here with a transition into each beat chosen by that beat's position in the bar (1 = downbeat), taken from the
/// reference beats (also for estimated beats: the nearest reference beat), so the bound assumes the downbeat is known.
/// With one κ for every position the path must equal the app's (checked and reported).
///   --beat-position-study [--limit N]
/// Results in eval_results/fast_change/beat_position_NNN.
/// </summary>
public static partial class GuitarSetEval
{
    private static readonly double[] StudyKappas = [0.2, 0.25, 0.333, 0.42, 0.5];
    private const double KappaNormal = 0.333, KappaFast = 0.2;

    private sealed record PosTake(SuiteTake Take, List<double[]> Probs, List<(double Start, double End)> Units, int[] Pos,
        string?[] Ref, bool[] Countable, IReadOnlyList<double> MetricBeats, double Duration, int Mismatch);

    public static int RunBeatPositionStudy(string[] args, DetectionSensitivity sensitivity)
    {
        int limit = int.TryParse(ArgOf(args, "--limit"), out int lim) ? lim : 0;
        var inv = CultureInfo.InvariantCulture;
        string outDir = NextDir(FastOut, "beat_position");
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
        var pipe = new BeatChordPipeline(options, null, DetectionProfiles.StrokeQuality(sensitivity));
        var stateLabels = pipe.States.Select(s => MajMinLabels.FromChord(s.Chord)).ToArray();
        double temperature = options.Temperature;

        // ---- per take: scores once, positions, reference per beat ----
        var data = new Dictionary<string, List<PosTake>>();
        foreach (var (name, mode, takes) in sets)
        {
            var list = new PosTake[takes.Count];
            Parallel.For(0, takes.Count, i => list[i] = Prepare(pipe, takes[i], mode, stateLabels, temperature));
            data[name] = [.. list.Where(p => p.Units.Count > 1 && p.Ref.Any(r => r is not null))];
        }

        Out("# 拍の位置（小節の何拍目か）とコードの切り替え");
        Out($"アプリの既定値（`DetectionProfiles.Beats({sensitivity})`、温度 T={temperature}）のスコアを曲ごとに1回計算し、Viterbi だけを評価ツールの中でかけ直した。アプリとコアは変えていない。");
        Out("拍の位置は正解の拍から取った（推定した拍は、半拍以内にある一番近い正解の拍の位置。見つからない拍は位置不明＝ふつうの κ）。つまり**小節の頭が分かっている前提**の値。");
        Out("正解は拍ごとに一番長く重なるラベル（メジャー／マイナー）。X・対象外の拍は数えない。");
        Out();
        Out("## 確認：κ を全拍同じにしたときの経路がアプリと同じか");
        foreach (var (name, _, _) in sets)
            Out($"- {name}: {data[name].Count} 曲、ふつうの経路とアプリ（`Decode(ふつう)`）の不一致 {data[name].Sum(p => p.Mismatch)} 拍");
        Out();

        // ---- 3. reference changes and misses by position ----
        Out("## 1. コードが変わる拍の位置（正解）と、「ふつう」「速い」が見逃した切り替え");
        Out("切り替え = 前の拍と正解のラベルが違う拍。見逃し = その拍で予測のラベルが前の拍から変わっていない。");
        foreach (var (name, _, _) in sets)
        {
            var takes = data[name];
            if (takes.Count == 0) continue;
            int bpb = takes.Max(p => p.Pos.DefaultIfEmpty(0).Max());
            var normal = takes.Select(p => PosPath(p, _ => KappaNormal, temperature)).ToList();
            var fast = takes.Select(p => PosPath(p, _ => KappaFast, temperature)).ToList();
            Out($"### {name}（{takes.Count} 曲）");
            Out("| 拍の位置 | 拍数 | 切り替え | 割合（全切り替えのうち） | その位置で変わる率 | 1拍だけのコード | ふつうの見逃し | 見逃し率 | 速いの見逃し | 見逃し率 |");
            Out("|---|---|---|---|---|---|---|---|---|---|");
            var beats = new int[bpb + 1]; var changes = new int[bpb + 1]; var single = new int[bpb + 1];
            var missN = new int[bpb + 1]; var missF = new int[bpb + 1];
            for (int k = 0; k < takes.Count; k++)
            {
                var p = takes[k];
                var ln = Labels(normal[k], stateLabels); var lf = Labels(fast[k], stateLabels);
                for (int t = 1; t < p.Units.Count; t++)
                {
                    if (p.Ref[t] is not string r || p.Ref[t - 1] is not string rp) continue;
                    int pos = p.Pos[t];
                    beats[pos]++;
                    if (r == rp) continue;
                    changes[pos]++;
                    if (t + 1 < p.Units.Count && p.Ref[t + 1] is string rn && rn != r) single[pos]++;
                    if (ln[t] == ln[t - 1]) missN[pos]++;
                    if (lf[t] == lf[t - 1]) missF[pos]++;
                }
            }
            int totalChanges = changes.Sum();
            for (int pos = 1; pos <= bpb; pos++)
                Out($"| {pos} | {beats[pos]} | {changes[pos]} | {Pct(changes[pos], totalChanges)} | {Pct(changes[pos], beats[pos])} | {single[pos]} | {missN[pos]} | {Pct(missN[pos], changes[pos])} | {missF[pos]} | {Pct(missF[pos], changes[pos])} |");
            if (beats[0] > 0)
                Out($"| 不明 | {beats[0]} | {changes[0]} | {Pct(changes[0], totalChanges)} | {Pct(changes[0], beats[0])} | {single[0]} | {missN[0]} | {Pct(missN[0], changes[0])} | {missF[0]} | {Pct(missF[0], changes[0])} |");
            Out($"| 計 | {beats.Sum()} | {totalChanges} | 100% | {Pct(totalChanges, beats.Sum())} | {single.Sum()} | {missN.Sum()} | {Pct(missN.Sum(), totalChanges)} | {missF.Sum()} | {Pct(missF.Sum(), totalChanges)} |");
            Out();
        }

        // ---- 4. κ per position: every combination, scored on every set ----
        var combos = new List<double[]>();
        foreach (var a in StudyKappas) foreach (var b in StudyKappas) foreach (var c in StudyKappas) foreach (var d in StudyKappas)
            combos.Add([KappaNormal, a, b, c, d]); // index 0 = position unknown
        var results = new Dictionary<string, SuiteScore[][]>(); // set → combo → take
        foreach (var (name, _, _) in sets)
        {
            var takes = data[name];
            var r = new SuiteScore[combos.Count][];
            for (int c = 0; c < combos.Count; c++) r[c] = new SuiteScore[takes.Count];
            Parallel.For(0, takes.Count, k =>
            {
                var p = takes[k];
                for (int c = 0; c < combos.Count; c++)
                {
                    var kap = combos[c];
                    r[c][k] = Score(p, PosPath(p, pos => kap[Math.Min(pos, 4)], temperature), stateLabels, config.Metrics);
                }
            });
            results[name] = r;
            Console.WriteLine($"  {name}: {combos.Count} 通り");
        }

        int Find(double k1, double k2, double k3, double k4) =>
            combos.FindIndex(c => c[1] == k1 && c[2] == k2 && c[3] == k3 && c[4] == k4);
        int iNormal = Find(KappaNormal, KappaNormal, KappaNormal, KappaNormal), iFast = Find(KappaFast, KappaFast, KappaFast, KappaFast);
        string gsTrue = sets[0].Name;
        var gsTakesList = data[gsTrue];
        var genres = gsTakesList.Select(p => p.Take.Group).Distinct().Order().ToList();

        double Acc(string set, int c, Func<PosTake, bool>? where = null) =>
            SuiteScore.Sum(results[set][c].Where((_, k) => where?.Invoke(data[set][k]) ?? true)).Accuracy;
        double Flick(string set, int c) => SuiteScore.Sum(results[set][c]).FlickersPerMinute;
        bool PassesGuards(string set, int c)
        {
            if (Acc(set, c) - Acc(set, iNormal) < -0.002) return false;
            foreach (var g in genres) if (Acc(set, c, p => p.Take.Group == g) - Acc(set, iNormal, p => p.Take.Group == g) < -0.01) return false;
            double f0 = Flick(set, iNormal);
            return f0 <= 0 ? Flick(set, c) <= 0 : Flick(set, c) <= 1.2 * f0;
        }
        string[] targets = [.. sets.Where(s => !s.Name.StartsWith("GuitarSet")).Select(s => s.Name)];
        double TargetGain(int c, string beatsKind) =>
            targets.Where(t => t.Contains(beatsKind)).Average(t => Acc(t, c) - Acc(t, iNormal));

        // (a) best on GuitarSet true beats; (b) best mean gain on the fast sets with the GuitarSet guards (true and estimated).
        int bestGs = Enumerable.Range(0, combos.Count).MaxBy(c => Acc(gsTrue, c));
        var guarded = Enumerable.Range(0, combos.Count).Where(c => PassesGuards(gsTrue, c) && PassesGuards(sets[1].Name, c)).ToList();
        int bestTargetTrue = guarded.Count > 0 ? guarded.MaxBy(c => TargetGain(c, "正解の拍")) : -1;
        int bestTargetEst = guarded.Count > 0 ? guarded.MaxBy(c => TargetGain(c, "推定した拍")) : -1;
        // (c) fast only on the downbeat / only off it (the simple forms of 案①)
        int fastOn1 = Find(KappaFast, KappaNormal, KappaNormal, KappaNormal), fastOn13 = Find(KappaFast, KappaNormal, KappaFast, KappaNormal);
        int slowOff = Find(KappaNormal, 0.5, 0.42, 0.5), fastOn1SlowOff = Find(KappaFast, 0.5, 0.42, 0.5);

        string K(int c) => c < 0 ? "—" : string.Join(" / ", combos[c].Skip(1).Select(v => v.ToString("0.###", inv)));
        var rows = new List<(string Label, int C)>
        {
            ("ふつう（全拍 0.333）", iNormal),
            ("速い（全拍 0.2）", iFast),
            ("1拍目だけ速い", fastOn1),
            ("1・3拍目だけ速い", fastOn13),
            ("1拍目 0.333、ほかを遅く", slowOff),
            ("1拍目だけ速い、ほかを遅く", fastOn1SlowOff),
            ("GuitarSet（正解の拍）で最良", bestGs),
            ("基準内で速いセット最良（正解の拍で選ぶ）", bestTargetTrue),
            ("基準内で速いセット最良（推定した拍で選ぶ）", bestTargetEst),
        };

        Out("## 2. 拍の位置ごとの κ（案①）の上限");
        Out($"κ を位置ごとに {string.Join("・", StudyKappas.Select(v => v.ToString("0.###", inv)))} から選んだ {combos.Count} 通りをすべて測った。");
        Out("同じデータで選んでいるので**上限（楽観的な値）**。基準 = GuitarSet 全体 −0.2pt 以内・ジャンル別 −1.0pt 以内・ちらつき 1.2 倍以内（ちらつきは GuitarSet 全曲の1拍ちらつき/分で代用。正式な基準の「ブラッシングの多い45曲」ではない）を、正解の拍と推定した拍の両方で満たすもの。");
        Out($"基準を満たした組み合わせ: {guarded.Count} / {combos.Count}");
        Out();
        Out("| 設定 | κ（1/2/3/4拍目） | " + string.Join(" | ", sets.Select(s => s.Name)) + " | GS ちらつき/分（正解の拍） | 基準 |");
        Out("|---|---|" + string.Concat(sets.Select(_ => "---|")) + "---|---|");
        foreach (var (label, c) in rows)
        {
            if (c < 0) { Out($"| {label} | — |" + string.Concat(sets.Select(_ => " — |")) + " — | — |"); continue; }
            var cells = sets.Select(s => c == iNormal ? P(Acc(s.Name, c)) : $"{P(Acc(s.Name, c))}（{D(Acc(s.Name, c) - Acc(s.Name, iNormal))}）");
            Out($"| {label} | {K(c)} | {string.Join(" | ", cells)} | {Flick(gsTrue, c):0.00} | {(guarded.Contains(c) ? "合格" : "不合格")} |");
        }
        Out();
        Out("### GuitarSet ジャンル別（正解の拍 / 推定した拍）");
        Out("| 設定 | " + string.Join(" | ", genres) + " |");
        Out("|---|" + string.Concat(genres.Select(_ => "---|")));
        foreach (var (label, c) in rows)
        {
            if (c < 0) continue;
            var cells = genres.Select(g =>
            {
                double t0 = Acc(gsTrue, c, p => p.Take.Group == g), e0 = Acc(sets[1].Name, c, p => p.Take.Group == g);
                double tn = Acc(gsTrue, iNormal, p => p.Take.Group == g), en = Acc(sets[1].Name, iNormal, p => p.Take.Group == g);
                return c == iNormal ? $"{P(t0)} / {P(e0)}" : $"{D(t0 - tn)} / {D(e0 - en)}";
            });
            Out($"| {label} | {string.Join(" | ", cells)} |");
        }
        Out();
        Out("速いセットの「速いに近づく」の目安: 速い（全拍 0.2）− ふつう の差のうち、どれだけ取れたか。");
        foreach (var t in targets)
        {
            double full = Acc(t, iFast) - Acc(t, iNormal);
            string Share(int c) => c < 0 || Math.Abs(full) < 1e-9 ? "—" : ((Acc(t, c) - Acc(t, iNormal)) / full).ToString("P0", inv);
            Out($"- {t}: 速い−ふつう {D(full)}。基準内最良（正解の拍で選ぶ）が取れた割合 {Share(bestTargetTrue)}、（推定した拍で選ぶ）{Share(bestTargetEst)}");
        }
        Out();

        // ---- 5. one-beat chords lost by ふつう: score gaps ----
        Out("## 3. 「ふつう」で消えた1拍だけのコード：点差の分布");
        Out($"1拍だけのコード = 正解で前後の拍と違うラベルの拍（前後も採点対象）。消えた = ふつうの予測がその拍で正解と違う。ブラッシング・無音の拍は除く。点差はスコア単位（T·ln(確率比)、T={temperature}）で、κ（ふつう {KappaNormal}、速い {KappaFast}）と同じ単位。");
        Out("- 「正解−ふつうの選んだコード」: その拍だけを見たときに正解のコードがどれだけ上か（正なら拍単体では正解が勝っていたのに Viterbi で消えた）。A→B→A の形では 2κ、A→B→C では κ を超えないと切り替わらない。");
        Out("- 「1位−2位」: その拍の1位と2位の差。");
        var gapCsv = new StringBuilder("set,take,time_sec,position,shape,ref,normal,fast_correct,ref_rank,gap_ref_minus_chosen,gap_top1_minus_top2\n");
        foreach (var (name, _, _) in sets)
        {
            var takes = data[name];
            if (takes.Count == 0) continue;
            var rowsGap = new List<(int Pos, bool Aba, int Rank, double RefMinusChosen, double Top12, bool FastOk)>();
            int singles = 0;
            foreach (var p in takes)
            {
                var ln = Labels(PosPath(p, _ => KappaNormal, temperature), stateLabels);
                var lf = Labels(PosPath(p, _ => KappaFast, temperature), stateLabels);
                for (int t = 1; t + 1 < p.Units.Count; t++)
                {
                    if (p.Ref[t] is not string r || p.Ref[t - 1] is not string a || p.Ref[t + 1] is not string b) continue;
                    if (r == a || r == b || !p.Countable[t]) continue;
                    singles++;
                    if (ln[t] == r) continue;
                    var pr = p.Probs[t];
                    double LabelProb(string label) => Enumerable.Range(0, pr.Length).Where(s => stateLabels[s] == label).Select(s => pr[s]).DefaultIfEmpty(0).Max();
                    double pRef = LabelProb(r), pChosen = LabelProb(ln[t]);
                    var sorted = pr.OrderDescending().ToArray();
                    int rank = 1 + pr.Count(v => v > pRef);
                    double g = temperature * Math.Log(Math.Max(pRef, 1e-12) / Math.Max(pChosen, 1e-12));
                    double top12 = temperature * Math.Log(Math.Max(sorted[0], 1e-12) / Math.Max(sorted[1], 1e-12));
                    rowsGap.Add((p.Pos[t], a == b, rank, g, top12, lf[t] == r));
                    gapCsv.AppendLine(string.Create(inv, $"{name},{p.Take.Name},{p.Units[t].Start:0.###},{p.Pos[t]},{(a == b ? "ABA" : "ABC")},{r},{ln[t]},{(lf[t] == r ? 1 : 0)},{rank},{g:0.####},{top12:0.####}"));
                }
            }
            Out($"### {name}：1拍だけのコード {singles} 拍、うちふつうで消えた {rowsGap.Count} 拍（{Pct(rowsGap.Count, singles)}）");
            if (rowsGap.Count == 0) { Out(); continue; }
            string Q(IEnumerable<double> v)
            {
                var s = v.Order().ToList();
                if (s.Count == 0) return "—";
                double At(double q) => s[(int)Math.Round(q * (s.Count - 1))];
                return string.Create(inv, $"{At(0.25):0.000} / {At(0.5):0.000} / {At(0.75):0.000}");
            }
            Out("| 区分 | 拍数 | 正解が拍単体で1位 | 2位 | 3位以下 | 正解−選んだコード（四分位 25/50/75%） | 0〜κ | κ〜2κ | 1位−2位（四分位） | 速いなら正解 |");
            Out("|---|---|---|---|---|---|---|---|---|---|");
            void Row(string label, List<(int Pos, bool Aba, int Rank, double RefMinusChosen, double Top12, bool FastOk)> g)
            {
                if (g.Count == 0) return;
                int zeroK = g.Count(x => x.RefMinusChosen > 0 && x.RefMinusChosen <= KappaNormal);
                int k2K = g.Count(x => x.RefMinusChosen > KappaNormal && x.RefMinusChosen <= 2 * KappaNormal);
                Out($"| {label} | {g.Count} | {Pct(g.Count(x => x.Rank == 1), g.Count)} | {Pct(g.Count(x => x.Rank == 2), g.Count)} | {Pct(g.Count(x => x.Rank >= 3), g.Count)} | {Q(g.Select(x => x.RefMinusChosen))} | {Pct(zeroK, g.Count)} | {Pct(k2K, g.Count)} | {Q(g.Select(x => x.Top12))} | {Pct(g.Count(x => x.FastOk), g.Count)} |");
            }
            Row("全部", rowsGap);
            Row("A→B→A（前後が同じ）", [.. rowsGap.Where(x => x.Aba)]);
            Row("A→B→C（前後が違う）", [.. rowsGap.Where(x => !x.Aba)]);
            int maxPos = rowsGap.Max(x => x.Pos);
            for (int pos = 1; pos <= maxPos; pos++) Row($"{pos}拍目", [.. rowsGap.Where(x => x.Pos == pos)]);
            Out();
        }
        Out("人工の切り貼りセット（spliced）の拍の位置は切り貼りの並びによるもので、音楽の小節とは限らない。code.wav の正解は下書き（`code.chords.draft.csv`）、拍は `code.draft.json` の格子（92 bpm ではなく 90.72 bpm、下書きのラベルがこちらに合わせてあるため）。");

        File.WriteAllText(Path.Combine(outDir, "report.md"), log.ToString());
        File.WriteAllText(Path.Combine(outDir, "one_beat_gaps.csv"), gapCsv.ToString());
        var comboCsv = new StringBuilder("k1,k2,k3,k4," + string.Join(",", sets.Select(s => s.Name.Replace(',', ' '))) + ",gs_true_flickers_per_min,guards\n");
        for (int c = 0; c < combos.Count; c++)
            comboCsv.AppendLine(string.Create(inv, $"{combos[c][1]},{combos[c][2]},{combos[c][3]},{combos[c][4]},") +
                string.Join(",", sets.Select(s => Acc(s.Name, c).ToString("0.######", inv))) + string.Create(inv, $",{Flick(gsTrue, c):0.###},{(guarded.Contains(c) ? 1 : 0)}"));
        File.WriteAllText(Path.Combine(outDir, "combos.csv"), comboCsv.ToString());
        Console.WriteLine($"→ {outDir}");
        return 0;
    }

    private static string Pct(int a, int b) => b > 0 ? ((double)a / b).ToString("P1", CultureInfo.InvariantCulture) : "—";

    /// <summary>Own recordings with draft labels, beats from &lt;name&gt;.draft.json when present (the grid the draft was snapped to).</summary>
    private static List<SuiteTake> OwnWithDraft(SuiteConfig config)
    {
        var entry = config.Datasets.First(d => d.Kind == "own");
        string dir = entry.Path ?? "datasets/own";
        var result = new List<SuiteTake>();
        foreach (var t in OwnSuiteTakes(entry, []))
        {
            var take = t;
            string draft = Path.Combine(dir, t.Name + ".chords.draft.csv");
            if (!take.HasLabels && File.Exists(draft))
                take = take with { Reference = SuiteLabels.Read(File.ReadLines(draft)).Spans, HasLabels = true };
            string grid = Path.Combine(dir, t.Name + ".draft.json");
            if (File.Exists(grid))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(grid));
                double bpm = doc.RootElement.GetProperty("bpm").GetDouble(), bar1 = doc.RootElement.GetProperty("barOneSeconds").GetDouble();
                double end = take.Reference.Count > 0 ? take.Reference.Max(r => r.End) : bar1 + 60;
                var (beats, downbeat) = GridBeats(bpm, bar1, end);
                take = take with { Beats = beats, DownbeatIndex = downbeat };
            }
            if (take.HasLabels) result.Add(take);
        }
        return result;
    }

    private static PosTake Prepare(BeatChordPipeline pipe, SuiteTake t, string mode, string[] stateLabels, double temperature)
    {
        var l = LoadSuite(t);
        var known = mode == "true" && t.Beats is { Count: > 1 } b ? BeatTimeline.FromBeatTimes(b, t.BeatsPerBar, t.DownbeatIndex) : null;
        var ctx = pipe.Prepare(l.Activations, l.Mono, l.Duration, knownBeats: known);
        var scores = pipe.Score(ctx, l.Activations, [], l.Mono, l.Duration);
        var units = scores.Features.Select(f => (f.Start, f.End)).ToList();
        var refBeats = t.Beats ?? [];

        // Position of each unit: the nearest reference beat within half a beat.
        var pos = new int[units.Count];
        for (int i = 0; i < units.Count; i++)
        {
            if (refBeats.Count < 2) break;
            double s = units[i].Start;
            int j = NearestIndex(refBeats, s);
            double len = j + 1 < refBeats.Count ? refBeats[j + 1] - refBeats[j] : refBeats[j] - refBeats[j - 1];
            if (Math.Abs(refBeats[j] - s) > 0.5 * len) continue;
            pos[i] = ((j - t.DownbeatIndex) % t.BeatsPerBar + t.BeatsPerBar) % t.BeatsPerBar + 1;
        }
        var refs = t.Reference.Where(r => r.End > r.Start).ToList();
        var refLabels = units.Select(u => SuiteMetrics.MajorityLabel(refs, u.Start, u.End)).ToArray();
        var countable = scores.Features.Select(f => !f.IsBrushing && !f.IsSilent).ToArray();

        // The app's path with ふつう, to check that the Viterbi here is the same.
        var app = pipe.Decode(scores, ChangeSpeed.Normal);
        var mine = PosPath(new PosTake(t, scores.StateProbabilities, units, pos, refLabels, countable, [], l.Duration, 0), _ => KappaNormal, temperature);
        int mismatch = app.BeatRows is { } rows ? rows.Where((r, i) => i < mine.Length && r.FinalChord != pipe.States[mine[i]].Name).Count() : -1;
        var metricBeats = t.Beats is { Count: > 1 } ? t.Beats : ctx.Beats.Beats;
        return new PosTake(t, scores.StateProbabilities, units, pos, refLabels, countable, metricBeats, l.Duration, mismatch);
    }

    private static int NearestIndex(IReadOnlyList<double> sorted, double x)
    {
        int lo = 0, hi = sorted.Count - 1;
        while (lo < hi)
        {
            int mid = (lo + hi) / 2;
            if (sorted[mid] < x) lo = mid + 1; else hi = mid;
        }
        return lo > 0 && Math.Abs(sorted[lo - 1] - x) <= Math.Abs(sorted[lo] - x) ? lo - 1 : lo;
    }

    /// <summary>
    /// <see cref="BeatChordViterbi.Decode"/> (no key, every state) with the transition into beat t from κ of t's position;
    /// same start, same tie rule.
    /// </summary>
    private static int[] PosPath(PosTake p, Func<int, double> kappaOfPos, double temperature)
    {
        var probs = p.Probs;
        int n = probs.Count;
        if (n == 0) return [];
        int s = probs[0].Length;
        var delta = new double[s];
        var next = new double[s];
        var back = new int[n, s];
        static double Log(double v) => Math.Log(Math.Max(v, 1e-12));
        for (int j = 0; j < s; j++) delta[j] = Math.Log(1.0 / s) + Log(probs[0][j]);
        for (int t = 1; t < n; t++)
        {
            double stay = ChangeSpeeds.StayFor(temperature, kappaOfPos(p.Pos[t]), s);
            double logStay = Math.Log(stay), logOther = Math.Log((1 - stay) / (s - 1));
            for (int j = 0; j < s; j++)
            {
                double best = double.NegativeInfinity;
                int arg = 0;
                for (int i = 0; i < s; i++)
                {
                    double v = delta[i] + (i == j ? logStay : logOther);
                    if (v > best + 1e-9 || (v > best - 1e-9 && i != j && arg == j)) { best = v; arg = i; }
                }
                next[j] = best + Log(probs[t][j]);
                back[t, j] = arg;
            }
            (delta, next) = (next, delta);
        }
        var path = new int[n];
        path[n - 1] = Array.IndexOf(delta, delta.Max());
        for (int t = n - 1; t > 0; t--) path[t - 1] = back[t, path[t]];
        return path;
    }

    private static string[] Labels(int[] path, string[] stateLabels) => [.. path.Select(i => stateLabels[i])];

    private static SuiteScore Score(PosTake p, int[] path, string[] stateLabels, MetricOptions metrics)
    {
        var spans = new List<PredSpan>();
        int from = 0;
        for (int i = 1; i <= path.Length; i++)
        {
            if (i < path.Length && stateLabels[path[i]] == stateLabels[path[from]]) continue;
            spans.Add(new PredSpan(p.Units[from].Start, p.Units[i - 1].End, stateLabels[path[from]], null));
            from = i;
        }
        return SuiteMetrics.Measure(p.Take.Reference, spans, p.MetricBeats, p.Duration, metrics);
    }
}
