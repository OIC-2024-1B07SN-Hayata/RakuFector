using System.Diagnostics;
using System.Globalization;
using System.Text;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Evaluation;
using ChordDetection.Evaluation.Suite;

/// <summary>
/// 案③: the main display stays ふつう; the beats where 速い shows another chord become "経過コードの候補".
/// Per take the scores are computed once and decoded with ふつう and 速い through the app's own path
/// (<see cref="BeatChordPipeline.Decode(BeatScores, ChangeSpeed)"/>, which <see cref="ChordDetectionService.Redecode"/> calls).
/// Reported: candidates per minute, how often the candidate is the reference chord, and the same when only candidates whose
/// local margin m = T·ln(p(candidate) / p(ふつうの chord)) on that beat is at least θ are kept; also the time of the extra decode.
/// Read-only: the app and ChordDetection.Core are not changed.
///   --candidate-study [--limit N]
/// Results in eval_results/fast_change/candidates_NNN.
/// </summary>
public static partial class GuitarSetEval
{
    private static readonly double[] CandidateThetas = [double.NegativeInfinity, 0, 0.2, 0.333];

    private sealed record CandBeat(double Start, double End, string Normal, string Fast, string? Ref, double M);

    private sealed record CandTake(SuiteTake Take, List<CandBeat> Beats, double Minutes, double NormalAccuracy, double FastDecodeMs,
        double ScoredSeconds, double NormalCorrectSeconds);

    public static int RunCandidateStudy(string[] args, DetectionSensitivity sensitivity)
    {
        int limit = int.TryParse(ArgOf(args, "--limit"), out int lim) ? lim : 0;
        var inv = CultureInfo.InvariantCulture;
        string outDir = NextDir(FastOut, "candidates");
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
        var strokes = DetectionProfiles.StrokeQuality(sensitivity);
        var pipe = new BeatChordPipeline(options, null, strokes);
        double T = options.Temperature;
        var stateIndex = pipe.States.Select((s, i) => (s.Name, i)).ToDictionary(x => x.Name, x => x.i);
        var majMinOf = pipe.States.ToDictionary(s => s.Name, s => MajMinLabels.FromChord(s.Chord));
        string Label(string stateName) => majMinOf[stateName];

        var extra = ExtraShares(gs, gsTakes, SuiteBase(sensitivity), strokes);
        double cut = extra.Values.Order().ElementAt((int)Math.Floor(extra.Count * 0.75));
        var heavy = extra.Where(e => e.Value >= cut).Select(e => e.Key).ToHashSet();

        var data = new Dictionary<string, List<CandTake>>();
        foreach (var (name, mode, takes) in sets)
        {
            var list = new CandTake[takes.Count];
            // One take at a time inside: the decode time is measured without other takes competing for the same core.
            Parallel.For(0, takes.Count, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, i =>
            {
                var t = takes[i];
                var l = LoadSuite(t);
                var known = mode == "true" && t.Beats is { Count: > 1 } b ? BeatTimeline.FromBeatTimes(b, t.BeatsPerBar, t.DownbeatIndex) : null;
                var ctx = pipe.Prepare(l.Activations, l.Mono, l.Duration, knownBeats: known);
                var scores = pipe.Score(ctx, l.Activations, [], l.Mono, l.Duration);
                var normal = pipe.Decode(scores, ChangeSpeed.Normal);
                pipe.Decode(scores, ChangeSpeed.Fast); // warm-up
                var sw = Stopwatch.StartNew();
                var fast = pipe.Decode(scores, ChangeSpeed.Fast);
                sw.Stop();
                var refs = t.Reference.Where(r => r.End > r.Start).ToList();
                var nRows = normal.BeatRows!; var fRows = fast.BeatRows!;
                var beats = new List<CandBeat>();
                for (int u = 0; u < nRows.Count; u++)
                {
                    string n = nRows[u].FinalChord, f = fRows[u].FinalChord;
                    double m = 0;
                    if (n != f)
                    {
                        var p = scores.StateProbabilities[u];
                        m = T * Math.Log(Math.Max(p[stateIndex[f]], 1e-12) / Math.Max(p[stateIndex[n]], 1e-12));
                    }
                    beats.Add(new CandBeat(nRows[u].Start, nRows[u].End, Label(n), Label(f), SuiteMetrics.MajorityLabel(refs, nRows[u].Start, nRows[u].End), m));
                }
                var simplifier = new ChordDetection.Core.Chords.ChordSimplifier();
                var metricBeats = t.Beats is { Count: > 1 } ? t.Beats : ctx.Beats.Beats;
                var sc = SuiteMetrics.Measure(t.Reference, normal.Chords.Select(c => PredOf(simplifier, c, false)).ToList(), metricBeats, l.Duration, config.Metrics);
                list[i] = new CandTake(t, beats, l.Duration / 60, sc.Accuracy, sw.Elapsed.TotalMilliseconds, sc.ScoredSeconds, sc.CorrectSeconds);
            });
            data[name] = [.. list];
            Console.WriteLine($"  {name}: {list.Length} 曲");
        }

        Out("# 案③：「速い」で別のコードになる拍を「経過コードの候補」にした場合");
        Out($"アプリの既定値（`DetectionProfiles.Beats({sensitivity})`、T={T}）。曲ごとにスコアを1回計算し、アプリと同じ `BeatChordPipeline.Decode(scores, ふつう / 速い)`（`ChordDetectionService.Redecode` の中身）で2通りに決めた。アプリとコアは変えていない。");
        Out("- 候補 = 「速い」の表示が「ふつう」と違う拍が続いたまとまり（同じ候補コードが続く拍を1個と数える）。拍単位の値も併記。");
        Out("- 当たり = 候補のコードが、その拍の正解（メジャー／マイナー、一番長く重なるラベル）と同じ。正解が X・対象外の拍は当たり外れの分母から除く。");
        Out("- 拾えた割合 = ふつうが間違えている拍（正解あり）のうち、候補が正解のコードを出した拍の割合。");
        Out($"- 点差 m = その拍の T·ln(p(候補) ÷ p(ふつうのコード))。θ 以上の拍だけを候補にした場合も出す（−∞ = 絞らない）。");
        Out($"- ブラッシングの多い曲: {heavy.Count} 曲（presets_001 と同じ選び方）。");
        Out();

        // Check: ふつう here equals the earlier runs (oracle_001 / kappa_sweep_001: GuitarSet 81.4% / 78.4%).
        foreach (var (name, _, _) in sets.Take(2))
        {
            var d = data[name];
            Out($"- 確認：{name} のふつうの正解率 {P(d.Sum(x => x.NormalCorrectSeconds) / d.Sum(x => x.ScoredSeconds))}（kappa_sweep_001 では 正解の拍 81.4%、推定した拍 78.4%）");
        }
        Out();

        // Decode time.
        var times = sets.SelectMany(s => data[s.Name]).Select(x => (x.FastDecodeMs, x.Minutes)).ToList();
        var perMin = times.Where(x => x.Minutes > 0).Select(x => x.FastDecodeMs / x.Minutes).Order().ToList();
        Out("## 処理時間（「速い」の Viterbi を1回追加でかける分）");
        Out(string.Create(inv, $"- 1曲あたり: 中央値 {Median([.. times.Select(x => x.FastDecodeMs)]):0.0} ms、最大 {times.Max(x => x.FastDecodeMs):0.0} ms（{times.Count} 曲、曲の長さ 中央値 {Median([.. times.Select(x => x.Minutes)]) * 60:0} 秒）"));
        Out(string.Create(inv, $"- 曲1分あたり: 中央値 {perMin[perMin.Count / 2]:0.0} ms、最大 {perMin[^1]:0.0} ms"));
        Out("- 解析（Basic Pitch など）は追加しない。「ふつう」の結果は今のアプリが持っているので、追加は「速い」の1回だけ。");
        Out();

        // Rows: GuitarSet by genre and the heavy ones, then the other sets.
        var groups = new List<(string Label, string Set, Func<CandTake, bool> Where)>();
        foreach (var (name, _, _) in sets)
        {
            if (name.StartsWith("GuitarSet"))
            {
                groups.Add(($"{name} 全体", name, _ => true));
                foreach (var g in data[name].Select(x => x.Take.Group).Distinct().Order()) groups.Add(($"{name} {g}", name, x => x.Take.Group == g));
                groups.Add(($"{name} ブラッシングの多い45曲", name, x => heavy.Contains(x.Take.Name)));
            }
            else groups.Add((name, name, _ => true));
        }

        var csv = new StringBuilder("group,theta,songs,minutes,candidates,candidates_per_min,candidate_beats,scored_candidate_beats,hits,precision,normal_wrong_beats,recovered,recovery\n");
        foreach (var th in CandidateThetas)
        {
            string thLabel = double.IsNegativeInfinity(th) ? "−∞（絞らない）" : th.ToString("0.###", inv);
            Out($"## θ = {thLabel}");
            Out("| 範囲 | 曲数 | 候補/分 | 候補の数 | 候補の拍 | 当たり（拍） | 当たり（候補の数） | 拾えた割合 |");
            Out("|---|---|---|---|---|---|---|---|");
            foreach (var (label, set, where) in groups)
            {
                var takes = data[set].Where(where).ToList();
                if (takes.Count == 0) continue;
                int cands = 0, candHits = 0, candScored = 0, beatsN = 0, beatsScored = 0, hits = 0, wrong = 0, recovered = 0;
                double minutes = takes.Sum(x => x.Minutes);
                foreach (var tk in takes)
                {
                    var bs = tk.Beats;
                    bool Kept(CandBeat x) => x.Normal != x.Fast && x.M >= th;
                    for (int u = 0; u < bs.Count; u++)
                    {
                        var x = bs[u];
                        if (x.Ref is not null && x.Normal != x.Ref) { wrong++; if (Kept(x) && x.Fast == x.Ref) recovered++; }
                        if (!Kept(x)) continue;
                        beatsN++;
                        if (x.Ref is not null) { beatsScored++; if (x.Fast == x.Ref) hits++; }
                        if (u == 0 || !Kept(bs[u - 1]) || bs[u - 1].Fast != x.Fast)
                        {
                            // A new candidate: right when most of its scored beats are right.
                            cands++;
                            int v = u, s = 0, r = 0;
                            while (v < bs.Count && Kept(bs[v]) && bs[v].Fast == x.Fast) { if (bs[v].Ref is not null) { s++; if (bs[v].Fast == bs[v].Ref) r++; } v++; }
                            if (s > 0) { candScored++; if (2 * r > s) candHits++; }
                        }
                    }
                }
                Out(string.Create(inv, $"| {label} | {takes.Count} | {(minutes > 0 ? cands / minutes : 0):0.0} | {cands} | {beatsN} | {Pct(hits, beatsScored)}（{hits}/{beatsScored}） | {Pct(candHits, candScored)} | {Pct(recovered, wrong)}（{recovered}/{wrong}） |"));
                csv.AppendLine(string.Create(inv, $"{label},{(double.IsNegativeInfinity(th) ? "none" : th.ToString(inv))},{takes.Count},{minutes:0.###},{cands},{(minutes > 0 ? cands / minutes : 0):0.###},{beatsN},{beatsScored},{hits},{(beatsScored > 0 ? (double)hits / beatsScored : double.NaN):0.####},{wrong},{recovered},{(wrong > 0 ? (double)recovered / wrong : double.NaN):0.####}"));
            }
            Out();
        }
        Out("spliced は合成の切り貼りで参考扱い。code.wav の正解は下書き。");

        File.WriteAllText(Path.Combine(outDir, "report.md"), log.ToString());
        File.WriteAllText(Path.Combine(outDir, "summary.csv"), csv.ToString());
        var beatsCsv = new StringBuilder("set,take,start_sec,end_sec,normal,fast,ref,m\n");
        foreach (var (name, _, _) in sets)
            foreach (var tk in data[name])
                foreach (var x in tk.Beats.Where(x => x.Normal != x.Fast))
                    beatsCsv.AppendLine(string.Create(inv, $"{name},{tk.Take.Name},{x.Start:0.###},{x.End:0.###},{x.Normal},{x.Fast},{x.Ref ?? "X"},{x.M:0.####}"));
        File.WriteAllText(Path.Combine(outDir, "candidate_beats.csv"), beatsCsv.ToString());
        Console.WriteLine($"→ {outDir}");
        return 0;
    }
}
