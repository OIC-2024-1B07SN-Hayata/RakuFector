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
/// Experiment with the note filters F1–F5 (取りすぎ対策) on GuitarSet: one at a time, a parameter search on the tuning players
/// (00–03, annotated beats) and one final measurement on players 04–05. Besides the chord scores it measures the notes taken
/// too readily against the per-string transcription (note_midi): extra energy, precision / recall and the causes of extra notes.
/// </summary>
public static partial class GuitarSetEval
{
    /// <summary>The best setting of the previous run (datasets/guitarset/report.md): the base of this experiment.</summary>
    private static BeatChordOptions PreviousBest(BeatChordOptions o) =>
        o with { Floor = 0.1, HarmonicDecay = 0.1, BassRootBonus = 0.4, Temperature = 0.05, SelfTransition = 0.97 };

    private static readonly NoteFilter[] AllFilters = [NoteFilter.F1, NoteFilter.F2, NoteFilter.F3, NoteFilter.F4, NoteFilter.F5];

    /// <summary>Candidate values of each filter's parameter for the search.</summary>
    private static NoteFilterOptions WithCandidate(NoteFilterOptions o, NoteFilter f, int i) => f switch
    {
        NoteFilter.F1 => o with { F1Frames = new[] { 5, 9, 13 }[i] },
        NoteFilter.F4 => o with { F4Scale = new[] { 0.5, 1.0, 1.5 }[i] },
        NoteFilter.F2 => o with { F2Rel = new[] { 0.2, 0.3, 0.4 }[i] },
        NoteFilter.F3 => o with { F3Gamma = new[] { 0.5, 1.0, 2.0 }[i] },
        _ => o with { F5Weight = new[] { 0.3, 0.5, 0.7 }[i] },
    };

    private sealed record TakeResult(string Name, string Style, MajMinMetrics Chords, OveruseMetrics Overuse);

    private sealed class Totals(IEnumerable<TakeResult> results)
    {
        public List<TakeResult> All { get; } = [.. results];
        public MajMinMetrics Chords => MajMinMetrics.Sum(All.Select(r => r.Chords));
        public OveruseMetrics Overuse
        {
            get { var o = new OveruseMetrics(); foreach (var r in All) o.Add(r.Overuse); return o; }
        }
        public Totals Style(string style) => new(All.Where(r => r.Style == style));
    }

    private static int RunNoiseFilters(Settings settings, List<Take> takes, Func<NoteActivations, double, float[], ChordAnalysis> oldPipeline)
    {
        string outDir = settings.NoiseFiltersOut!;
        Directory.CreateDirectory(outDir);
        string cacheDir = Path.Combine(settings.Root, "cache");
        using (var model = new BasicPitchModel()) EnsureCache(takes, model, cacheDir); // only reads: every take is cached already
        var tune = takes.Where(t => t.Player is "00" or "01" or "02" or "03").ToList();
        var test = takes.Where(t => t.Player is "04" or "05").ToList();
        var strokes = DetectionProfiles.StrokeQuality(settings.Sensitivity);
        var baseOptions = PreviousBest(DetectionProfiles.BeatsLegacy(settings.Sensitivity));
        var defaults = new NoteFilterOptions();

        var report = new StringBuilder();
        void Out(string line = "") { Console.WriteLine(line); report.AppendLine(line); }
        Out("# 取りすぎ対策フィルタ（F1〜F5）の評価");
        Out($"土台: 前回の最良設定（floor={baseOptions.Floor} s={baseOptions.HarmonicDecay} bass_bonus={baseOptions.BassRootBonus} temp={baseOptions.Temperature} stay={baseOptions.SelfTransition}）、感度 {settings.Sensitivity}");
        Out($"調整用 {tune.Count} 曲（00〜03）、最終評価用 {test.Count} 曲（04〜05）。正解の音は JAMS の note_midi（6弦分）");

        // ---- C1. one at a time (tuning players, annotated beats) ----
        var ablation = new List<(string Name, NoteFilterOptions F)> { ("フィルタなし", defaults) };
        foreach (var f in AllFilters) ablation.Add(($"{f} のみ", defaults.With(f, true)));
        ablation.Add(("全部オン", defaults.AllOn()));
        foreach (var f in AllFilters) ablation.Add(($"全部オン − {f}", defaults.AllOn().With(f, false)));
        var ablationResults = RunConfigs(tune, cacheDir, baseOptions, strokes, ablation.Select(a => a.F).ToList(), "1つずつの効果");

        Out("\n## 1. 1つずつの効果（調整用・正解の拍）");
        Out("| 設定 | 余分な音のエネルギー比 | 適合率 | 再現率 | 正解率 | ルートの正解率 | 切り替え/分 |");
        Out("|---|---|---|---|---|---|---|");
        var ablationCsv = new StringBuilder("config,split,style,extra_energy,precision,recall,accuracy,root_accuracy,changes_per_min\n");
        for (int i = 0; i < ablation.Count; i++)
        {
            var t = ablationResults[i];
            Out(Row(ablation[i].Name, t));
            foreach (var style in Styles(t)) AppendCsv(ablationCsv, ablation[i].Name, "tune", style, style == "全体" ? t : t.Style(style));
        }
        File.WriteAllText(Path.Combine(outDir, "ablation.csv"), ablationCsv.ToString(), new UTF8Encoding(true));

        // Effective: on alone raises accuracy, or off from all lowers it — and recall falls by less than 5 points.
        var none = ablationResults[0];
        double noneAcc = none.Chords.Accuracy, noneRecall = none.Overuse.Recall;
        var allOn = ablationResults[1 + AllFilters.Length];
        var gains = new Dictionary<NoteFilter, double>();
        Out("\n効果の判定（1つだけオンでの正解率の増減 / 全部オンから外したときの正解率の増減 / 1つだけオンでの再現率の増減。正解率は 0.2 pt を超えて初めて効果とみなす）:");
        for (int k = 0; k < AllFilters.Length; k++)
        {
            var f = AllFilters[k];
            var alone = ablationResults[1 + k];
            var without = ablationResults[2 + AllFilters.Length + k];
            double gainAlone = alone.Chords.Accuracy - noneAcc, lossWithout = allOn.Chords.Accuracy - without.Chords.Accuracy;
            double recallDrop = noneRecall - alone.Overuse.Recall;
            // A change below MinGain is noise (0.1 pt ≈ 1 s in 15 minutes of music).
            bool effective = (gainAlone > MinGain || lossWithout > MinGain) && recallDrop < 0.05;
            if (effective) gains[f] = Math.Max(gainAlone, lossWithout);
            Out($"- {f}: {Pt(gainAlone)} / {Pt(lossWithout)} / 再現率 {Pt(-recallDrop)} → {(effective ? "効果あり" : "効果なし")}");
        }

        // ---- C2. parameter search over the effective filters (≤ 200 points) ----
        var searched = gains.OrderByDescending(g => g.Value).Select(g => g.Key).ToList();
        while (searched.Count > 0 && Math.Pow(3, searched.Count) > 200) searched.RemoveAt(searched.Count - 1); // the weakest keeps its default
        var fixedOn = gains.Keys.Except(searched).ToList();
        var grid = new List<NoteFilterOptions>();
        if (gains.Count > 0)
        {
            var start = defaults;
            foreach (var f in gains.Keys) start = start.With(f, true);
            grid.Add(start);
            foreach (var f in searched)
                grid = [.. grid.SelectMany(g => Enumerable.Range(0, 3).Select(i => WithCandidate(g, f, i)))];
        }
        Out($"\n## 2. パラメータの調整（調整用・正解の拍、{grid.Count} 通り）");
        Out(gains.Count == 0 ? "効果のあるフィルタがないため探索しない。"
            : $"探索: {string.Join(", ", searched)}{(fixedOn.Count > 0 ? $"、初期値で固定: {string.Join(", ", fixedOn)}" : "")}");
        NoteFilterOptions chosen = defaults;
        if (grid.Count > 0)
        {
            var gridResults = RunConfigs(tune, cacheDir, baseOptions, strokes, grid, "パラメータ探索");
            var gridCsv = new StringBuilder("config,extra_energy,precision,recall,accuracy,root_accuracy,changes_per_min,allowed\n");
            var ranked = grid.Select((g, i) => (F: g, T: gridResults[i]))
                .Select(r => (r.F, r.T, Allowed: r.T.Overuse.Recall >= noneRecall - 0.05))
                .ToList();
            foreach (var r in ranked)
                gridCsv.AppendLine(string.Join(",", r.F.ToString(), F(r.T.Overuse.ExtraRatio), F(r.T.Overuse.Precision), F(r.T.Overuse.Recall),
                    F(r.T.Chords.Accuracy), F(r.T.Chords.RootAccuracy), F(r.T.Chords.ChangesPerMinute), r.Allowed ? "1" : "0"));
            File.WriteAllText(Path.Combine(outDir, "grid.csv"), gridCsv.ToString(), new UTF8Encoding(true));
            var best = ranked.Where(r => r.Allowed).OrderByDescending(r => r.T.Chords.Accuracy).ThenBy(r => r.T.Chords.ChangesPerMinute).ToList();
            Out("上位5通り（再現率がフィルタなしより5ポイント以上下がるものは除く）:");
            Out("| 設定 | 余分な音のエネルギー比 | 適合率 | 再現率 | 正解率 | ルートの正解率 | 切り替え/分 |");
            Out("|---|---|---|---|---|---|---|");
            foreach (var r in best.Take(5)) Out(Row(r.F.ToString(), r.T));
            int excluded = ranked.Count(r => !r.Allowed);
            if (excluded > 0) Out($"（再現率の条件で除外: {excluded} 通り）");
            if (best.Count > 0 && best[0].T.Chords.Accuracy > noneAcc) chosen = best[0].F;
        }
        Out($"\n**選んだ設定: {chosen}**（フィルタなしの正解率 {noneAcc:P1}）");

        // ---- cause breakdown and genres on the tuning players ----
        var chosenTune = chosen.AnyEnabled ? RunConfigs(tune, cacheDir, baseOptions, strokes, [chosen], "選んだ設定")[0] : none;
        Out("\n## 3. 余分な音の分類（調整用・正解の拍、余分な検出音の値の割合）");
        CauseTable(Out, [("フィルタなし", none), ("選んだ設定", chosenTune)]);
        Out("\n### ジャンル別（調整用・正解の拍）");
        GenreTable(Out, none, chosenTune);

        // ---- C3. final measurement, once, on players 04–05 ----
        Out("\n## 4. 最終評価（演奏者 04〜05、1回だけ）");
        var final = new ConcurrentDictionary<string, ConcurrentBag<TakeResult>>();
        var beatCsv = new ConcurrentBag<string>();
        string? csvHeader = null;
        var basePipeline = new BeatChordPipeline(baseOptions, null, strokes);
        Parallel.ForEach(test, t =>
        {
            var l = LoadOne(t, cacheDir);
            var trueCtx = basePipeline.Prepare(l.Activations, l.Mono, l.Duration, knownBeats: l.TrueBeats);
            var estCtx = basePipeline.Prepare(l.Activations, l.Mono, l.Duration);
            var lines = new List<string>();
            final.GetOrAdd("prev-true", _ => []).Add(Evaluate(l, trueCtx, baseOptions, strokes, null, out _));
            final.GetOrAdd("prev-est", _ => []).Add(Evaluate(l, estCtx, baseOptions, strokes, null, out _));
            var opts = baseOptions with { Filters = chosen };
            final.GetOrAdd("new-true", _ => []).Add(Evaluate(l, trueCtx, opts, strokes, lines, out var header));
            final.GetOrAdd("new-est", _ => []).Add(Evaluate(l, estCtx, opts, strokes, null, out _));
            csvHeader ??= header;
            foreach (var line in lines) beatCsv.Add(t.Name + "," + line);
            var old = oldPipeline(l.Activations, l.Duration, l.Mono);
            final.GetOrAdd("old", _ => []).Add(new TakeResult(t.Name, Describe(t.Name).Style, MajMinEvaluator.Measure(t.Track.Chords, old.Chords, l.Duration), new OveruseMetrics()));
        });
        Totals T(string key) => new(final[key]);
        Out("| 設定 | 拍 | 余分な音のエネルギー比 | 適合率 | 再現率 | 正解率 | ルートの正解率 | 切り替え/分 |");
        Out("|---|---|---|---|---|---|---|---|");
        foreach (var (key, name, beats) in new[] { ("prev-true", "前回の最良設定", "正解の拍"), ("prev-est", "前回の最良設定", "推定の拍"), ("new-true", $"今回（{chosen}）", "正解の拍"), ("new-est", $"今回（{chosen}）", "推定の拍") })
        {
            var t = T(key);
            Out($"| {name} | {beats} | {t.Overuse.ExtraRatio:P1} | {t.Overuse.Precision:P1} | {t.Overuse.Recall:P1} | {t.Chords.Accuracy:P1} | {t.Chords.RootAccuracy:P1} | {t.Chords.ChangesPerMinute:0.0} |");
        }
        Out($"| 旧方式（ストロークごと） | — | — | — | — | {T("old").Chords.Accuracy:P1} | {T("old").Chords.RootAccuracy:P1} | {T("old").Chords.ChangesPerMinute:0.0} |");
        Out("\n### 余分な音の分類（最終評価用・正解の拍）");
        CauseTable(Out, [("前回の最良設定", T("prev-true")), ("今回", T("new-true"))]);
        Out("\n### ジャンル別（最終評価用・正解の拍）");
        GenreTable(Out, T("prev-true"), T("new-true"));

        var finalCsv = new StringBuilder("config,split,style,extra_energy,precision,recall,accuracy,root_accuracy,changes_per_min\n");
        foreach (var key in new[] { "prev-true", "prev-est", "new-true", "new-est" })
            foreach (var style in Styles(T(key))) AppendCsv(finalCsv, key, "test", style, style == "全体" ? T(key) : T(key).Style(style));
        File.WriteAllText(Path.Combine(outDir, "final.csv"), finalCsv.ToString(), new UTF8Encoding(true));
        if (csvHeader is not null)
            File.WriteAllText(Path.Combine(outDir, "beats.csv"), "file," + csvHeader + "\n" + string.Join("\n", beatCsv.Order()) + "\n", new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(outDir, "report.md"), report.ToString(), new UTF8Encoding(false));
        Console.WriteLine($"\n結果: {outDir}（report.md, ablation.csv, grid.csv, final.csv, beats.csv）");
        return 0;
    }

    /// <summary>Every configuration on every take (annotated beats); beats and brush strokes are found once per take.</summary>
    private static List<Totals> RunConfigs(List<Take> takes, string cacheDir, BeatChordOptions baseOptions, StrokeQualityOptions strokes,
        List<NoteFilterOptions> configs, string label)
    {
        var results = new TakeResult[configs.Count][];
        for (int c = 0; c < configs.Count; c++) results[c] = new TakeResult[takes.Count];
        var basePipeline = new BeatChordPipeline(baseOptions, null, strokes);
        int done = 0;
        Parallel.For(0, takes.Count, i =>
        {
            var l = LoadOne(takes[i], cacheDir);
            var ctx = basePipeline.Prepare(l.Activations, l.Mono, l.Duration, knownBeats: l.TrueBeats);
            for (int c = 0; c < configs.Count; c++)
                results[c][i] = Evaluate(l, ctx, baseOptions with { Filters = configs[c] }, strokes, null, out _);
            int n = Interlocked.Increment(ref done);
            if (n % 20 == 0 || n == takes.Count) Console.WriteLine($"  {label} {n}/{takes.Count} 曲（{configs.Count} 通り）");
        });
        return [.. results.Select(r => new Totals(r))];
    }

    /// <summary>Chords and note overuse of one take with one setting; with <paramref name="csv"/>, the debug rows per beat.</summary>
    private static TakeResult Evaluate(Loaded l, BeatContext ctx, BeatChordOptions o, StrokeQualityOptions strokes, List<string>? csv, out string? header)
    {
        header = null;
        var analysis = new BeatChordPipeline(o, null, strokes).Decide(ctx, l.Activations, [], l.Mono, l.Duration);
        var chords = MajMinEvaluator.Measure(l.Take.Track.Chords, analysis.Chords, l.Duration);

        var trace = csv is not null ? new NoteFilterTrace() : null;
        var m = FrameChroma.NoteMatrix(l.Activations, o);
        NoteFilters.Apply(m, l.Activations, ctx.Units, o.Filters, trace);
        var perUnit = NoteFilters.MedianPerUnit(m, ctx.Units);
        var rows = analysis.BeatRows!;
        var steps = trace?.Steps.Select(s => (s.Step, PerUnit: NoteFilters.MedianPerUnit(s.Matrix, ctx.Units))).ToList();
        if (csv is not null)
            header = BeatRow.CsvHeader + "," + string.Join(",", steps!.SelectMany(s => Enumerable.Range(0, 12).Select(pc => $"{s.Step}_{pc}")))
                     + ",entropy,strummed,played_notes,extra_notes";

        var overuse = new OveruseMetrics();
        var previous = new HashSet<int>();
        for (int u = 0; u < ctx.Units.Count && u < rows.Count; u++)
        {
            var (start, end) = ctx.Units[u];
            var played = NoteOveruse.PlayedNotes(l.Take.Track.Notes, start, end);
            var b = NoteOveruse.Measure(perUnit[u], rows[u].Chroma, played, previous, rows[u].IsBrushing);
            overuse.Add(b);
            previous = played;
            if (csv is null) continue;
            var cols = new List<string> { rows[u].ToCsv() };
            foreach (var (_, per) in steps!) cols.AddRange(FrameChroma.Fold(per[u], o).Select(F));
            cols.Add(trace!.Entropy is { } ent ? F(MeanOver(ent, start, end)) : "");
            cols.Add(trace.Strummed is { } st ? (st[u] ? "1" : "0") : "");
            cols.Add(string.Join(" ", played.Order().Select(PitchClasses.MidiName)));
            cols.Add(string.Join(" ", b.Extras.Select(e => $"{PitchClasses.MidiName(e.Midi)}:{e.Cause}")));
            csv.Add(string.Join(",", cols));
        }
        return new TakeResult(l.Take.Name, Describe(l.Take.Name).Style, chords, overuse);
    }

    private static double MeanOver(double[] perFrame, double start, double end)
    {
        double sum = 0;
        int n = 0;
        for (int t = 0; t < perFrame.Length; t++)
        {
            double s = BasicPitchConstants.FrameToSeconds(t);
            if (s < start) continue;
            if (s >= end) break;
            sum += perFrame[t];
            n++;
        }
        return n > 0 ? sum / n : double.NaN;
    }

    /// <summary>Smallest accuracy change (0.2 points) that counts as an effect of a filter.</summary>
    private const double MinGain = 0.002;

    private static string Pt(double v)
    {
        double p = Math.Round(v * 100, 1);
        return (p == 0 ? "±0.0" : p.ToString("+0.0;-0.0", CultureInfo.InvariantCulture)) + " pt";
    }

    private static string Row(string name, Totals t) =>
        $"| {name} | {t.Overuse.ExtraRatio:P1} | {t.Overuse.Precision:P1} | {t.Overuse.Recall:P1} | {t.Chords.Accuracy:P1} | {t.Chords.RootAccuracy:P1} | {t.Chords.ChangesPerMinute:0.0} |";

    private static void CauseTable(Action<string> Out, IEnumerable<(string Name, Totals T)> rows)
    {
        Out("| 設定 | ① ブラッシングの拍 | ② 倍音の位置 | ③ 前の拍の残り音 | ⑤ ±1半音 | ⑥ 開放弦 | ④ それ以外 | 余分な音のエネルギー比 |");
        Out("|---|---|---|---|---|---|---|---|");
        foreach (var (name, t) in rows)
        {
            var o = t.Overuse;
            Out($"| {name} | {o.CauseShare(ExtraCause.Brushing):P1} | {o.CauseShare(ExtraCause.Overtone):P1} | {o.CauseShare(ExtraCause.Ringing):P1} | {o.CauseShare(ExtraCause.Neighbor):P1} | {o.CauseShare(ExtraCause.OpenString):P1} | {o.CauseShare(ExtraCause.Other):P1} | {o.ExtraRatio:P1} |");
        }
    }

    private static void GenreTable(Action<string> Out, Totals before, Totals after)
    {
        Out("| ジャンル | 曲数 | 余分エネルギー比（前→後） | 適合率（前→後） | 再現率（前→後） | 正解率（前→後） | 切り替え/分（前→後） |");
        Out("|---|---|---|---|---|---|---|");
        foreach (var style in before.All.Select(r => r.Style).Distinct().Order())
        {
            var b = before.Style(style);
            var a = after.Style(style);
            Out($"| {style} | {b.All.Count} | {b.Overuse.ExtraRatio:P1} → {a.Overuse.ExtraRatio:P1} | {b.Overuse.Precision:P1} → {a.Overuse.Precision:P1} | {b.Overuse.Recall:P1} → {a.Overuse.Recall:P1} | {b.Chords.Accuracy:P1} → {a.Chords.Accuracy:P1} | {b.Chords.ChangesPerMinute:0.0} → {a.Chords.ChangesPerMinute:0.0} |");
        }
    }

    private static IEnumerable<string> Styles(Totals t) => ["全体", .. t.All.Select(r => r.Style).Distinct().Order()];

    private static void AppendCsv(StringBuilder sb, string config, string split, string style, Totals t) =>
        sb.AppendLine(string.Join(",", Quote(config), split, style, F(t.Overuse.ExtraRatio), F(t.Overuse.Precision), F(t.Overuse.Recall),
            F(t.Chords.Accuracy), F(t.Chords.RootAccuracy), F(t.Chords.ChangesPerMinute)));

    private static string Quote(string s) => s.Contains(',') || s.Contains(' ') ? $"\"{s}\"" : s;

    private static string F(double v) => double.IsNaN(v) ? "" : v.ToString("0.0000", CultureInfo.InvariantCulture);
}
