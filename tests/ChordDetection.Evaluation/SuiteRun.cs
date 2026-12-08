using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Chords;
using ChordDetection.Core.Evaluation;
using ChordDetection.Core.Models;
using ChordDetection.Core.Signal;
using ChordDetection.Evaluation.Suite;
using ChordDetection.Infrastructure.Audio;
using ChordDetection.Infrastructure.BasicPitch;

/// <summary>
/// The evaluation suite (eval_suite.json): several datasets, each candidate judged per experiment on its targets (should
/// get better) and its guards (must not get worse). Only the evaluation tool; the app's detection is not changed.
///   --suite [eval_suite.json] [--limit N]   run every experiment, results in eval_results/suite/run_NNN/
///   --own-draft [dir]                        draft labels from the app's current settings: &lt;name&gt;.chords.draft.csv
///   --own-validate [dir]                     check &lt;name&gt;.chords.csv files (coverage, overlaps, names)
///   --golden-update [--suite cfg]            take the last run's chord sequences as the new saved ones
/// </summary>
public static partial class GuitarSetEval
{
    public const string DefaultSuiteConfig = "tests/ChordDetection.Evaluation/eval_suite.json";

    private sealed record SuiteTake(string Dataset, string Name, string Group, string Player, IReadOnlyList<RefSpan> Reference,
        IReadOnlyList<double>? Beats, int BeatsPerBar, int DownbeatIndex, Func<AudioData> Audio, string CachePath, bool HasLabels);

    private sealed record SuiteLoaded(NoteActivations Activations, float[] Mono, double Duration);

    private sealed record SuiteResult(SuiteScore Score, List<(double Start, double End, string Name)> Names);

    private static SuiteLoaded LoadSuite(SuiteTake t)
    {
        var mono = new AudioPreprocessor().Process(t.Audio());
        var act = ActivationCache.TryRead(t.CachePath, mono.Length) ?? throw new InvalidDataException($"cache missing for {t.Name}");
        return new SuiteLoaded(act, mono, (double)mono.Length / BasicPitchConstants.SampleRate);
    }

    private static void EnsureSuiteCache(IEnumerable<SuiteTake> takes)
    {
        BasicPitchModel? model = null;
        int computed = 0, total = 0;
        try
        {
            foreach (var t in takes)
            {
                total++;
                var mono = new AudioPreprocessor().Process(t.Audio());
                if (ActivationCache.TryRead(t.CachePath, mono.Length) is not null) continue;
                Directory.CreateDirectory(Path.GetDirectoryName(t.CachePath)!);
                model ??= new BasicPitchModel();
                ActivationCache.Write(t.CachePath, model.Predict(mono), mono.Length);
                if (++computed % 10 == 0) Console.WriteLine($"  Basic Pitch {computed} 曲（キャッシュに保存）");
            }
        }
        finally { model?.Dispose(); }
        Console.WriteLine($"Basic Pitch: 新しく実行 {computed} 曲、{total - computed} 曲はキャッシュ");
    }

    public static int RunSuiteCommand(string[] args, DetectionSensitivity sensitivity, Func<NoteActivations, double, float[], ChordAnalysis> oldPipeline)
    {
        string? Arg(string name) => ArgOf(args, name);
        string configPath = Arg("--suite") ?? DefaultSuiteConfig;
        var config = SuiteConfig.Load(configPath);
        string ownDir = config.Datasets.FirstOrDefault(d => d.Kind == "own")?.Path ?? "datasets/own";
        if (args.Contains("--own-draft")) return OwnDraft(Arg("--own-draft") ?? ownDir, sensitivity, oldPipeline);
        if (args.Contains("--own-validate")) return OwnValidate(Arg("--own-validate") ?? ownDir);
        if (args.Contains("--golden-update")) return GoldenUpdate(config);
        int limit = int.TryParse(Arg("--limit"), out int l) ? l : 0;
        return RunSuite(config, configPath, sensitivity, limit, oldPipeline);
    }

    // ------------------------------------------------------------------ datasets

    private static List<SuiteTake> GuitarSetSuiteTakes(SuiteConfig config, int limit, out List<Take> takes)
    {
        string root = config.GuitarSetRoot;
        string annotationDir = Path.Combine(root, "annotation");
        string monoDir = Path.Combine(root, "audio_mono-pickup_mix"), hexDir = Path.Combine(root, "audio_hex-pickup_original");
        bool hex = !Directory.Exists(monoDir) && Directory.Exists(hexDir);
        takes = Convert(root, annotationDir, hex ? hexDir : monoDir, hex);
        var all = takes;
        var chosen = limit > 0 ? all.GroupBy(t => t.Player).SelectMany(g => g.Take(limit)).ToList() : all;
        string cache = Path.Combine(root, "cache");
        return [.. chosen.Select(t => new SuiteTake("guitarset", t.Name, Describe(t.Name).Style, t.Player,
            [.. t.Track.Chords.Select(SuiteLabels.FromGuitarSet)], [.. t.Track.Beats.Select(b => b.Seconds)], t.Track.BeatsPerBar,
            t.Track.DownbeatIndex, () => LoadAudio(t), Path.Combine(cache, t.Name + ".act"), true))];
    }

    /// <summary>The spliced set's folder: a hash of its settings, so other settings never reuse old audio or caches.</summary>
    private static string SplicedDir(SuiteConfig config) =>
        Path.Combine(config.SplicedRoot, System.Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes("splice-v1|" +
            JsonSerializer.Serialize(config.Spliced, SuiteConfig.Json))))[..10].ToLowerInvariant());

    /// <summary>Makes the spliced set once (skipped when its manifest exists); returns its folder.</summary>
    private static string EnsureSpliced(SuiteConfig config, List<Take> takes, Action<string> Out)
    {
        string dir = SplicedDir(config);
        string manifest = Path.Combine(dir, "manifest.json");
        if (File.Exists(manifest)) { Console.WriteLine($"再構成セット: 作成済み（{dir}）"); return dir; }
        Console.WriteLine($"再構成セットを作成: {dir}");
        var s = config.Spliced;
        var sources = takes.Select(t => new SpliceSource(t.Name, t.Player,
            t.Track.Bpm ?? 60.0 / Median(t.Track.Beats.Zip(t.Track.Beats.Skip(1), (a, b) => b.Seconds - a.Seconds).ToList()),
            t.Track.BeatsPerBar, [.. t.Track.Beats.Select(b => b.Seconds)], [.. t.Track.Chords.Select(SuiteLabels.FromGuitarSet)])).ToList();
        int sampleRate = LoadAudio(takes[0]).SampleRate;
        var byName = takes.ToDictionary(t => t.Name);
        var songs = new List<SplicedSong>();
        foreach (var pattern in s.Patterns)
            foreach (var split in new[] { "tune", "test" })
                songs.AddRange(Splicer.Plan(sources, s, pattern, split, sampleRate));
        // Rendered player by player so only one player's takes are held in memory.
        foreach (var group in songs.GroupBy(x => x.Player).OrderBy(g => g.Key))
        {
            var audio = new ConcurrentDictionary<string, float[]>();
            float[] AudioOf(string name) => audio.GetOrAdd(name, n => LoadAudio(byName[n]).Samples);
            Parallel.ForEach(group, song =>
            {
                string folder = Path.Combine(dir, song.Pattern, song.Split);
                Directory.CreateDirectory(folder);
                string stem = Path.Combine(folder, song.Name);
                File.WriteAllBytes(stem + ".wav", Splicer.WavBytes(Splicer.Render(song, AudioOf, s.CrossfadeMs), song.SampleRate));
                File.WriteAllText(stem + ".chords.csv", SuiteLabels.Write(song.Labels()));
                File.WriteAllText(stem + ".beats.csv", song.BeatsCsv());
            });
            Console.WriteLine($"  演奏者 {group.Key}: {group.Count()} 曲");
        }
        var summary = songs.GroupBy(x => (x.Pattern, x.Split)).Select(g => new
        {
            pattern = g.Key.Pattern, split = g.Key.Split, songs = g.Count(), seconds = g.Sum(x => x.Duration),
            beats = g.Sum(x => x.Pieces.Count), referenceChanges = g.Sum(x => x.Labels().Count - 1),
            players = g.Select(x => x.Player).Distinct().Order().ToArray(),
        }).ToList();
        File.WriteAllText(manifest, JsonSerializer.Serialize(new { settings = s, created = DateTime.Now, groups = summary }, SuiteConfig.Json));
        return dir;
    }

    private static double Median(List<double> v) => v.Count == 0 ? 0.5 : v.Order().ElementAt(v.Count / 2);

    private static List<SuiteTake> SplicedSuiteTakes(string dir, DatasetEntry d, int limit)
    {
        string folder = Path.Combine(dir, d.Pattern ?? "beat1", d.Split);
        if (!Directory.Exists(folder)) return [];
        var files = Directory.GetFiles(folder, "*.wav").Order(StringComparer.Ordinal).ToList();
        if (limit > 0) files = files.Take(limit).ToList();
        return [.. files.Select(wav =>
        {
            string stem = wav[..^4];
            string name = Path.GetFileName(stem);
            var (spans, _) = SuiteLabels.Read(File.ReadLines(stem + ".chords.csv"));
            var beatLines = File.ReadLines(stem + ".beats.csv").Skip(1).Select(x => x.Split(',')).ToList();
            var beats = beatLines.Select(c => double.Parse(c[0], CultureInfo.InvariantCulture)).ToList();
            int bpb = beatLines.Count > 0 ? int.Parse(beatLines[0][2], CultureInfo.InvariantCulture) : 4;
            beats.Add(spans.Max(x => x.End));
            return new SuiteTake(d.Name, name, d.Pattern ?? "", name[^2..], spans, beats, bpb, 0, () => WavFileLoader.Load(wav),
                Path.Combine(dir, "cache", name + ".act"), true);
        })];
    }

    /// <summary>&lt;name&gt;.json: the app's beats.json fields (bpm, beatsPerBar, barOneSeconds; firstBeat also read) and tags.</summary>
    private sealed record OwnMeta(double? Bpm, double? BarOneSeconds, double? FirstBeat, int? BeatsPerBar, Dictionary<string, string>? Tags)
    {
        public double? Downbeat => BarOneSeconds ?? FirstBeat;
    }

    private static string? OwnAudio(string dir, string name) =>
        SuiteAudio.Extensions.Select(e => Path.Combine(dir, name + e)).FirstOrDefault(File.Exists);

    private static List<string> OwnNames(string dir) => !Directory.Exists(dir) ? [] :
        [.. Directory.GetFiles(dir).Where(f => SuiteAudio.Extensions.Contains(Path.GetExtension(f).ToLowerInvariant()))
            .Select(Path.GetFileNameWithoutExtension).Distinct().Order(StringComparer.Ordinal)!];

    private static OwnMeta? ReadOwnMeta(string dir, string name)
    {
        string path = Path.Combine(dir, name + ".json");
        return File.Exists(path) ? JsonSerializer.Deserialize<OwnMeta>(File.ReadAllText(path), SuiteConfig.Json) : null;
    }

    /// <summary>Beat times from a BPM and the time of a downbeat, over the whole take (also before that downbeat).</summary>
    private static (List<double> Beats, int DownbeatIndex) GridBeats(double bpm, double firstBeat, double duration)
    {
        double step = 60 / bpm;
        int back = (int)Math.Floor(firstBeat / step);
        var beats = new List<double>();
        for (double t = firstBeat - back * step; t <= duration + 1e-9; t += step) beats.Add(t);
        return (beats, back);
    }

    private static List<SuiteTake> OwnSuiteTakes(DatasetEntry d, List<string> notes)
    {
        string dir = d.Path ?? "datasets/own";
        var result = new List<SuiteTake>();
        foreach (var name in OwnNames(dir))
        {
            string audio = OwnAudio(dir, name)!;
            string labels = Path.Combine(dir, name + ".chords.csv");
            var meta = ReadOwnMeta(dir, name);
            var spans = new List<RefSpan>();
            bool has = File.Exists(labels);
            double duration = 0;
            if (has)
            {
                var a = SuiteAudio.Load(audio);
                duration = (double)a.FrameCount / a.SampleRate;
                var problems = SuiteLabels.Validate(File.ReadLines(labels), duration);
                if (problems.Count > 0) { notes.Add($"{name}: 正解ファイルに問題があるため評価から外した（{string.Join("; ", problems.Take(3))}）"); has = false; }
                else spans = SuiteLabels.Read(File.ReadLines(labels)).Spans;
            }
            else notes.Add($"{name}: 正解ファイル（{name}.chords.csv）なし。回帰チェックだけに使う");
            List<double>? beats = null;
            int downbeat = 0;
            if (meta is { Bpm: double bpm, Downbeat: double first } && bpm > 0)
            {
                if (duration == 0) { var a = SuiteAudio.Load(audio); duration = (double)a.FrameCount / a.SampleRate; }
                (beats, downbeat) = GridBeats(bpm, first, duration);
            }
            string group = meta?.Tags?.GetValueOrDefault("genre") is { Length: > 0 } g ? g : "own";
            result.Add(new SuiteTake(d.Name, name, group, "own", spans, beats, meta?.BeatsPerBar ?? 4, downbeat, () => SuiteAudio.Load(audio),
                Path.Combine(dir, "cache", name + ".act"), has));
        }
        return result;
    }

    // ------------------------------------------------------------------ candidates

    private static BeatChordOptions SuiteBase(DetectionSensitivity sensitivity) =>
        Recommended.Apply(DetectionProfiles.BeatsLegacy(sensitivity) with { Stay = StayMode.Fixed });

    private static BeatChordOptions OptionsOf(BeatChordOptions b, CandidateEntry c, double? chosen = null)
    {
        double V(string p, double v) => chosen is double x && c.ChooseParameter == p ? x : v;
        return c.Stay switch
        {
            "fixed" => b with { SelfTransition = V("value", c.Value) },
            "fromChanges" => b with { Stay = StayMode.FromChanges, StayGain = V("gain", c.Gain) },
            "estimated" => b with { Stay = StayMode.Estimated, StayPriorBeats = V("prior", c.Prior), StayStartHigh = c.StartHigh },
            _ => throw new InvalidDataException($"stay '{c.Stay}' は fixed / fromChanges / estimated のどれかにしてください"),
        };
    }

    private static string Inv(double v) => v.ToString(CultureInfo.InvariantCulture);

    // ------------------------------------------------------------------ evaluation

    /// <summary>
    /// Every take with every setting. Mode "true": the annotated (or .json) beats; "est": beats estimated as in the app.
    /// Beats and brushes do not depend on the stay settings, so they are found once per take.
    /// </summary>
    private static Dictionary<string, SuiteResult[]> EvaluateSuite(List<SuiteTake> takes, IReadOnlyDictionary<string, BeatChordOptions> settings,
        string mode, BeatChordOptions baseOptions, StrokeQualityOptions strokes, MetricOptions metrics, string label, bool sixthBassAsMinor = false)
    {
        var results = settings.Keys.ToDictionary(k => k, _ => new SuiteResult[takes.Count]);
        var pipelines = settings.ToDictionary(p => p.Key, p => new BeatChordPipeline(p.Value, null, strokes));
        var prepare = new BeatChordPipeline(baseOptions, null, strokes);
        var simplifier = new ChordSimplifier();
        int done = 0;
        var started = DateTime.Now;
        Parallel.For(0, takes.Count, i =>
        {
            var t = takes[i];
            var l = LoadSuite(t);
            var known = mode == "true" && t.Beats is { Count: > 1 } b ? BeatTimeline.FromBeatTimes(b, t.BeatsPerBar, t.DownbeatIndex) : null;
            var ctx = prepare.Prepare(l.Activations, l.Mono, l.Duration, knownBeats: known);
            var beats = t.Beats is { Count: > 1 } ? t.Beats : ctx.Beats.Beats;
            foreach (var (key, p) in pipelines)
            {
                var a = p.Decide(ctx, l.Activations, [], l.Mono, l.Duration);
                var preds = a.Chords.Select(c => PredOf(simplifier, c, sixthBassAsMinor)).ToList();
                var score = SuiteMetrics.Measure(t.Reference, preds, beats, l.Duration, metrics);
                results[key][i] = new SuiteResult(score, Names(a));
            }
            int n = Interlocked.Increment(ref done);
            if (n % 30 == 0 || n == takes.Count) Console.WriteLine($"  {label}: {n}/{takes.Count} 曲（{settings.Count} 通り、{(DateTime.Now - started).TotalSeconds:0} 秒）");
        });
        return results;
    }

    /// <summary>
    /// A predicted span for the metrics: the chord's major / minor label and the bass of the triad + slash display. With
    /// <paramref name="sixthBassAsMinor"/> a major triad over its 6th counts as the relative minor it is then shown as.
    /// </summary>
    private static PredSpan PredOf(ChordSimplifier simplifier, DetectedChord c, bool sixthBassAsMinor = false)
    {
        var plain = simplifier.TriadWithBass(c);
        var shown = sixthBassAsMinor ? simplifier.SixthBassAsMinor(plain) : plain;
        if (!ReferenceEquals(shown, plain)) return new PredSpan(c.StartSeconds, c.EndSeconds, MajMinLabels.FromChord(shown), shown.Root);
        // The bass shown by the triad + slash display (null bass there means the root); null for N.
        return new PredSpan(c.StartSeconds, c.EndSeconds, MajMinLabels.FromChord(c.Chord), plain.IsNoChord ? null : plain.Bass ?? plain.Root);
    }

    /// <summary>The analysis' chord names, neighbours with the same name joined.</summary>
    private static List<(double Start, double End, string Name)> Names(ChordAnalysis a)
    {
        var r = new List<(double Start, double End, string Name)>();
        foreach (var c in a.Chords.OrderBy(c => c.StartSeconds))
        {
            string n = c.Chord.IsNoChord ? "N" : c.Chord.Name;
            if (r.Count > 0 && r[^1].Name == n && c.StartSeconds <= r[^1].End + 1e-6) r[^1] = (r[^1].Start, c.EndSeconds, n);
            else r.Add((c.StartSeconds, c.EndSeconds, n));
        }
        return r;
    }

    /// <summary>Per-song accuracy differences (candidate − baseline) on the songs both score.</summary>
    private static List<double> Paired(SuiteResult[] candidate, SuiteResult[] baseline) =>
        [.. candidate.Zip(baseline).Where(p => p.First.Score.ScoredSeconds > 0 && p.Second.Score.ScoredSeconds > 0)
            .Select(p => p.First.Score.Accuracy - p.Second.Score.Accuracy)];

    // ------------------------------------------------------------------ the run

    private static int RunSuite(SuiteConfig config, string configPath, DetectionSensitivity sensitivity, int limit,
        Func<NoteActivations, double, float[], ChordAnalysis> oldPipeline)
    {
        Directory.CreateDirectory(config.Out);
        string runDir = Enumerable.Range(1, 999).Select(k => Path.Combine(config.Out, $"run_{k:000}")).First(d => !File.Exists(Path.Combine(d, "report.md")));
        Directory.CreateDirectory(runDir);
        File.Copy(configPath, Path.Combine(runDir, "eval_suite.json"), overwrite: true);
        var report = new StringBuilder();
        void Out(string line = "") { Console.WriteLine(line); report.AppendLine(line); }
        var started = DateTime.Now;
        var notes = new List<string>();
        var metrics = config.Metrics;
        var baseOptions = SuiteBase(sensitivity);
        var strokes = DetectionProfiles.StrokeQuality(sensitivity);

        // ---- datasets ----
        var gsTakes = GuitarSetSuiteTakes(config, limit, out var allTakes);
        string? splicedDir = config.Datasets.Any(d => d.Kind == "spliced") ? EnsureSpliced(config, allTakes, Out) : null;
        var data = new Dictionary<string, List<SuiteTake>>();
        foreach (var d in config.Datasets)
            data[d.Name] = d.Kind switch
            {
                "guitarset" => gsTakes,
                "spliced" => SplicedSuiteTakes(splicedDir!, d, limit),
                "own" => OwnSuiteTakes(d, notes),
                _ => throw new InvalidDataException($"種類 '{d.Kind}' は guitarset / spliced / own のどれかにしてください"),
            };
        EnsureSuiteCache(data.Values.SelectMany(v => v).DistinctBy(t => t.CachePath));
        var entry = config.Datasets.ToDictionary(d => d.Name);

        Out("# 評価スイートの結果");
        Out($"実行 {started:yyyy-MM-dd HH:mm}、設定 {configPath}、感度 {sensitivity}{(limit > 0 ? $"、**曲数を制限（--limit {limit}）**" : "")}");
        Out($"土台: 推奨値 {Recommended}（拍ごとの方式）。");
        Out("\n## 登録したデータ");
        Out("| 名前 | 種類 | 分け方 | タグ | 曲数 | 正解あり | 長さ（分） | 正解の切り替え/分 |");
        Out("|---|---|---|---|---|---|---|---|");
        foreach (var d in config.Datasets)
        {
            var takes = data[d.Name];
            var withRef = takes.Where(t => t.HasLabels).ToList();
            double minutes = withRef.Sum(t => t.Reference.Count > 0 ? t.Reference.Max(r => r.End) : 0) / 60;
            int refChanges = withRef.Sum(t => SuiteMetrics.Boundaries(t.Reference.Select(r => (r.Start, r.End, Key: r.Unknown ? null : r.MajMin ?? "?" + r.Name)).ToList()).Count);
            string tags = string.Join(" ", d.Tags.Select(p => $"{p.Key}={p.Value}"));
            Out($"| {d.Name} | {d.Kind}{(d.Pattern is null ? "" : "/" + d.Pattern)} | {SplitName(d.Split)} | {tags} | {takes.Count} | {withRef.Count} | {minutes:0.0} | {(minutes > 0 ? refChanges / minutes : 0):0.0} |");
        }
        if (splicedDir is not null) Out($"\n再構成セットの場所: `{splicedDir}`（シード {config.Spliced.Seed}、つなぎ目 {Inv(config.Spliced.CrossfadeMs)} ms、テンポ差 ±{config.Spliced.TempoTolerance:P0}、余裕 {Inv(config.Spliced.MarginSeconds)} 秒）");
        foreach (var n in notes) Out($"- {n}");

        var perSong = new StringBuilder("experiment,dataset,beats,candidate,take,group,accuracy,root_accuracy,bass_accuracy,boundary_f,pred_changes,ref_changes,flickers,evaluated_sec\n");
        var summaryCsv = new StringBuilder("experiment,dataset,beats,candidate,accuracy,mean_paired_delta,root_accuracy,bass_accuracy,boundary_f,changes_per_min,ref_changes_per_min,change_ratio,flickers_per_min,verdict\n");

        foreach (var ex in config.Experiments)
        {
            Out($"\n# 実験 {ex.Name}");
            Out($"基準: {ex.Baseline}。目的: {string.Join("、", ex.Targets)}。守り: {string.Join("、", ex.Guards)}。パラメータの選択: {string.Join("、", ex.TuneOn)}");

            // ---- choose the listed parameters on the tuning data ----
            var chosen = new Dictionary<string, BeatChordOptions>();
            var chosenNote = new Dictionary<string, string>();
            var tuneTakes = ex.TuneOn.SelectMany(n => data[n]).Where(t => t.HasLabels).ToList();
            foreach (var c in ex.Candidates)
            {
                if (c.Choose.Length == 0 || c.ChooseParameter is null) { chosen[c.Name] = OptionsOf(baseOptions, c); continue; }
                var variants = c.Choose.ToDictionary(v => $"{c.ChooseParameter}={Inv(v)}", v => OptionsOf(baseOptions, c, v));
                var r = EvaluateSuite(tuneTakes, variants, "est", baseOptions, strokes, metrics, $"{c.Name} の選択");
                var best = variants.Keys.Select(k => (K: k, Acc: r[k].Where(x => x.Score.ScoredSeconds > 0).Select(x => x.Score.Accuracy).DefaultIfEmpty(0).Average(),
                        Ch: r[k].Average(x => x.Score.ChangesPerMinute)))
                    .OrderByDescending(x => x.Acc).ThenBy(x => x.Ch).First();
                chosen[c.Name] = variants[best.K];
                chosenNote[c.Name] = $"{best.K}（調整用の平均正解率 {best.Acc:P1}; 候補 " +
                    string.Join(" / ", variants.Keys.Select(k => $"{k}: {r[k].Where(x => x.Score.ScoredSeconds > 0).Select(x => x.Score.Accuracy).DefaultIfEmpty(0).Average():P1}")) + "）";
            }
            foreach (var (name, note) in chosenNote) Out($"- {name}: 選んだ値 {note}");

            // ---- every dataset of the experiment ----
            var names = ex.Targets.Concat(ex.Guards).Concat(ex.TuneOn).Distinct().ToList();
            var main = new Dictionary<string, Dictionary<string, SuiteResult[]>>();
            var refBeats = new Dictionary<string, Dictionary<string, SuiteResult[]>>();
            foreach (var name in names)
            {
                var d = entry[name];
                var takes = data[name].Where(t => t.HasLabels).ToList();
                if (takes.Count == 0) continue;
                string mode = d.Kind == "guitarset" ? "true" : "est";
                main[name] = EvaluateSuite(takes, chosen, mode, baseOptions, strokes, metrics, $"{name}（{BeatName(mode)}）");
                if (d.Kind != "guitarset" && takes.Any(t => t.Beats is { Count: > 1 }))
                    refBeats[name] = EvaluateSuite(takes, chosen, "true", baseOptions, strokes, metrics, $"{name}（正解の拍）");
            }

            // ---- per dataset tables ----
            foreach (var name in names.Where(main.ContainsKey))
            {
                var d = entry[name];
                var takes = data[name].Where(t => t.HasLabels).ToList();
                string mode = d.Kind == "guitarset" ? "true" : "est";
                var r = main[name];
                var b = r[ex.Baseline];
                Out($"\n## {name}（{d.Kind}{(d.Pattern is null ? "" : "/" + d.Pattern)}、{SplitName(d.Split)}、{BeatName(mode)}、{takes.Count} 曲）");
                Out("| 候補 | 正解率 | 曲ごとの差の平均 | ルート | 低音込み | 変わり目F | 切り替え/分（正解） | 回数の比 | 1拍のちらつき/分 |" + (refBeats.ContainsKey(name) ? " 正解の拍での正解率 |" : ""));
                Out("|---|---|---|---|---|---|---|---|---|" + (refBeats.ContainsKey(name) ? "---|" : ""));
                foreach (var c in ex.Candidates)
                {
                    var s = SuiteScore.Sum(r[c.Name].Select(x => x.Score));
                    var diffs = Paired(r[c.Name], b);
                    string delta = c.Name == ex.Baseline ? "基準" : diffs.Count == 0 ? "—" : Pt(diffs.Average());
                    string refCol = refBeats.TryGetValue(name, out var rb) ? $" {SuiteScore.Sum(rb[c.Name].Select(x => x.Score)).Accuracy:P1} |" : "";
                    Out($"| {c.Name} | {s.Accuracy:P1} | {delta} | {s.RootAccuracy:P1} | {Pc(s.BassAccuracy)} | {s.BoundaryF:0.000} | {s.ChangesPerMinute:0.0}（{s.RefChangesPerMinute:0.0}） | {s.ChangeRatio:0.00} | {s.FlickersPerMinute:0.0} |{refCol}");
                    foreach (var (res, beatsMode) in new[] { (r, mode) }.Concat(refBeats.TryGetValue(name, out var rb2) ? [(rb2, "true")] : Array.Empty<(Dictionary<string, SuiteResult[]>, string)>()))
                        for (int i = 0; i < takes.Count; i++)
                        {
                            var m = res[c.Name][i].Score;
                            perSong.AppendLine(string.Join(",", ex.Name, name, beatsMode, Quote(c.Name), takes[i].Name, Quote(takes[i].Group), F(m.Accuracy), F(m.RootAccuracy),
                                F(m.BassAccuracy), F(m.BoundaryF), m.PredChanges, m.RefChanges, m.Flickers, F(m.EvaluatedSeconds)));
                        }
                }
                if (d.Kind == "guitarset")
                {
                    var groups = takes.Select(t => t.Group).Distinct().Order().ToList();
                    var players = takes.Select(t => t.Player).Distinct().Order().ToList();
                    Out("\nジャンル別・演奏者別の正解率（基準との差）:");
                    Out("| 候補 | " + string.Join(" | ", groups) + " | " + string.Join(" | ", players.Select(p => "演奏者" + p)) + " |");
                    Out("|---|" + string.Concat(groups.Concat(players).Select(_ => "---|")));
                    foreach (var c in ex.Candidates)
                    {
                        string Cell(Func<SuiteTake, bool> use)
                        {
                            var idx = Enumerable.Range(0, takes.Count).Where(i => use(takes[i])).ToList();
                            double a = SuiteScore.Sum(idx.Select(i => r[c.Name][i].Score)).Accuracy, a0 = SuiteScore.Sum(idx.Select(i => b[i].Score)).Accuracy;
                            return c.Name == ex.Baseline ? $"{a:P1}" : $"{a:P1}（{Pt(a - a0)}）";
                        }
                        Out($"| {c.Name} | " + string.Join(" | ", groups.Select(g => Cell(t => t.Group == g))) + " | " + string.Join(" | ", players.Select(p => Cell(t => t.Player == p))) + " |");
                    }
                    Out("（パラメータは GuitarSet では選ばないので、演奏者ごとの交差検証で評価用に回る結果を合わせると全曲の結果と同じになる）");
                }
            }

            // ---- verdicts ----
            Out($"\n## 実験 {ex.Name} の合格判定");
            var t0 = config.Thresholds;
            var heads = ex.Targets.Select(n => "目的: " + n).Concat(ex.Guards.Select(n => "守り: " + n)).ToList();
            Out("| 候補 | " + string.Join(" | ", heads) + " | 総合 |");
            Out("|---|" + string.Concat(heads.Select(_ => "---|")) + "---|");
            var reasons = new List<string>();
            foreach (var c in ex.Candidates.Where(c => c.Name != ex.Baseline))
            {
                var targets = ex.Targets.Select(n => (Name: n, J: JudgeTarget(entry[n], main, n, c.Name, ex.Baseline, t0))).ToList();
                var guards = ex.Guards.Select(n => (Name: n, J: JudgeGuard(entry[n], main, data, n, c.Name, ex.Baseline, t0))).ToList();
                var overall = Verdict.Overall(targets, guards, ex.TargetRule);
                if (c.Reference && overall.Outcome == Outcome.Pass) overall = overall with { Reason = "（参考の候補）" + overall.Reason };
                Out($"| {c.Name}{(c.Reference ? "（参考）" : "")} | " + string.Join(" | ", targets.Concat(guards).Select(x => x.J.Mark)) + $" | **{overall.Mark}** |");
                reasons.Add($"- **{c.Name}**: {overall.Mark} — {overall.Reason}");
                foreach (var x in targets.Concat(guards)) reasons.Add($"  - {x.Name}: {x.J.Mark}（{x.J.Reason}）");
                foreach (var name in names.Where(main.ContainsKey))
                {
                    var s = SuiteScore.Sum(main[name][c.Name].Select(x => x.Score));
                    var diffs = Paired(main[name][c.Name], main[name][ex.Baseline]);
                    summaryCsv.AppendLine(string.Join(",", ex.Name, name, entry[name].Kind == "guitarset" ? "true" : "est", Quote(c.Name), F(s.Accuracy),
                        diffs.Count > 0 ? F(diffs.Average()) : "", F(s.RootAccuracy), F(s.BassAccuracy), F(s.BoundaryF), F(s.ChangesPerMinute),
                        F(s.RefChangesPerMinute), F(s.ChangeRatio), F(s.FlickersPerMinute), overall.Mark));
                }
            }
            Out("\n合否の理由:");
            foreach (var line in reasons) Out(line);
            Out($"\n（基準値: 再構成セットは平均 +{Inv(t0.SplicedMinMeanGainPt)} pt 以上かつ {t0.BootstrapLevel:P0}区間の下限 > {Inv(t0.SplicedCiLowerAbovePt)} pt（曲単位のブートストラップ {t0.BootstrapResamples} 回、シード {t0.BootstrapSeed}）。"
                + $"自分の録音は {t0.OwnMinShareNotWorse:P0} 以上の曲で同等以上（-{Inv(t0.OwnEqualTolerancePt)} pt まで同等）かつ {Inv(t0.OwnMaxSongLossPt)} pt 以上悪化する曲なし、{t0.OwnMinSongs} 曲未満は参考値。"
                + $"GuitarSet は全体 -{Inv(t0.GuitarSetMaxOverallLossPt)} pt・各ジャンル -{Inv(t0.GuitarSetMaxGenreLossPt)} pt まで。その他の守りは平均 -{Inv(t0.OtherGuardMaxMeanLossPt)} pt まで）");
        }

        // ---- regression check ----
        GoldenCheck(config, data, runDir, baseOptions, strokes, oldPipeline, Out, sensitivity);

        File.WriteAllText(Path.Combine(runDir, "per_song.csv"), perSong.ToString(), new UTF8Encoding(true));
        File.WriteAllText(Path.Combine(runDir, "summary.csv"), summaryCsv.ToString(), new UTF8Encoding(true));
        Out($"\n（所要時間 {(DateTime.Now - started).TotalMinutes:0.0} 分）");
        File.WriteAllText(Path.Combine(runDir, "report.md"), report.ToString(), new UTF8Encoding(false));
        Console.WriteLine($"\n結果: {runDir}（report.md, summary.csv, per_song.csv, golden_current/）");
        return 0;
    }

    private static string SplitName(string split) => split switch { "tune" => "調整用", "test" => "最終評価用", _ => "全体" };
    private static string BeatName(string mode) => mode == "true" ? "正解の拍" : "推定した拍";
    private static string Pc(double v) => double.IsNaN(v) ? "—" : v.ToString("P1");

    private static Judgement JudgeTarget(DatasetEntry d, Dictionary<string, Dictionary<string, SuiteResult[]>> main, string name, string candidate, string baseline, Thresholds t)
    {
        if (!main.TryGetValue(name, out var r)) return d.Kind == "own" ? Verdict.OwnTarget([], t) : new Judgement(Outcome.Reference, "評価できる曲なし");
        var diffs = Paired(r[candidate], r[baseline]);
        return d.Kind == "own" ? Verdict.OwnTarget(diffs, t) : Verdict.SplicedTarget(diffs, t);
    }

    private static Judgement JudgeGuard(DatasetEntry d, Dictionary<string, Dictionary<string, SuiteResult[]>> main, Dictionary<string, List<SuiteTake>> data,
        string name, string candidate, string baseline, Thresholds t)
    {
        if (!main.TryGetValue(name, out var r)) return new Judgement(Outcome.Reference, "評価できる曲なし");
        if (d.Kind != "guitarset") return Verdict.OtherGuard(Paired(r[candidate], r[baseline]), t);
        var takes = data[name].Where(x => x.HasLabels).ToList();
        double Acc(string key, Func<SuiteTake, bool> use) =>
            SuiteScore.Sum(Enumerable.Range(0, takes.Count).Where(i => use(takes[i])).Select(i => r[key][i].Score)).Accuracy;
        var genres = takes.Select(x => x.Group).Distinct().Order().ToDictionary(g => g, g => Acc(candidate, x => x.Group == g) - Acc(baseline, x => x.Group == g));
        return Verdict.GuitarSetGuard(Acc(candidate, _ => true) - Acc(baseline, _ => true), genres, t);
    }

    // ------------------------------------------------------------------ regression check

    /// <summary>
    /// The chord sequences of the songs listed in "golden": the app's current settings (ストロークごと) and the beat-wise
    /// baseline (estimated beats). Saved under golden_current/ of the run; compared with the saved ones (saved the first time).
    /// </summary>
    private static void GoldenCheck(SuiteConfig config, Dictionary<string, List<SuiteTake>> data, string runDir, BeatChordOptions baseOptions,
        StrokeQualityOptions strokes, Func<NoteActivations, double, float[], ChordAnalysis> oldPipeline, Action<string> Out, DetectionSensitivity sensitivity)
    {
        if (config.Golden.Length == 0) return;
        Out("\n# 回帰チェック（合否には使わない）");
        string current = Path.Combine(runDir, "golden_current");
        Directory.CreateDirectory(current);
        Directory.CreateDirectory(config.GoldenDir);
        foreach (var item in config.Golden)
        {
            var parts = item.Split('/', 2);
            var take = parts.Length == 2 && data.TryGetValue(parts[0], out var list) ? list.FirstOrDefault(t => t.Name == parts[1]) : null;
            if (take is null) { Out($"- {item}: 見つからない（データ名/曲名で指定）"); continue; }
            var l = LoadSuite(take);
            var outputs = new List<(string Setting, List<(double, double, string)> Names)>
            {
                ("app", Names(oldPipeline(l.Activations, l.Duration, l.Mono))),
                ("beat_baseline", Names(new BeatChordPipeline(baseOptions, null, strokes).Analyze(l.Activations, [], l.Mono, l.Duration))),
            };
            foreach (var (setting, names) in outputs)
            {
                string file = $"{parts[0]}__{parts[1]}.{setting}.txt";
                string text = Golden.Format(names);
                File.WriteAllText(Path.Combine(current, file), text);
                string saved = Path.Combine(config.GoldenDir, file);
                string label = setting == "app" ? "アプリの今の設定（ストロークごと）" : "拍ごと・推奨値・固定 0.97（推定した拍）";
                if (!File.Exists(saved))
                {
                    File.WriteAllText(saved, text);
                    Out($"- {item} {label}: 初回のため保存した（{names.Count} 区間）");
                    continue;
                }
                var diffs = Golden.Compare(File.ReadAllText(saved), text);
                if (diffs.Count == 0) Out($"- {item} {label}: 前回と同じ");
                else
                {
                    Out($"- {item} {label}: **前回と違う箇所 {diffs.Count}**（確認後 `--golden-update` で更新）");
                    foreach (var d in diffs.Take(40)) Out($"  - {d}");
                    if (diffs.Count > 40) Out($"  - …ほか {diffs.Count - 40} 箇所");
                }
            }
        }
    }

    private static int GoldenUpdate(SuiteConfig config)
    {
        var last = Directory.Exists(config.Out)
            ? Directory.GetDirectories(config.Out, "run_*").Where(d => Directory.Exists(Path.Combine(d, "golden_current"))).Order(StringComparer.Ordinal).LastOrDefault()
            : null;
        if (last is null) { Console.WriteLine("更新に使う実行結果がありません（先に --suite を実行してください）。"); return 2; }
        Directory.CreateDirectory(config.GoldenDir);
        foreach (var f in Directory.GetFiles(Path.Combine(last, "golden_current")))
        {
            string target = Path.Combine(config.GoldenDir, Path.GetFileName(f));
            var diffs = File.Exists(target) ? Golden.Compare(File.ReadAllText(target), File.ReadAllText(f)).Count : -1;
            File.Copy(f, target, overwrite: true);
            Console.WriteLine($"{Path.GetFileName(f)}: {(diffs < 0 ? "新しく保存" : diffs == 0 ? "変更なし" : $"{diffs} 箇所を更新")}");
        }
        Console.WriteLine($"保存したコード列を {last} の結果で更新しました（{config.GoldenDir}）。");
        return 0;
    }

    // ------------------------------------------------------------------ own recordings

    /// <summary>Draft labels with the app's current settings (ストロークごと), named as triads with slash bass, covering the whole take.</summary>
    private static int OwnDraft(string dir, DetectionSensitivity sensitivity, Func<NoteActivations, double, float[], ChordAnalysis> oldPipeline)
    {
        var names = OwnNames(dir);
        if (names.Count == 0) { Console.WriteLine($"{dir} に音声がありません。"); return 2; }
        var takes = names.Select(n => new SuiteTake("own", n, "own", "own", [], null, 4, 0, () => SuiteAudio.Load(OwnAudio(dir, n)!),
            Path.Combine(dir, "cache", n + ".act"), false)).ToList();
        EnsureSuiteCache(takes);
        var simplifier = new ChordSimplifier();
        var prepare = new BeatChordPipeline(SuiteBase(sensitivity), null, DetectionProfiles.StrokeQuality(sensitivity));
        foreach (var t in takes)
        {
            Console.WriteLine($"{t.Name}: 中身の形式 {AudioSniff.Detect(OwnAudio(dir, t.Name)!)}");
            var l = LoadSuite(t);
            var a = oldPipeline(l.Activations, l.Duration, l.Mono);
            var shown = simplifier.SimplifyTimeline(a.Chords, DisplayLevel.Basic, triadWithBass: true);
            var spans = new List<(double Start, double End, string Name)>();
            double at = 0;
            foreach (var c in shown)
            {
                if (c.StartSeconds > at + 1e-3) spans.Add((at, c.StartSeconds, "N"));
                double start = Math.Max(at, c.StartSeconds);
                if (c.EndSeconds > start) spans.Add((start, c.EndSeconds, c.Chord.IsNoChord ? "N" : c.Chord.Name));
                at = Math.Max(at, c.EndSeconds);
            }
            if (at < l.Duration - 1e-3) spans.Add((at, l.Duration, "N"));
            if (spans.Count > 0) spans[^1] = (spans[^1].Start, Math.Max(spans[^1].End, l.Duration), spans[^1].Name);
            string draft = Path.Combine(dir, t.Name + ".chords.draft.csv");
            File.WriteAllText(draft, $"# 下書き: アプリの今の設定（ストロークごと、三和音と分数コード）。直して {t.Name}.chords.csv として保存。自信のない区間は X\n" + SuiteLabels.Write(spans));
            Console.WriteLine($"  下書き: {draft}（{spans.Count} 区間、{l.Duration:0.0} 秒）");
            if (!File.Exists(Path.Combine(dir, t.Name + ".json")))
            {
                var ctx = prepare.Prepare(l.Activations, l.Mono, l.Duration);
                var bt = ctx.Beats;
                double first = bt.Beats.Count > bt.DownbeatIndex ? bt.Beats[bt.DownbeatIndex] : 0;
                string meta = Path.Combine(dir, t.Name + ".draft.json");
                File.WriteAllText(meta, JsonSerializer.Serialize(new
                {
                    bpm = Math.Round(bt.Bpm, 2), beatsPerBar = bt.BeatsPerBar, barOneSeconds = Math.Round(first, 3),
                    tags = new Dictionary<string, string> { ["speed"] = "", ["brushing"] = "", ["genre"] = "" },
                }, SuiteConfig.Json));
                Console.WriteLine($"  拍の下書き: {meta}（推定 BPM {bt.Bpm:0.0}。確かめて {t.Name}.json として保存）");
            }
        }
        return 0;
    }

    private static int OwnValidate(string dir)
    {
        var files = Directory.Exists(dir) ? Directory.GetFiles(dir, "*.chords.csv").Order(StringComparer.Ordinal).ToList() : [];
        if (files.Count == 0) { Console.WriteLine($"{dir} に <名前>.chords.csv がありません。"); return 2; }
        int bad = 0;
        foreach (var f in files)
        {
            string name = Path.GetFileName(f)[..^".chords.csv".Length];
            string? audio = OwnAudio(dir, name);
            if (audio is null) { Console.WriteLine($"✗ {name}: 音声（{name}.wav など）がありません"); bad++; continue; }
            var a = SuiteAudio.Load(audio);
            double duration = (double)a.FrameCount / a.SampleRate;
            var problems = SuiteLabels.Validate(File.ReadLines(f), duration);
            var (spans, _) = SuiteLabels.Read(File.ReadLines(f));
            double unknown = spans.Where(s => s.Unknown).Sum(s => s.End - s.Start);
            if (problems.Count == 0)
                Console.WriteLine($"✓ {name}: 問題なし（{spans.Count} 区間、音声 {duration:0.00} 秒、X {unknown:0.0} 秒、メタ情報 {(File.Exists(Path.Combine(dir, name + ".json")) ? "あり" : "なし")}）");
            else
            {
                bad++;
                Console.WriteLine($"✗ {name}: {problems.Count} 件");
                foreach (var p in problems) Console.WriteLine($"   - {p}");
            }
        }
        return bad == 0 ? 0 : 1;
    }
}
