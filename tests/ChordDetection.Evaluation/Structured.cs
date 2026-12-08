using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Evaluation;
using ChordDetection.Core.Models;
using ChordDetection.Evaluation.Suite;
using ChordDetection.Infrastructure.BasicPitch;

/// <summary>
/// The main line of the structured rework (decided in docs/debates/2026-12-08-1348-…): stage 0 baseline, stage 1 B(i)
/// (7th chords summed into the 25 classes before the Viterbi), stage 2 bass bonus on the chord tones, stage 3 a fixed-κ grid.
/// Only the evaluation tool and options that are off by default; the app's results do not change.
///   --structured [--out eval_results/structured] [--sources hex,mic] [--limit N]
/// GuitarSet _comp, every player (players are the folds of the cross-validation), recommended values, annotated beats for the
/// pass rules (estimated beats reported too). Results in a new run_NNN folder, never overwriting an earlier one.
/// </summary>
public static partial class GuitarSetEval
{
    /// <summary>Per take and setting: the seconds of each outcome and the change counts.</summary>
    private sealed record StakeScore(string Name, string Player, string Genre, double Duration, double Scored, double Correct,
        double Quality, double Root, double Missed, double Wrongful, double Other, double Fifth, int Pred, int Ref, string Hash)
    {
        public double Accuracy => Scored > 0 ? Correct / Scored : double.NaN;
    }

    /// <summary>Sums over takes (time weighted).</summary>
    private sealed record Agg(double Scored, double Correct, double Quality, double Root, double Fifth, int Pred, int Ref, double Minutes, int Takes)
    {
        public double Accuracy => Scored > 0 ? Correct / Scored : double.NaN;
        public double RootAccuracy => Scored > 0 ? (Correct + Quality) / Scored : double.NaN;
        public double QualityShare => Scored > 0 ? Quality / Scored : double.NaN;
        public double FifthShare => Scored > 0 ? Fifth / Scored : double.NaN;
        public double Ratio => Ref > 0 ? (double)Pred / Ref : double.NaN;
        public double PredPerMinute => Minutes > 0 ? Pred / Minutes : 0;
        public double RefPerMinute => Minutes > 0 ? Ref / Minutes : 0;

        public static Agg Of(IEnumerable<StakeScore> s)
        {
            var l = s.ToList();
            return new Agg(l.Sum(x => x.Scored), l.Sum(x => x.Correct), l.Sum(x => x.Quality), l.Sum(x => x.Root), l.Sum(x => x.Fifth),
                l.Sum(x => x.Pred), l.Sum(x => x.Ref), l.Sum(x => x.Duration) / 60, l.Count);
        }
    }

    private const string Funk = "Funk";
    private static readonly string[] Genres = ["Bossa Nova", Funk, "Jazz", "Rock", "Singer-Songwriter"];
    private static readonly string[] Players = ["00", "01", "02", "03", "04", "05"];

    public static int RunStructured(string[] args, DetectionSensitivity sensitivity)
    {
        string? Arg(string name) => ArgOf(args, name);
        string outRoot = Arg("--out") ?? "eval_results/structured";
        var sources = (Arg("--sources") ?? "hex,mic").Split(',', StringSplitOptions.RemoveEmptyEntries);
        int limit = int.TryParse(Arg("--limit"), out int lim) ? lim : 0;
        string dir = NextDir(outRoot, "run");
        var log = new StringBuilder();
        void Out(string s = "") { Console.WriteLine(s); log.AppendLine(s); }
        var inv = CultureInfo.InvariantCulture;

        var config = SuiteConfig.Load(DefaultSuiteConfig);
        var t0 = config.Thresholds;
        var strokes = DetectionProfiles.StrokeQuality(sensitivity);
        var baseline = SuiteBase(sensitivity);                                    // recommended values, fixed stay 0.97
        var appDefault = DetectionProfiles.BeatsLegacy(sensitivity) with { Stay = StayMode.Fixed };
        var bOne = baseline with { SeventhChords = true, ExtraStates = ExtraStateMode.SumThenViterbi };

        // ---------- data: GuitarSet hex and mic, own recording ----------
        string root = config.GuitarSetRoot, annotationDir = Path.Combine(root, "annotation");
        var data = new Dictionary<string, (List<Take> Takes, string Cache)>();
        foreach (var src in sources)
        {
            (string audioDir, bool hex, string suffix, string cache) = src switch
            {
                "hex" => (Path.Combine(root, "audio_hex-pickup_original"), true, "_hex.wav", Path.Combine(root, "cache")),
                "mic" => (Path.Combine(root, "audio_mono-mic"), false, "_mic.wav", Path.Combine(root, "cache_mic")),
                _ => throw new ArgumentException($"source {src}: hex / mic"),
            };
            if (!Directory.Exists(audioDir)) { Out($"{src}: {audioDir} がないので外した"); continue; }
            var takes = Convert(root, annotationDir, audioDir, hex, suffix);
            if (limit > 0) takes = [.. takes.GroupBy(t => t.Player).SelectMany(g => g.Take(limit))];
            using (var model = new BasicPitchModel()) EnsureCache(takes, model, cache);
            data[src] = (takes, cache);
        }
        var notes = new List<string>();
        var own = OwnSuiteTakes(config.Datasets.First(d => d.Kind == "own"), notes);
        EnsureSuiteCache(own);

        // Every take of a source with every setting, annotated ("true") and estimated ("est") beats.
        Dictionary<string, Dictionary<string, StakeScore[]>> Evaluate(string src, IReadOnlyDictionary<string, BeatChordOptions> settings, string label)
        {
            var (takes, cache) = data[src];
            var result = new Dictionary<string, Dictionary<string, StakeScore[]>>();
            foreach (var mode in new[] { "true", "est" })
                result[mode] = settings.Keys.ToDictionary(k => k, _ => new StakeScore[takes.Count]);
            var prepare = new BeatChordPipeline(baseline, null, strokes);
            var pipelines = settings.ToDictionary(p => p.Key, p => new BeatChordPipeline(p.Value, null, strokes));
            int done = 0;
            var started = DateTime.Now;
            Parallel.For(0, takes.Count, i =>
            {
                var l = LoadOne(takes[i], cache);
                string genre = Describe(l.Take.Name).Style;
                foreach (var mode in new[] { "true", "est" })
                {
                    var ctx = prepare.Prepare(l.Activations, l.Mono, l.Duration, knownBeats: mode == "true" ? l.TrueBeats : null);
                    foreach (var (key, p) in pipelines)
                    {
                        var a = p.Decide(ctx, l.Activations, [], l.Mono, l.Duration);
                        result[mode][key][i] = Score(l.Take, genre, l.Duration, a);
                    }
                }
                int n = Interlocked.Increment(ref done);
                if (n % 45 == 0 || n == takes.Count) Console.WriteLine($"  {src} {label}: {n}/{takes.Count} 曲（{settings.Count} 通り、{(DateTime.Now - started).TotalSeconds:0} 秒）");
            });
            return result;
        }

        // Paired comparison of two settings on the same takes (annotated beats).
        (double Overall, double Low, double High, Dictionary<string, double> Genre, double FunkDiff) Compare(StakeScore[] cand, StakeScore[] basis, Func<StakeScore, bool>? use = null)
        {
            use ??= _ => true;
            var idx = Enumerable.Range(0, cand.Length).Where(i => use(basis[i]) && basis[i].Scored > 0).ToList();
            var diffs = idx.Select(i => cand[i].Accuracy - basis[i].Accuracy).ToList();
            var ci = Verdict.BootstrapMeanInterval(diffs, t0.BootstrapResamples, t0.BootstrapSeed, t0.BootstrapLevel);
            double overall = Agg.Of(idx.Select(i => cand[i])).Accuracy - Agg.Of(idx.Select(i => basis[i])).Accuracy;
            var genre = Genres.ToDictionary(g => g, g =>
            {
                var gi = idx.Where(i => basis[i].Genre == g).ToList();
                return gi.Count == 0 ? double.NaN : Agg.Of(gi.Select(i => cand[i])).Accuracy - Agg.Of(gi.Select(i => basis[i])).Accuracy;
            });
            return (overall, ci.Low, ci.High, genre, genre[Funk]);
        }

        bool Guard((double Overall, double Low, double High, Dictionary<string, double> Genre, double FunkDiff) c, out string why)
        {
            var fails = new List<string>();
            if (c.Overall < -t0.GuitarSetMaxOverallLossPt / 100 - 1e-12) fails.Add($"全体 {D(c.Overall)} pt < −{t0.GuitarSetMaxOverallLossPt}");
            foreach (var (g, v) in c.Genre) if (v < -t0.GuitarSetMaxGenreLossPt / 100 - 1e-12) fails.Add($"{g} {D(v)} pt < −{t0.GuitarSetMaxGenreLossPt}");
            why = fails.Count == 0 ? "守りを通る" : string.Join("、", fails);
            return fails.Count == 0;
        }

        void Table(string title, IReadOnlyDictionary<string, StakeScore[]> res, IEnumerable<string> keys)
        {
            Out($"#### {title}");
            Out("| 設定 | 正解率 | ルート正解率 | 長短だけ違う | 5度上のルート | 切り替え 予測/分 | 正解/分 | 比 | Funk 正解率 | Funk 比 |");
            Out("|---|---|---|---|---|---|---|---|---|---|");
            foreach (var k in keys)
            {
                var a = Agg.Of(res[k]);
                var f = Agg.Of(res[k].Where(x => x.Genre == Funk));
                Out($"| {k} | {P(a.Accuracy)} | {P(a.RootAccuracy)} | {P(a.QualityShare)} | {P(a.FifthShare)} | {a.PredPerMinute:0.0} | {a.RefPerMinute:0.0} | {R(a.Ratio)} | {P(f.Accuracy)} | {R(f.Ratio)} |");
            }
            Out();
        }

        void Breakdown(string title, StakeScore[] s)
        {
            Out($"#### {title}：ジャンル別・演奏者別");
            Out("| 区分 | 曲数 | 正解率 | 長短だけ違う | 5度上のルート | 予測/分 | 正解/分 | 比 |");
            Out("|---|---|---|---|---|---|---|---|");
            foreach (var g in Genres) Row(g, s.Where(x => x.Genre == g));
            foreach (var p in Players) Row("演奏者 " + p, s.Where(x => x.Player == p));
            Row("全体", s);
            Out();
            void Row(string name, IEnumerable<StakeScore> part)
            {
                var a = Agg.Of(part);
                if (a.Takes == 0) return;
                Out($"| {name} | {a.Takes} | {P(a.Accuracy)} | {P(a.QualityShare)} | {P(a.FifthShare)} | {a.PredPerMinute:0.0} | {a.RefPerMinute:0.0} | {R(a.Ratio)} |");
            }
        }

        void Diff(string title, StakeScore[] cand, StakeScore[] basis)
        {
            var c = Compare(cand, basis);
            Guard(c, out var why);
            Out($"- {title}: 全体 {D(c.Overall)} pt（曲ごとの差の95%区間 [{D(c.Low)}, {D(c.High)}]）、"
                + string.Join("、", c.Genre.Select(g => $"{g.Key} {D(g.Value)}")) + $" → {why}");
        }

        Out("# コード判定の本線（段階0〜3）");
        Out($"設定の土台: 推奨値 {Recommended}（stay 固定）。κ = {ChangeSpeeds.KappaOf(baseline.Temperature, baseline.SelfTransition):0.###}。アプリの既定値（参考）: "
            + string.Create(inv, $"s={appDefault.HarmonicDecay} bass={appDefault.BassRootBonus} temp={appDefault.Temperature} stay={appDefault.SelfTransition}、κ = {ChangeSpeeds.KappaOf(appDefault.Temperature, appDefault.SelfTransition):0.###}"));
        Out("合否は GuitarSet _comp 全180曲・正解の拍で判定（守り: 全体（時間の重み付き）≥ −0.5pt、各ジャンル ≥ −1.0pt。曲ごとの差の95%区間は参考、"
            + "直前の段階と段階0の両方に対して）。推定した拍の値は参考。マイク録音は「悪化しない（守り）」で判定。");
        Out($"データ: {string.Join("、", data.Select(d => $"{d.Key} {d.Value.Takes.Count} 曲"))}");
        Out();

        // ---------- stage 0 + stage 1 ----------
        var s01 = new Dictionary<string, BeatChordOptions> { ["0 基準（推奨値）"] = baseline, ["0 参考（アプリ既定値）"] = appDefault, ["1 B(i)"] = bOne };
        var res01 = data.Keys.ToDictionary(s => s, s => Evaluate(s, s01, "段階0・1"));

        Out("## 段階0：基点の測り直し");
        foreach (var (src, r) in res01)
        {
            foreach (var mode in new[] { "true", "est" })
                Table($"{src}・{BeatName(mode)}", r[mode], ["0 基準（推奨値）", "0 参考（アプリ既定値）"]);
            Breakdown($"{src}・正解の拍・推奨値", r["true"]["0 基準（推奨値）"]);
            // Old-path fingerprint: the chord sequences of the baseline, saved once and checked on every later run.
            string hashFile = Path.Combine(outRoot, $"baseline_hashes_{src}.txt");
            var lines = r["true"]["0 基準（推奨値）"].Select(x => $"{x.Name},{x.Hash}").ToList();
            if (!File.Exists(hashFile)) { File.WriteAllLines(hashFile, lines); Out($"- 旧経路のコード列のハッシュを保存した: {hashFile}（{lines.Count} 曲）"); }
            else
            {
                var saved = File.ReadAllLines(hashFile).ToHashSet();
                int changed = lines.Count(l => !saved.Contains(l));
                Out(changed == 0 ? $"- 旧経路のコード列: 保存したハッシュと全 {lines.Count} 曲で一致" : $"- **旧経路のコード列が {changed} 曲で保存したハッシュと違う**（{hashFile}）");
            }
            Out();
        }
        var baseRatio = data.Keys.ToDictionary(s => s, s => Agg.Of(res01[s]["true"]["0 基準（推奨値）"]).Ratio);
        var baseFunkRatio = data.Keys.ToDictionary(s => s, s => Agg.Of(res01[s]["true"]["0 基準（推奨値）"].Where(x => x.Genre == Funk)).Ratio);

        Out("## 段階1：B(i)（7th 系を25クラスに合計してから Viterbi）");
        var scorerB = new BeatChordScorer(bOne);
        Out($"- Viterbi の状態数: {scorerB.OutputStates.Count}（内部の状態 {scorerB.States.Count}）、κ = {ChangeSpeeds.KappaOf(bOne.Temperature, bOne.SelfTransition, scorerB.OutputStates.Count):0.###}（変わらない）");
        bool stage1 = true;
        foreach (var (src, r) in res01)
        {
            var c = Compare(r["true"]["1 B(i)"], r["true"]["0 基準（推奨値）"]);
            var a = Agg.Of(r["true"]["1 B(i)"]);
            var b = Agg.Of(r["true"]["0 基準（推奨値）"]);
            var fa = Agg.Of(r["true"]["1 B(i)"].Where(x => x.Genre == Funk));
            bool guard = Guard(c, out var why);
            var fails = new List<string>();
            if (!guard) fails.Add(why);
            if (src == "hex")
            {
                if (c.Overall < 0.009) fails.Add($"全体 {D(c.Overall)} pt < +0.9（D2(b) を再現できていない）");
                if (c.FunkDiff < 0.010) fails.Add($"Funk {D(c.FunkDiff)} pt < +1.0（D2(b) を再現できていない）");
                if (a.Ratio > 1.30) fails.Add($"切り替え比 {R(a.Ratio)} > 1.30");
                if (fa.Ratio > 1.63) fails.Add($"Funk の切り替え比 {R(fa.Ratio)} > 1.63");
            }
            string warn = a.QualityShare - b.QualityShare > 0.01 ? $"（警告: 長短だけ違う割合が {D(a.QualityShare - b.QualityShare)} pt 増えた）" : "";
            Diff($"{src} B(i) − 基準", r["true"]["1 B(i)"], r["true"]["0 基準（推奨値）"]);
            Out($"  - 判定（{src}）: {(fails.Count == 0 ? "合格" : "不合格: " + string.Join("、", fails))}{warn}");
            if (fails.Count > 0) stage1 = false;
        }
        Out($"- **段階1の結論: {(stage1 ? "採用（以降の土台を B(i) にする）" : "不採用（以降の土台は基準のまま）")}**");
        Out();
        var base2 = stage1 ? bOne : baseline;
        string base2Key = stage1 ? "1 B(i)" : "0 基準（推奨値）";

        // ---------- stage 2: bass bonus on the chord tones ----------
        Out("## 段階2：低音の構成音加点（ルート 1 ＞ 5度 ＞ 3度）");
        (double Fifth, double Third)[] weights = [(0.5, 0.25), (0.3, 0.1), (0.7, 0.4)];
        var s2 = new Dictionary<string, BeatChordOptions> { [base2Key] = base2 };
        foreach (var (f, th) in weights)
            s2[string.Create(inv, $"2 加点 5度{f} 3度{th}")] = base2 with { BassBonus = BassBonusMode.ChordTones, BassFifthWeight = f, BassThirdWeight = th };
        s2["2 参考: 基準＋加点 5度0.5 3度0.25"] = baseline with { BassBonus = BassBonusMode.ChordTones };
        var res2 = data.Keys.ToDictionary(s => s, s => Evaluate(s, s2, "段階2"));
        var variants2 = s2.Keys.Where(k => k.StartsWith("2 加点")).ToList();
        foreach (var (src, r) in res2) Table($"{src}・正解の拍", r["true"], s2.Keys);
        // Weights chosen per fold: each player judged with the weights that were best on the other five.
        var cv2 = data.Keys.ToDictionary(s => s, s => CvChoose(res2[s]["true"], variants2, data[s].Takes));
        bool stage2 = true;
        foreach (var src in data.Keys)
        {
            var (cvScores, chosen) = cv2[src];
            Out($"- {src}: 交差検証で選んだ重み: {string.Join(" / ", chosen.Select(c => $"{c.Key}→{c.Value[2..]}"))}");
            var basis = res2[src]["true"][base2Key];
            var c = Compare(cvScores, basis);
            var cum = Compare(cvScores, res01[src]["true"]["0 基準（推奨値）"]);
            var fails = new List<string>();
            if (!Guard(c, out var why)) fails.Add("直前比: " + why);
            if (!Guard(cum, out var why2)) fails.Add("段階0比: " + why2);
            var a = Agg.Of(cvScores); var b = Agg.Of(basis);
            var fa = Agg.Of(cvScores.Where(x => x.Genre == Funk)); var fb = Agg.Of(basis.Where(x => x.Genre == Funk));
            if (a.FifthShare - b.FifthShare > 0.01) fails.Add($"5度上のルートの割合 {D(a.FifthShare - b.FifthShare)} pt > +1.0");
            if (fa.FifthShare - fb.FifthShare > 0.01) fails.Add($"Funk の5度上のルートの割合 {D(fa.FifthShare - fb.FifthShare)} pt > +1.0");
            if (src == "hex" && c.Overall < 0.003 && c.FunkDiff < 0.010) fails.Add($"改善が足りない（全体 {D(c.Overall)} < +0.3、Funk {D(c.FunkDiff)} < +1.0）");
            Diff($"{src} 交差検証の加点 − {base2Key}", cvScores, basis);
            Out($"  - 5度上のルートの割合: {P(b.FifthShare)} → {P(a.FifthShare)}（Funk {P(fb.FifthShare)} → {P(fa.FifthShare)}）");
            Out($"  - 判定（{src}）: {(fails.Count == 0 ? "合格" : "不合格: " + string.Join("、", fails))}");
            if (fails.Count > 0) stage2 = false;
        }
        // The weights for the next stage: the best on all players (hex), only when stage 2 passed.
        string best2 = variants2.OrderByDescending(k => Agg.Of(res2[data.Keys.First()]["true"][k]).Accuracy).First();
        Out($"- **段階2の結論: {(stage2 ? $"採用（全員で選んだ重み: {best2[2..]}）" : "不採用（フラグは無効のまま）")}**");
        Out();
        var base3 = stage2 ? s2[best2] : base2;
        string base3Name = stage2 ? best2 : base2Key;

        // ---------- stage 3: fixed-κ grid ----------
        Out("## 段階3：固定 κ のグリッド（温度 0.05、stay を κ から逆算）");
        double[] kappas = [0.20, 0.27, ChangeSpeeds.KappaOf(base3.Temperature, base3.SelfTransition), 0.40, 0.47];
        var s3 = new Dictionary<string, BeatChordOptions>();
        foreach (double k in kappas)
            s3[string.Create(inv, $"κ={k:0.000} (stay={ChangeSpeeds.StayFor(base3.Temperature, k):0.0000})")] = base3 with { SelfTransition = ChangeSpeeds.StayFor(base3.Temperature, k) };
        string current = s3.Keys.ElementAt(2);
        var res3 = data.Keys.ToDictionary(s => s, s => Evaluate(s, s3, "段階3"));
        foreach (var (src, r) in res3)
            foreach (var mode in new[] { "true", "est" }) Table($"{src}・{BeatName(mode)}（土台: {base3Name}）", r[mode], s3.Keys);

        // Qualifying points: guard against the current κ, ratio within 0.95–1.24 and below the baseline's, Funk ratio below the baseline's.
        bool Qualifies(string src, string key, Func<StakeScore, bool> use, out string why)
        {
            var cand = res3[src]["true"][key]; var cur = res3[src]["true"][current];
            var fails = new List<string>();
            var c = Compare(cand, cur, use);
            if (!Guard(c, out var g)) fails.Add(g);
            var a = Agg.Of(cand.Where(use)); var fa = Agg.Of(cand.Where(x => use(x) && x.Genre == Funk));
            var b0 = Agg.Of(res01[src]["true"]["0 基準（推奨値）"].Where(use));
            var fb0 = Agg.Of(res01[src]["true"]["0 基準（推奨値）"].Where(x => use(x) && x.Genre == Funk));
            if (a.Ratio < 0.95 || a.Ratio > 1.24) fails.Add($"比 {R(a.Ratio)} が 0.95〜1.24 の外");
            if (!(a.Ratio < b0.Ratio)) fails.Add($"比 {R(a.Ratio)} が基点 {R(b0.Ratio)} から下がっていない");
            if (!(fa.Ratio < fb0.Ratio)) fails.Add($"Funk の比 {R(fa.Ratio)} が基点 {R(fb0.Ratio)} から下がっていない");
            why = fails.Count == 0 ? "条件を満たす" : string.Join("、", fails);
            return fails.Count == 0;
        }
        string stage3Choice = current;
        foreach (var src in data.Keys)
        {
            Out($"#### {src}：各点の判定（土台 {current} と比べる）");
            foreach (var k in s3.Keys.Where(k => k != current))
            {
                Qualifies(src, k, _ => true, out var why);
                Diff($"{k}", res3[src]["true"][k], res3[src]["true"][current]);
                Out($"  - {why}");
            }
            Out();
        }
        {
            string src = data.Keys.First();
            // Cross-validated choice: per held-out player, the best qualifying point on the other five (current κ when none).
            var picks = new List<string>();
            var cvScores = new StakeScore[res3[src]["true"][current].Length];
            foreach (var p in Players)
            {
                Func<StakeScore, bool> train = x => x.Player != p;
                string pick = s3.Keys.Where(k => k != current && Qualifies(src, k, train, out _))
                    .OrderByDescending(k => Agg.Of(res3[src]["true"][k].Where(train)).Accuracy).FirstOrDefault() ?? current;
                picks.Add($"{p}→{pick.Split(' ')[0]}");
                var arr = res3[src]["true"][pick];
                for (int i = 0; i < arr.Length; i++) if (arr[i].Player == p) cvScores[i] = arr[i];
            }
            Out($"- 交差検証（{src}）で選んだ点: {string.Join(" / ", picks)}");
            Diff($"{src} 交差検証の κ − 土台", cvScores, res3[src]["true"][current]);
            Diff($"{src} 交差検証の κ − 段階0（累積）", cvScores, res01[src]["true"]["0 基準（推奨値）"]);
            stage3Choice = s3.Keys.Where(k => k != current && Qualifies(src, k, _ => true, out _) && data.Keys.All(s2k => Qualifies(s2k, k, _ => true, out _)))
                .OrderByDescending(k => Agg.Of(res3[src]["true"][k]).Accuracy).FirstOrDefault() ?? current;
            Out($"- **段階3の結論: {(stage3Choice == current ? "条件を満たす点がない（κ は今のまま）" : $"{stage3Choice} を採用（全員・全音源で条件を満たす点のうち正解率が最も高い点）")}**");
            Out();
        }

        // code.wav at every grid point (reference only; estimated beats as in the app).
        Out("#### 参考：自分の録音（合否には使わない、推定した拍）");
        var ownRows = new List<string>();
        foreach (var t in own)
        {
            var l = LoadSuite(t);
            var prepare = new BeatChordPipeline(baseline, null, strokes);
            var ctx = prepare.Prepare(l.Activations, l.Mono, l.Duration);
            Out($"| {t.Name}: 設定 | 切り替え 回/分 | コード（時刻つき） |");
            Out("|---|---|---|");
            foreach (var (k, o) in s3.Prepend(new KeyValuePair<string, BeatChordOptions>("0 基準（推奨値）", baseline)))
            {
                var a = new BeatChordPipeline(o, null, strokes).Decide(ctx, l.Activations, [], l.Mono, l.Duration);
                var names = Names(a);
                double perMin = (names.Count - 1) / (l.Duration / 60);
                string warn = perMin < 22 || perMin > 60 ? "（警告の目安の外）" : "";
                Out($"| {k} | {perMin:0.0}{warn} | {string.Join(" ", names.Select(n => string.Create(inv, $"{n.Start:0.0}:{n.Name}")))} |");
            }
            Out();
        }
        foreach (var x in notes) Out($"- {x}");

        // per-take CSV of every stage
        var csv = new List<string> { "source,beats,setting,take,player,genre,accuracy,quality_share,fifth_share,pred_changes,ref_changes,duration" };
        void Csv(string src, Dictionary<string, Dictionary<string, StakeScore[]>> r)
        {
            foreach (var (mode, bySetting) in r)
                foreach (var (k, arr) in bySetting)
                    foreach (var x in arr)
                        csv.Add(string.Join(",", src, mode, $"\"{k}\"", x.Name, x.Player, x.Genre, x.Accuracy.ToString("0.####", inv),
                            (x.Quality / Math.Max(1e-9, x.Scored)).ToString("0.####", inv), (x.Fifth / Math.Max(1e-9, x.Scored)).ToString("0.####", inv),
                            x.Pred, x.Ref, x.Duration.ToString("0.##", inv)));
        }
        foreach (var src in data.Keys) { Csv(src, res01[src]); Csv(src, res2[src]); Csv(src, res3[src]); }
        File.WriteAllLines(Path.Combine(dir, "per_take.csv"), csv);
        File.WriteAllText(Path.Combine(dir, "report.md"), log.ToString());
        Console.WriteLine($"保存先: {dir}");
        return 0;
    }

    /// <summary>Per held-out player, the variant with the highest accuracy on the other players; returns the composed scores.</summary>
    private static (StakeScore[] Scores, Dictionary<string, string> Chosen) CvChoose(Dictionary<string, StakeScore[]> res, List<string> variants, List<Take> takes)
    {
        var scores = new StakeScore[takes.Count];
        var chosen = new Dictionary<string, string>();
        foreach (var p in Players)
        {
            string best = variants.OrderByDescending(k => Agg.Of(res[k].Where(x => x.Player != p)).Accuracy).First();
            chosen[p] = best;
            var arr = res[best];
            for (int i = 0; i < arr.Length; i++) if (arr[i].Player == p) scores[i] = arr[i];
        }
        return (scores, chosen);
    }

    /// <summary>Scores of one take: exact overlaps (as <see cref="MajMinEvaluator"/>), the 5th-above root time, change counts, a hash.</summary>
    private static StakeScore Score(Take take, string genre, double duration, ChordAnalysis a)
    {
        var reference = take.Track.Chords;
        var est = a.Chords.OrderBy(c => c.StartSeconds).Select(c => (c.StartSeconds, c.EndSeconds, Label: MajMinLabels.FromChord(c.Chord))).ToList();
        var m = MajMinEvaluator.Measure(reference, est, duration);
        double fifth = 0;
        foreach (var r in reference)
        {
            if (r.Label is null || r.Label == MajMinLabels.NoChord) continue;
            foreach (var e in est)
            {
                if (e.EndSeconds <= r.StartSeconds) continue;
                if (e.StartSeconds >= r.EndSeconds) break;
                if (e.Label == MajMinLabels.NoChord || e.Label == MajMinLabels.Other) continue;
                if (((MajMinLabels.Root(e.Label) - MajMinLabels.Root(r.Label)) % 12 + 12) % 12 == 7)
                    fifth += Math.Min(e.EndSeconds, r.EndSeconds) - Math.Max(e.StartSeconds, r.StartSeconds);
            }
        }
        // Change counts as the existing evaluator counts them: unscored reference chords (dim, sus, …) are labels too.
        int pred = m.Changes, refChanges = m.ReferenceChanges;
        string text = string.Join(";", est.Select(e => string.Create(CultureInfo.InvariantCulture, $"{e.StartSeconds:0.###}-{e.EndSeconds:0.###}:{e.Label}")));
        string hash = System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16];
        return new StakeScore(take.Name, take.Player, genre, duration, m.ScoredSeconds, m.CorrectSeconds, m.QualitySeconds, m.RootSeconds,
            m.MissedSeconds, m.FalseSeconds, m.OtherSeconds, fifth, pred, refChanges, hash);
    }
}
