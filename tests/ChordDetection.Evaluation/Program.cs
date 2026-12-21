// Chord detection evaluation against a labelled reference folder (WAV files + labels.csv).
// Usage: dotnet run --project tests/ChordDetection.Evaluation -- <folder> [--progression] [--sweep] [--ablate] [--csv results.csv]
//        dotnet run --project tests/ChordDetection.Evaluation -- --file <recording>   (timeline per profile, no labels)
//        dotnet run --project tests/ChordDetection.Evaluation -- --guitarset datasets/guitarset [--quick] [--limit N] [--report out.md] [--beats-csv out.csv] [--convert]
//          GuitarSet major/minor: old vs posterior pipeline, grid search on players 00-03, final measurement on 04-05 (see GuitarSet.cs)
// labels.csv columns: chord,file,notes_midi,pitch_classes   e.g. B7,B7.wav,47 51 57 59 66,D# F# A B
using System.Globalization;
using System.Text;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Chords;
using ChordDetection.Core.Diagnostics;
using ChordDetection.Core.Evaluation;
using ChordDetection.Core.Keys;
using ChordDetection.Core.Models;
using ChordDetection.Core.Notes;
using ChordDetection.Core.Segmentation;
using ChordDetection.Core.Signal;
using ChordDetection.Infrastructure.Audio;
using ChordDetection.Infrastructure.BasicPitch;
using ChordDetection.Infrastructure.Chroma;

Console.OutputEncoding = Encoding.UTF8;
var sensitivityArg = Enum.TryParse<DetectionSensitivity>(args.SkipWhile(a => a != "--sens").Skip(1).FirstOrDefault(), true, out var parsedSens)
    ? parsedSens : DetectionSensitivity.Normal;
// GuitarSet (major / minor): --guitarset datasets/guitarset [--convert] [--quick] [--limit N] [--report out.md] [--beats-csv out.csv]
//   [--noise-filters --out dir] [--root-cv --out dir] [--stay-check --out dir]
// Evaluation suite (eval_suite.json): --suite [cfg] [--limit N] | --own-draft [dir] | --own-validate [dir] | --golden-update (see SuiteRun.cs)
if (args.Contains("--structured-probe")) return GuitarSetEval.RunStructuredProbe(args, sensitivityArg);
if (args.Contains("--structured")) return GuitarSetEval.RunStructured(args, sensitivityArg);
if (args.Contains("--fast-change-draft")) return GuitarSetEval.RunFastChangeDraft(args, sensitivityArg);
if (args.Contains("--fast-change")) return GuitarSetEval.RunFastChange(args, sensitivityArg);
if (args.Contains("--speed-presets")) return GuitarSetEval.RunSpeedPresets(args, sensitivityArg);
if (args.Contains("--beat-position-study")) return GuitarSetEval.RunBeatPositionStudy(args, sensitivityArg);
if (args.Contains("--kappa-study")) return GuitarSetEval.RunKappaStudy(args, sensitivityArg);
if (args.Contains("--candidate-study")) return GuitarSetEval.RunCandidateStudy(args, sensitivityArg);
if (args.Contains("--brush-study")) return GuitarSetEval.RunBrushStudy(args, sensitivityArg);
if (args.Contains("--brush-train")) return GuitarSetEval.RunBrushTrain(args);
if (args.Contains("--brush-clf-eval")) return GuitarSetEval.RunBrushClfEval(args, sensitivityArg);
if (args.Contains("--brush-time-split")) return GuitarSetEval.RunBrushTimeSplit(args, sensitivityArg);
if (args.Contains("--brush-env-check")) return GuitarSetEval.RunBrushEnvCheck(args);
if (args.Contains("--app-display")) return GuitarSetEval.RunAppDisplay(args);
if (args.Contains("--app-consistency")) return GuitarSetEval.RunAppConsistency(sensitivityArg);
if (args.Contains("--app-defaults")) return GuitarSetEval.RunAppDefaults(args, sensitivityArg);
if (args.Contains("--suite") || args.Contains("--own-draft") || args.Contains("--own-validate") || args.Contains("--golden-update"))
{
    using var silentModel = new SilentModel();
    var finalStage = Stages(sensitivityArg)[^1];
    return GuitarSetEval.RunSuiteCommand(args, sensitivityArg, (act, duration, mono) => RunStage(silentModel, finalStage, sensitivityArg, act, duration, mono));
}
string? guitarSet = args.SkipWhile(a => a != "--guitarset").Skip(1).FirstOrDefault();
if (guitarSet is not null)
{
    using var silentModel = new SilentModel();
    var finalStage = Stages(sensitivityArg)[^1];
    return GuitarSetEval.Run(new GuitarSetEval.Settings(guitarSet, sensitivityArg, args.Contains("--convert"), args.Contains("--quick"),
            int.TryParse(args.SkipWhile(a => a != "--limit").Skip(1).FirstOrDefault(), out int limit) ? limit : 0,
            args.SkipWhile(a => a != "--report").Skip(1).FirstOrDefault(), args.SkipWhile(a => a != "--beats-csv").Skip(1).FirstOrDefault())
        {
            NoiseFiltersOut = args.Contains("--noise-filters") ? args.SkipWhile(a => a != "--out").Skip(1).FirstOrDefault() ?? "eval_results/noise_filters" : null,
            RootCvOut = args.Contains("--root-cv") ? args.SkipWhile(a => a != "--out").Skip(1).FirstOrDefault() ?? "eval_results/root_cv" : null,
            StayCheckOut = args.Contains("--stay-check") ? args.SkipWhile(a => a != "--out").Skip(1).FirstOrDefault() ?? "eval_results/stay_check" : null,
        },
        (act, duration, mono) => RunStage(silentModel, finalStage, sensitivityArg, act, duration, mono));
}
string? labelledFolder = args.SkipWhile(a => a != "--labelled").Skip(1).FirstOrDefault();
if (labelledFolder is not null && args.Contains("--compare"))
    return RunCompare(labelledFolder, sensitivityArg, args.SkipWhile(a => a != "--variants").Skip(1).FirstOrDefault(),
        args.SkipWhile(a => a != "--beats-csv").Skip(1).FirstOrDefault(), Environment.GetEnvironmentVariable("BEAT_TUNE"));
if (labelledFolder is not null) return RunLabelled(labelledFolder, sensitivityArg);
if (args.Contains("--selftest"))
{
    // beats.json: saved next to a take and read back unchanged; a missing or broken file gives null.
    string dir = Path.Combine(Path.GetTempPath(), "beat_sidecar_test");
    Directory.CreateDirectory(dir);
    string wav = Path.Combine(dir, "rec_test.wav");
    BeatSidecar.Save(wav, new ChordDetection.Core.Music.BarGrid(97, 3, 0.4375));
    var back = BeatSidecar.TryLoad(wav);
    string saved = File.ReadAllText(BeatSidecar.PathFor(wav));
    bool ok1 = back is { Bpm: 97, BeatsPerBar: 3, OffsetSeconds: 0.4375 } && File.Exists(Path.Combine(dir, "rec_test.beats.json"));
    File.WriteAllText(BeatSidecar.PathFor(wav), "{ broken");
    bool ok2 = BeatSidecar.TryLoad(wav) is null && BeatSidecar.TryLoad(Path.Combine(dir, "none.wav")) is null;
    Console.WriteLine($"{(ok1 ? "PASS" : "FAIL")} beats.json の保存と読み込みが一致する: {saved}");
    Console.WriteLine($"{(ok2 ? "PASS" : "FAIL")} 壊れた・無い beats.json は null");
    Directory.Delete(dir, true);
    return ok1 && ok2 ? 0 : 1;
}
string? onsetDebug = args.SkipWhile(a => a != "--debug-onsets").Skip(1).FirstOrDefault();
if (onsetDebug is not null)
{
    using var m = new BasicPitchModel();
    var mono = new AudioPreprocessor().Process(AudioFileLoader.Load(onsetDebug));
    var act = m.Predict(mono);
    var env = OnsetEnvelope.FromAudio(mono);
    var sq = new StrokeQuality(DetectionProfiles.StrokeQuality(sensitivityArg));
    foreach (double q in new[] { 0.5, 0.75, 0.9 })
        Console.WriteLine($"q{q}: " + string.Join(" ", env.Peaks(q).Take(16).Select(t => t.ToString("0.00", CultureInfo.InvariantCulture))));
    var spans = BeatAggregator.BrushStrokes(env, mono, act, sq, mono.Length / (double)BasicPitchConstants.SampleRate, DetectionProfiles.BeatsLegacy(sensitivityArg));
    Console.WriteLine("brush spans: " + string.Join(" ", spans.Take(10).Select(x => $"{x.Start:0.00}-{x.End:0.00}")));
    var chromaFrames = FrameChroma.FromActivations(act, DetectionProfiles.BeatsLegacy(sensitivityArg));
    for (int f = 0; f < chromaFrames.Count && chromaFrames.Times[f] < 1.1; f += 4)
        Console.WriteLine($"  frame {chromaFrames.Times[f]:0.00}: sum {Enumerable.Range(0, 12).Sum(pc => chromaFrames.Chroma[f * 12 + pc]):0.00}");
    foreach (double t in env.Peaks(0.75).Take(12))
    {
        var r = sq.Measure(t, t + 0.5, mono, 0, act);
        Console.WriteLine($"  {t:0.00}: rel {r.Reliability:0.00} votes {r.Votes:0.00} decay {r.DecayDb:0.0} flat {r.Flatness:0.00} harm {r.Harmonicity:0.00} onset {r.OnsetPeak:0.00} ent {r.Entropy:0.00}");
    }
    return 0;
}
string? comparePath = args.SkipWhile(a => a != "--file").Skip(1).FirstOrDefault();
if (comparePath is not null) return CompareOnRecording(comparePath);
if (args.Length == 0 || !Directory.Exists(args[0]))
{
    Console.WriteLine("usage: <reference folder with labels.csv> [--sweep] [--csv out.csv]");
    return 1;
}
string folder = args[0];
bool sweep = args.Contains("--sweep");
string? csvPath = args.SkipWhile(a => a != "--csv").Skip(1).FirstOrDefault();
string? sweepCsv = args.SkipWhile(a => a != "--sweep-csv").Skip(1).FirstOrDefault();
bool ablate = args.Contains("--ablate");

var parser = new ChordNameParser();
var simplifier = new ChordSimplifier();
var labels = new List<Label>();
foreach (var line in File.ReadAllLines(Path.Combine(folder, "labels.csv")).Skip(1))
{
    var cells = line.Split(',');
    if (cells.Length < 3 || !parser.TryParse(cells[0], out var chord)) { Console.WriteLine($"skip label: {line}"); continue; }
    var midi = cells[2].Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(int.Parse).ToArray();
    labels.Add(new Label(cells[0], cells[1], chord, midi, midi.Select(PitchClasses.Of).ToHashSet()));
}
Console.WriteLine($"{labels.Count} labelled files in {folder}");

// The model runs once per file; every variant decodes the same activations.
using var model = new BasicPitchModel();
var preprocessor = new AudioPreprocessor();
var chroma = new ChromaChordDetector();
var refiner = new ChordSequenceRefiner();
var keyEstimator = new KeyEstimator();
string[][] Progressions =
[
    ["C", "G", "Am", "F"], ["G", "D", "Em", "C"], ["C", "Am", "Dm", "G7"], ["Cmaj7", "Am7", "Dm7", "G7"],
    ["D", "Bm", "G", "A7"], ["Em", "C", "D", "B7"], ["Fmaj7", "Em7", "Dm7", "C"], ["Am", "E7", "Dm", "E"],
    ["A", "D", "E7", "A"], ["Gm", "Cm", "D7", "Gm"], ["F", "C7", "Fm", "C"], ["E", "A", "B7", "E"],
];
const double ProgressionStep = 2.0;
var inputs = new List<Input>();
foreach (var label in labels)
{
    var audio = AudioFileLoader.Load(Path.Combine(folder, label.File));
    var mono = preprocessor.Process(audio);
    inputs.Add(new Input(label, mono, model.Predict(mono), (double)mono.Length / BasicPitchConstants.SampleRate));
}

var progressionData = new Lazy<List<(string Name, NoteActivations Act, double Duration, List<ChordLabel> Labels)>>(BuildProgressions);
var results = new List<Result>();
var variants = Enum.GetValues<DetectionSensitivity>()
    .Select(s => new Variant(s.ToString(), DetectionProfiles.CreateService(model, s), DetectionProfiles.Scoring(s).PresenceThreshold, s))
    .ToList();

foreach (var v in variants)
    foreach (var input in inputs)
        results.Add(Evaluate(v.Name, AppPipeline(v.Service, input.Activations, input.Duration), input.Label, v.Presence, v.Sensitivity));
foreach (var input in inputs)
    results.Add(Evaluate("Chroma", refiner.Refine(chroma.Analyze(input.Mono)), input.Label, new ChordScoringOptions().PresenceThreshold, null));

// ----- per-file table -----
Console.WriteLine();
Console.WriteLine($"{"file",-10} {"正解",-7} " + string.Join(" ", results.Select(r => r.Variant).Distinct().Select(n => $"{n,-18}")));
foreach (var input in inputs)
{
    var row = results.Where(r => r.Label == input.Label).Select(r => $"{(r.Detailed ? "○" : r.Basic ? "△" : "×")}{r.Detected,-9}{(r.Confidence is { } c ? $"{c * 100,4:0}%" : "    -")}   ");
    Console.WriteLine($"{input.Label.File,-10} {input.Label.Chord,-7} " + string.Join(" ", row));
}
Console.WriteLine("○ = 詳細まで一致, △ = メジャー/マイナーまで一致, × = 不一致");

PrintSummary(results);

// ----- why the standard profile failed -----
Console.WriteLine();
Console.WriteLine("== 外れたファイル（Basic Pitch の各感度）: 足りない音・余分な音と、足りない音が落ちた段階 ==");
foreach (var r in results.Where(r => r.Variant != "Chroma" && !r.Detailed))
{
    Console.WriteLine($"[{r.Variant}] {r.Label.File,-10} 正解 {r.Label.Chord,-6} 判定 {r.Detected,-8} 不足 [{Names(r.Missing)}] 余分 [{Names(r.Extra)}]");
    foreach (var m in r.MissingWhy) Console.WriteLine($"    {m}");
}

if (csvPath is not null)
{
    var sb = new StringBuilder("variant,file,expected,detected,detailed,basic,confidence,recall,precision,missing,extra\n");
    foreach (var r in results)
        sb.AppendLine(string.Join(",", r.Variant, r.Label.File, r.Label.Chord, r.Detected, r.Detailed, r.Basic,
            r.Confidence?.ToString("0.000", CultureInfo.InvariantCulture) ?? "", r.Recall.ToString("0.000", CultureInfo.InvariantCulture),
            r.Precision.ToString("0.000", CultureInfo.InvariantCulture), Names(r.Missing), Names(r.Extra)));
    File.WriteAllText(csvPath, sb.ToString(), new UTF8Encoding(true));
    Console.WriteLine($"\nCSV: {csvPath}");
}

string? makeFolder = args.SkipWhile(a => a != "--make-folder").Skip(1).FirstOrDefault();
if (makeFolder is not null) return MakeFolder(makeFolder);
if (args.Contains("--progression")) RunProgressions();
if (args.Contains("--noisy")) RunNoisy(sensitivityArg, args.SkipWhile(a => a != "--segments-csv").Skip(1).FirstOrDefault());
string? tune = args.SkipWhile(a => a != "--tune").Skip(1).FirstOrDefault();
if (tune is not null) Tune(tune);
if (sweep || sweepCsv is not null) Sweep();
if (ablate) Ablate();
return 0;

// ===================================================================================

Result Evaluate(string variant, ChordAnalysis analysis, Label label, double presence, DetectionSensitivity? sensitivity)
{
    var shown = analysis.Chords.Where(c => !c.Chord.IsNoChord).ToList();
    var best = shown
        .GroupBy(c => c.Chord.NameWithoutBass)
        .OrderByDescending(g => g.Sum(c => c.EndSeconds - c.StartSeconds))
        .Select(g => g.OrderByDescending(c => c.EndSeconds - c.StartSeconds).First().Chord)
        .FirstOrDefault();

    var counted = analysis.Chords.Where(c => c.Segment is not null)
        .SelectMany(c => PitchClassProfile.CountedPitches(c.Segment, new HarmonicFilter(), presence))
        .Select(PitchClasses.Of).ToHashSet();
    var missing = label.PitchClasses.Except(counted).ToHashSet();
    var extra = counted.Except(label.PitchClasses).ToHashSet();
    double recall = (double)(label.PitchClasses.Count - missing.Count) / label.PitchClasses.Count;
    double precision = counted.Count == 0 ? 0 : (double)(counted.Count - extra.Count) / counted.Count;

    bool detailed = best is not null && best.Root == label.Chord.Root && best.Type!.Symbol == label.Chord.Type!.Symbol;
    bool basic = best is not null &&
        simplifier.Simplify(best, DisplayLevel.Basic).NameWithoutBass == simplifier.Simplify(label.Chord, DisplayLevel.Basic).NameWithoutBass;

    var why = new List<string>();
    if (sensitivity is { } s && missing.Count > 0)
    {
        var log = NoteDiagnostics.Explain(analysis, s);
        foreach (int pc in missing)
        {
            var rows = log.Where(x => PitchClasses.Of(x.Pitch) == pc).OrderBy(x => (int)x.Fate).ThenByDescending(x => x.FramePeak ?? 0).ToList();
            why.Add(rows.Count == 0
                ? $"{PitchClasses.Name(pc)}: AI もほぼ聞き取れていない（確率 0.1 未満）"
                : $"{PitchClasses.Name(pc)}: {NoteDiagnostics.FateName(rows[0].Fate)} — {PitchClasses.MidiName(rows[0].Pitch)} {rows[0].Reason}");
        }
    }
    return new Result(variant, label, best?.NameWithoutBass ?? "N.C.", detailed, basic, best?.Confidence, recall, precision, missing, extra, why,
        TrueProbability(analysis, label.Chord));
}

void PrintSummary(List<Result> rs)
{
    Console.WriteLine();
    Console.WriteLine($"{"方式・感度",-10} {"詳細一致",8} {"簡易一致",8} {"音の再現率",10} {"音の適合率",10} {"正解の確からしさ",14}");
    foreach (var g in rs.GroupBy(r => r.Variant))
        Console.WriteLine($"{g.Key,-10} {g.Count(r => r.Detailed),5}/{g.Count(),-2} {g.Count(r => r.Basic),5}/{g.Count(),-2} {g.Average(r => r.Recall),10:P0} {g.Average(r => r.Precision),10:P0} {g.Average(r => r.TrueProbability),14:P1}");
}

// ----- progressions built from the reference files (labelled timelines with chord changes) -----
List<(string Name, NoteActivations Act, double Duration, List<ChordLabel> Labels)> BuildProgressions()
{
    // Every chord lasts StepSeconds and is strummed twice (at 0 and half the step), so a correct result has
    // one chord per label: more chords than labels means the timeline is split up (細かく分かれすぎ).
    var built = new List<(string Name, NoteActivations Act, double Duration, List<ChordLabel> Labels)>();
    foreach (var p in Progressions)
    {
        var (mix, labelsOut) = MixProgression(p, 0);
        built.Add((string.Join("-", p), model.Predict(mix), (double)mix.Length / BasicPitchConstants.SampleRate, labelsOut));
    }
    return built;
}

// A progression played twice through: every chord lasts ProgressionStep and is strummed twice (at 0 and half the step);
// the previous strum rings 0.3 s into the next one. The first leadSeconds hold no chord (label N.C.).
(float[] Mix, List<ChordLabel> Labels) MixProgression(string[] p, double leadSeconds)
{
    const double TailSeconds = 0.3;
    var byName = inputs.ToDictionary(i => i.Label.ChordName);
    var sequence = p.Concat(p).ToArray();
    int sr = BasicPitchConstants.SampleRate;
    int step = (int)(ProgressionStep * sr), half = step / 2, tail = (int)(TailSeconds * sr), lead = (int)(leadSeconds * sr);
    var mix = new float[lead + step * sequence.Length + sr];
    var labelsOut = new List<ChordLabel>();
    if (leadSeconds > 0) labelsOut.Add(new ChordLabel(0, leadSeconds, ChordResult.NoChord));
    for (int i = 0; i < sequence.Length; i++)
    {
        var src = byName[sequence[i]].Mono;
        foreach (int start in new[] { lead + i * step, lead + i * step + half })
        {
            int length = Math.Min(src.Length, half + tail);
            for (int k = 0; k < length; k++)
            {
                double fade = k < half ? 1 : 1 - (double)(k - half) / tail; // the previous strum rings into the next one
                if (start + k < mix.Length) mix[start + k] += (float)(src[k] * fade);
            }
        }
        labelsOut.Add(new ChordLabel(leadSeconds + i * ProgressionStep, leadSeconds + (i + 1) * ProgressionStep, byName[sequence[i]].Label.Chord));
    }
    return (mix, labelsOut);
}

// ----- a labelled folder from the reference set: 120 BPM 4/4, one chord per bar, strums on beats 1 and 3 -----
int MakeFolder(string output)
{
    const double Lead = 1.0; // bar 1 starts here (one empty bar's worth of lead-in at 120 BPM would be 2 s; 1 s keeps it short)
    Directory.CreateDirectory(output);
    int written = 0;
    foreach (var kind in new[] { Disturbance.Clean, Disturbance.Brush, Disturbance.Mute })
    {
        for (int n = 0; n < Progressions.Length; n++)
        {
            var (mix, labelsOut) = MixProgression(Progressions[n], Lead);
            var noisy = Noisy.Apply(mix, kind, Lead, ProgressionStep, seed: n + 1);
            string name = $"{kind.ToString().ToLowerInvariant()}_{n + 1:00}_{string.Join("-", Progressions[n])}";
            string wav = Path.Combine(output, name + ".wav");
            using (var writer = new NAudio.Wave.WaveFileWriter(wav, NAudio.Wave.WaveFormat.CreateIeeeFloatWaveFormat(BasicPitchConstants.SampleRate, 1)))
                writer.WriteSamples(noisy, 0, noisy.Length);
            var csv = new StringBuilder($"# bpm=120 beats_per_bar=4 bar_one={Lead.ToString(CultureInfo.InvariantCulture)}\nstart_sec,end_sec,chord\n");
            foreach (var l in labelsOut)
                csv.AppendLine(string.Join(",", l.StartSeconds.ToString("0.###", CultureInfo.InvariantCulture),
                    l.EndSeconds.ToString("0.###", CultureInfo.InvariantCulture), l.Chord.IsNoChord ? "N" : l.Chord.Name));
            File.WriteAllText(Path.Combine(output, name + ".csv"), csv.ToString());
            BeatSidecar.Save(wav, new ChordDetection.Core.Music.BarGrid(120, 4, Lead));
            written++;
        }
    }
    Console.WriteLine($"{written} 組（wav・csv・beats.json）を書き出しました: {output}");
    return 0;
}

// ----- disturbances (ブラッシング・ミュート・ハム・雑音) and the new stages, switched on one by one -----
void RunNoisy(DetectionSensitivity sensitivity, string? segmentsCsv)
{
    const double Lead = 1.0;
    var stages = Stages(sensitivity);
    var kinds = Enum.GetValues<Disturbance>();
    var totals = stages.ToDictionary(st => st.Name, _ => new List<TimelineMetrics>());
    var csv = new StringBuilder("disturbance,progression,start_sec,end_sec,decay_db,flatness,harmonicity,onset_peak,entropy,votes,reliability,chord,confidence\n");
    Console.WriteLine();
    Console.WriteLine($"== 雑音・ブラッシング入りの進行（{Progressions.Length} 本 × {kinds.Length} 種類、感度 {sensitivity}）==");
    Console.WriteLine("正解率 = 10ms ごとのコード一致（詳細）、誤検出 = 正解が N.C. の所でコードを出した割合、ちらつき = 切り替わり回数/秒（正解の値）、遅れ = 正解の切り替わりから一番近い検出の切り替わりまで");
    foreach (var kind in kinds)
    {
        var takes = Progressions.Select((p, n) =>
        {
            var (mix, labelsOut) = MixProgression(p, Lead);
            var noisy = Noisy.Apply(mix, kind, Lead, ProgressionStep, seed: n + 1);
            var gated = AudioPreprocessor.ApplyNoiseGate(noisy, BasicPitchConstants.SampleRate, -50, 0.2); // as the app does
            return (Name: string.Join("-", p), Mono: gated, Act: model.Predict(gated), Duration: (double)gated.Length / BasicPitchConstants.SampleRate, Labels: labelsOut);
        }).ToList();

        Console.WriteLine($"\n[{kind}]");
        Console.WriteLine($"  {"段階",-28} {"正解率",7} {"誤検出",7} {"ちらつき/秒",12} {"遅れms",7} {"見逃し",5}");
        foreach (var st in stages)
        {
            var ms = new List<TimelineMetrics>();
            foreach (var t in takes)
            {
                var result = RunStage(model, st, sensitivity, t.Act, t.Duration, t.Mono);
                ms.Add(TimelineEvaluator.Measure(t.Labels, result.Chords, t.Duration, simplifier));
                if (segmentsCsv is not null && st.Name == stages[^1].Name)
                    foreach (var c in result.Chords)
                    {
                        var q = c.Segment?.Quality;
                        string F(double v) => double.IsNaN(v) ? "" : v.ToString("0.000", CultureInfo.InvariantCulture);
                        csv.AppendLine(string.Join(",", kind, t.Name, F(c.StartSeconds), F(c.EndSeconds),
                            F(q?.DecayDb ?? double.NaN), F(q?.Flatness ?? double.NaN), F(q?.Harmonicity ?? double.NaN),
                            F(q?.OnsetPeak ?? double.NaN), F(q?.Entropy ?? double.NaN), F(q?.Votes ?? double.NaN),
                            F(q?.Reliability ?? double.NaN), c.Chord.Name, F(c.Chord.Confidence ?? double.NaN)));
                    }
            }
            var m = TimelineMetrics.Sum(ms);
            totals[st.Name].Add(m);
            PrintMetrics(st.Name, m);
        }
    }
    Console.WriteLine("\n[全種類の合計]");
    Console.WriteLine($"  {"段階",-28} {"正解率",7} {"誤検出",7} {"ちらつき/秒",12} {"遅れms",7} {"見逃し",5}");
    foreach (var st in stages) PrintMetrics(st.Name, TimelineMetrics.Sum(totals[st.Name]));
    if (segmentsCsv is not null)
    {
        File.WriteAllText(segmentsCsv, csv.ToString(), new UTF8Encoding(true));
        Console.WriteLine($"\n区間ごとの CSV: {segmentsCsv}");
    }
}

int RunProgressions()
{
    var built = progressionData.Value;
    var evaluator = new ChordAccuracyEvaluator(simplifier);
    const double StepSeconds = 2.0;
    Console.WriteLine();
    Console.WriteLine($"== コード進行（参照データをつないだもの {built.Count} 本、各コード {StepSeconds} 秒・2 回ストローク）==");
    Console.WriteLine($"{"感度",-8} {"一致率(詳細)",12} {"一致率(簡易)",12} {"コード数/正解数",16}");
    foreach (var v in variants)
    {
        double labelled = 0, correctD = 0, correctB = 0; int found = 0, expected = 0;
        var worst = new List<string>();
        foreach (var (name, act, duration, labelsOut) in built)
        {
            var analysis = AppPipeline(v.Service, act, duration);
            var d = evaluator.Evaluate(labelsOut, analysis.Chords, DisplayLevel.Detailed);
            var b = evaluator.Evaluate(labelsOut, analysis.Chords, DisplayLevel.Basic);
            labelled += d.LabelledSeconds; correctD += d.CorrectSeconds; correctB += b.CorrectSeconds;
            var runs = Runs(analysis.Chords);
            int truth = labelsOut.Where((l, i) => i == 0 || labelsOut[i - 1].Chord.Name != l.Chord.Name).Count();
            found += runs.Count; expected += truth;
            if (d.Accuracy < 0.9 || runs.Count > truth)
                worst.Add($"{name}: {d.Accuracy:P0} {runs.Count}個  {string.Join(" ", runs.Select(r => $"{r.Start:0.0}:{r.Name}"))}");
        }
        Console.WriteLine($"{v.Name,-8} {correctD / labelled,12:P1} {correctB / labelled,12:P1} {found,8}/{expected}");
        foreach (var w in worst) Console.WriteLine($"    {w}");
    }
    return 0;
}

// Compares settings of one improvement per sensitivity: --tune evidence | roles | refiner
void Tune(string what)
{
    Console.WriteLine();
    Console.WriteLine($"== 設定の比較: {what} ==");
    foreach (var sens in Enum.GetValues<DetectionSensitivity>())
    {
        Console.WriteLine($"[{sens}]");
        var d = DetectionProfiles.Decoder(sens);
        var seg = DetectionProfiles.Segmenter(sens);
        var sc = DetectionProfiles.Scoring(sens);
        var ev = DetectionProfiles.Evidence(sens);
        ChordDetectionService Make(ActivationEvidenceOptions e, ChordScoringOptions c) =>
            new(model, decoder: new NoteDecoder(d), segmenter: new NoteSegmenter(seg), classifier: new RuleBasedChordClassifier(null, c),
                evidence: new ActivationEvidence(e));
        PrintMeasure("今の設定", Measure(DetectionProfiles.CreateService(model, sens), sc.PresenceThreshold));
        switch (what)
        {
            case "evidence":
                foreach (double w in new[] { 0.0, 0.3, 0.5, 0.8, 1.0 })
                foreach (double m in new[] { 0.1, 0.15, 0.2 })
                    PrintMeasure($"weight {w:0.0} min {m:0.00}", Measure(Make(new() { Weight = w, MinMeanActivation = m }, sc), sc.PresenceThreshold));
                break;
            case "roles":
                foreach (var (name, roles) in RoleSets())
                foreach (double nb in new[] { 1.0, 0.5 })
                    PrintMeasure($"{name} 隣 {nb:0.0}", Measure(Make(ev, sc with { Roles = roles, NeighborExtraFactor = nb }), sc.PresenceThreshold));
                break;
            case "refiner":
                foreach (double cp in new[] { 1.0, 1.5, 2.0 })
                foreach (double shortSec in new[] { 0.0, 0.6, 1.0 })
                foreach (double minChord in new[] { 0.0, 0.35, 0.5 })
                    PrintMeasure($"change {cp:0.0} short {shortSec:0.0} min {minChord:0.00}",
                        Measure(DetectionProfiles.CreateService(model, sens), sc.PresenceThreshold,
                            new ChordSequenceRefiner(new ChordSequenceOptions { ChangePenalty = cp, ShortSegmentSeconds = shortSec, MinChordSeconds = minChord })));
                break;
        }
    }
}

static IEnumerable<(string Name, ToneRoleWeights Roles)> RoleSets()
{
    yield return ("均等", new ToneRoleWeights());
    yield return ("R1.1 3rd1.3 5th0.7", new ToneRoleWeights { Root = 1.1, Third = 1.3, Fifth = 0.7 });
    yield return ("R1.0 3rd1.2 5th0.8", new ToneRoleWeights { Third = 1.2, Fifth = 0.8 });
    yield return ("R1.2 3rd1.2 5th0.6", new ToneRoleWeights { Root = 1.2, Third = 1.2, Fifth = 0.6 });
    yield return ("R1.1 3rd1.3 5th0.7 7th1.2", new ToneRoleWeights { Root = 1.1, Third = 1.3, Fifth = 0.7, Seventh = 1.2 });
    yield return ("R1.1 3rd1.3 5th0.7 7th0.8", new ToneRoleWeights { Root = 1.1, Third = 1.3, Fifth = 0.7, Seventh = 0.8 });
    yield return ("3rd1.2 のみ", new ToneRoleWeights { Third = 1.2 });
    yield return ("3rd1.2 7th1.2", new ToneRoleWeights { Third = 1.2, Seventh = 1.2 });
    yield return ("R1.2 のみ", new ToneRoleWeights { Root = 1.2 });
    yield return ("3rd1.3 7th1.3 5th0.9", new ToneRoleWeights { Third = 1.3, Seventh = 1.3, Fifth = 0.9 });
}

// One configuration on both data sets: reference files (exact chord, probability of the right chord) and progressions.
(int Detailed, double TrueProb, double ProgDetailed, int Found, int Expected) Measure(ChordDetectionService service, double presence, ChordSequenceRefiner? r = null)
{
    var rs = inputs.Select(i => Evaluate("m", AppPipeline(service, i.Activations, i.Duration, r), i.Label, presence, null)).ToList();
    var evaluator = new ChordAccuracyEvaluator(simplifier);
    double labelled = 0, correct = 0; int found = 0, expected = 0;
    foreach (var (_, act, duration, labelsOut) in progressionData.Value)
    {
        var analysis = AppPipeline(service, act, duration, r);
        var d = evaluator.Evaluate(labelsOut, analysis.Chords, DisplayLevel.Detailed);
        labelled += d.LabelledSeconds; correct += d.CorrectSeconds;
        found += Runs(analysis.Chords).Count;
        expected += labelsOut.Where((l, i) => i == 0 || labelsOut[i - 1].Chord.Name != l.Chord.Name).Count();
    }
    return (rs.Count(x => x.Detailed), rs.Average(x => x.TrueProbability), correct / labelled, found, expected);
}

void PrintMeasure(string name, (int Detailed, double TrueProb, double ProgDetailed, int Found, int Expected) m) =>
    Console.WriteLine($"{name,-40} 参照 {m.Detailed,2}/{inputs.Count} 確からしさ {m.TrueProb,6:P1} | 進行 {m.ProgDetailed,6:P1} コード {m.Found}/{m.Expected}");

static void PrintMetrics(string name, TimelineMetrics m) =>
    Console.WriteLine($"  {name,-28} {m.Accuracy,7:P1} {m.FalseRate,7:P1} {m.FlickerPerSecond,6:0.00}({m.TrueChangesPerSecond:0.00}) {m.LatencyMs,7:0} {m.Missed,5}");

// The new stages switched on one after the other (the last one = the defaults).
static List<Stage> Stages(DetectionSensitivity s)
{
    var quality = DetectionProfiles.StrokeQuality(s);
    // Overrides for tuning: STROKE_VOTES / STROKE_MERGE_BELOW environment variables.
    if (double.TryParse(Environment.GetEnvironmentVariable("STROKE_VOTES"), CultureInfo.InvariantCulture, out var votes)) quality = quality with { VotesForNoise = votes };
    if (double.TryParse(Environment.GetEnvironmentVariable("STROKE_MERGE_BELOW"), CultureInfo.InvariantCulture, out var mb)) quality = quality with { MergeBelow = mb };
    var off = new ChordStabilizerOptions { HoldEnabled = false, HysteresisEnabled = false, FillGapSeconds = 0 };
    return
    [
        new("変更前", null, new ChordSequenceOptions { UseStrokeReliability = false }, off),
        new("+見分け（HMM の重み）", quality with { MergeSegments = false }, new ChordSequenceOptions(), off),
        new("+区切りをまとめる", quality, new ChordSequenceOptions(), off),
        new("+隙間を埋める", quality, new ChordSequenceOptions(), off with { FillGapSeconds = new ChordStabilizerOptions().FillGapSeconds }),
        new("+判定保留", quality, new ChordSequenceOptions(), off with { FillGapSeconds = new ChordStabilizerOptions().FillGapSeconds, HoldEnabled = true }),
        new("+ヒステリシス 2区間", quality, new ChordSequenceOptions(), new ChordStabilizerOptions { MinSwitchSegments = 2 }),
        new("+ヒステリシス（既定）", quality, new ChordSequenceOptions(), new ChordStabilizerOptions()),
    ];
}

// One stage the way the app runs it: detection → context → key → context with key → stabiliser.
static ChordAnalysis RunStage(IPitchModel model, Stage st, DetectionSensitivity s, NoteActivations act, double duration, float[] mono)
{
    var service = new ChordDetectionService(model,
        decoder: new NoteDecoder(DetectionProfiles.Decoder(s)),
        segmenter: new NoteSegmenter(DetectionProfiles.Segmenter(s)),
        classifier: new RuleBasedChordClassifier(null, DetectionProfiles.Scoring(s)),
        evidence: new ActivationEvidence(DetectionProfiles.Evidence(s)),
        strokeQuality: st.Quality);
    var refiner = new ChordSequenceRefiner(st.Refiner);
    var analysis = service.AnalyzeActivations(act, duration, mono);
    var refined = refiner.Refine(analysis);
    var withKey = new KeyEstimator().Estimate(refined) is { } key ? refiner.Refine(analysis, key.Key) : refined;
    return new ChordStabilizer(st.Stabilizer).Stabilize(withKey);
}

// The old pipeline and variants of the beat-wise one on a labelled folder, in one table (major / minor / N).
// Variants: old, bp-beat, bp-beat-est, cqt-beat, bp-half, bp-bar (comma separated with --variants).
static int RunCompare(string folder, DetectionSensitivity s, string? variantList, string? beatsCsv, string? tune)
{
    using var model = new BasicPitchModel();
    var simplifier = new ChordSimplifier();
    var beatOptions = TuneBeats(DetectionProfiles.BeatsLegacy(s), tune);
    var all = new (string Key, string Name, Func<NoteActivations, double, float[], ChordDetection.Core.Music.BarGrid?, ChordAnalysis> Run)[]
    {
        ("old", "既存（ストロークごと）", (act, d, mono, grid) => RunStage(model, Stages(s)[^1], s, act, d, mono)),
        ("bp-beat", "新 BasicPitch×拍（BPM既知）", (act, d, mono, grid) => Beat(beatOptions, act, d, mono, grid)),
        ("bp-beat-est", "新 BasicPitch×拍（拍を推定）", (act, d, mono, grid) => Beat(beatOptions, act, d, mono, null)),
        ("cqt-beat", "新 CQT×拍（BPM既知）", (act, d, mono, grid) => Beat(beatOptions with { Chroma = ChromaSource.Cqt }, act, d, mono, grid)),
        ("bp-half", "新 BasicPitch×半拍（BPM既知）", (act, d, mono, grid) => Beat(beatOptions with { Unit = BeatUnit.HalfBeat }, act, d, mono, grid)),
        ("bp-bar", "新 BasicPitch×小節（BPM既知）", (act, d, mono, grid) => Beat(beatOptions with { Unit = BeatUnit.Bar }, act, d, mono, grid)),
    };
    var wanted = variantList?.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).ToHashSet();
    var variants = all.Where(v => wanted is null || wanted.Contains(v.Key)).ToList();

    ChordAnalysis Beat(BeatChordOptions o, NoteActivations act, double d, float[] mono, ChordDetection.Core.Music.BarGrid? grid) =>
        new ChordDetectionService(model,
            decoder: new NoteDecoder(DetectionProfiles.Decoder(s)),
            beats: new BeatChordPipeline(o, null, DetectionProfiles.StrokeQuality(s))).AnalyzeActivations(act, d, mono, grid);

    var results = new Dictionary<(string Group, string Variant), List<(TimelineMetrics M, double Bar)>>();
    var csv = new StringBuilder("file," + BeatRow.CsvHeader + "\n");
    var files = Directory.GetFiles(folder, "*.csv").Order().ToList();
    Console.WriteLine($"{files.Count} 個の正解ファイル（感度 {s}）{(tune is null ? "" : $"  調整: {tune}")}");
    foreach (var csvPath in files)
    {
        var audioPath = Directory.GetFiles(folder, Path.GetFileNameWithoutExtension(csvPath) + ".*")
            .FirstOrDefault(f => !f.EndsWith(".csv", StringComparison.OrdinalIgnoreCase) && !f.EndsWith(".json", StringComparison.OrdinalIgnoreCase));
        if (audioPath is null) continue;
        var lines = File.ReadAllLines(csvPath);
        var labels = ChordAccuracyEvaluator.ParseLabels(lines); // "N" = no chord
        var grid = BeatSidecar.TryLoad(audioPath) ?? GridFromComment(lines);
        double barSeconds = grid?.BarSeconds ?? 2.0;
        var mono = new AudioPreprocessor().Process(AudioFileLoader.Load(audioPath));
        var act = model.Predict(mono);
        double duration = (double)mono.Length / BasicPitchConstants.SampleRate;
        string group = Path.GetFileName(csvPath).Split('_')[0];
        foreach (var v in variants)
        {
            var analysis = v.Run(act, duration, mono, grid);
            if (Environment.GetEnvironmentVariable("BEAT_VERBOSE") is not null && analysis.Beats is { } bt)
                Console.WriteLine($"  {Path.GetFileName(audioPath)} [{v.Key}] BPM {bt.Bpm:0.0} 拍 {bt.Beats.Count} 個 先頭 {string.Join(" ", bt.Beats.Take(5).Select(b => b.ToString("0.00", CultureInfo.InvariantCulture)))}");
            var m = TimelineEvaluator.Measure(labels, analysis.Chords, duration, simplifier, DisplayLevel.Basic);
            foreach (var g in new[] { group, "全体" })
            {
                if (!results.TryGetValue((g, v.Name), out var list)) results[(g, v.Name)] = list = [];
                list.Add((m, barSeconds));
            }
            if (beatsCsv is not null && v.Key == variants.First(x => x.Key != "old").Key && analysis.BeatRows is { } rows)
                foreach (var r in rows) csv.AppendLine(Path.GetFileName(audioPath) + "," + r.ToCsv());
        }
    }

    foreach (var g in results.Keys.Select(k => k.Group).Distinct().OrderBy(g => g == "全体" ? 1 : 0).ThenBy(g => g))
    {
        Console.WriteLine($"\n[{g}]");
        Console.WriteLine($"  {"方式",-30} {"正解率(N込み)",12} {"コード部分",9} {"誤検出",7} {"ちらつき/小節（正解）",20}");
        foreach (var v in variants)
        {
            if (!results.TryGetValue((g, v.Name), out var list)) continue;
            var m = TimelineMetrics.Sum(list.Select(x => x.M));
            double bar = list.Average(x => x.Bar);
            Console.WriteLine($"  {v.Name,-30} {m.OverallAccuracy,12:P1} {m.Accuracy,9:P1} {m.FalseRate,7:P1} {m.FlickerPerBar(bar),10:0.00}（{m.TrueChangesPerBar(bar):0.00}）");
        }
    }
    if (beatsCsv is not null)
    {
        File.WriteAllText(beatsCsv, csv.ToString(), new UTF8Encoding(true));
        Console.WriteLine($"\n拍ごとの CSV: {beatsCsv}");
    }
    return 0;
}

// "# bpm=120 beats_per_bar=4 bar_one=1.0" at the top of a label file.
static ChordDetection.Core.Music.BarGrid? GridFromComment(string[] lines)
{
    foreach (var line in lines.Where(l => l.TrimStart().StartsWith('#')))
    {
        var pairs = line.TrimStart('#', ' ').Split(' ', StringSplitOptions.RemoveEmptyEntries)
            .Select(p => p.Split('=')).Where(p => p.Length == 2).ToDictionary(p => p[0], p => p[1]);
        if (pairs.TryGetValue("bpm", out var b) && double.TryParse(b, CultureInfo.InvariantCulture, out var bpm))
        {
            int perBar = pairs.TryGetValue("beats_per_bar", out var pb) && int.TryParse(pb, out var x) ? x : 4;
            double one = pairs.TryGetValue("bar_one", out var o) && double.TryParse(o, CultureInfo.InvariantCulture, out var y) ? y : 0;
            return new ChordDetection.Core.Music.BarGrid(bpm, perBar, one);
        }
    }
    return null;
}

// BEAT_TUNE="Temperature=0.1;SelfTransition=0.9" overrides numeric settings of the beat-wise pipeline for tuning runs.
static BeatChordOptions TuneBeats(BeatChordOptions o, string? tune)
{
    if (string.IsNullOrWhiteSpace(tune)) return o;
    foreach (var pair in tune.Split(';', StringSplitOptions.RemoveEmptyEntries))
    {
        var kv = pair.Split('=');
        var prop = typeof(BeatChordOptions).GetProperty(kv[0].Trim());
        if (prop is null || kv.Length != 2) throw new ArgumentException($"unknown setting {pair}");
        object value = prop.PropertyType == typeof(int) ? int.Parse(kv[1], CultureInfo.InvariantCulture)
            : prop.PropertyType == typeof(bool) ? bool.Parse(kv[1])
            : double.Parse(kv[1], CultureInfo.InvariantCulture);
        var copy = o with { };
        prop.SetValue(copy, value); // init-only setters are settable through reflection on a fresh copy
        o = copy;
    }
    return o;
}

// Recordings with answers: every x.wav (or other audio) with an x.csv (start_sec,end_sec,chord) in the folder.
static int RunLabelled(string folder, DetectionSensitivity s)
{
    using var model = new BasicPitchModel();
    var simplifier = new ChordSimplifier();
    var stages = Stages(s);
    var totals = stages.ToDictionary(st => st.Name, _ => new List<TimelineMetrics>());
    foreach (var csvPath in Directory.GetFiles(folder, "*.csv"))
    {
        var audioPath = Directory.GetFiles(folder, Path.GetFileNameWithoutExtension(csvPath) + ".*")
            .FirstOrDefault(f => !f.EndsWith(".csv", StringComparison.OrdinalIgnoreCase));
        if (audioPath is null) continue;
        var labels = ChordAccuracyEvaluator.ParseLabels(File.ReadAllLines(csvPath));
        var mono = new AudioPreprocessor().Process(AudioFileLoader.Load(audioPath));
        var act = model.Predict(mono);
        double duration = (double)mono.Length / BasicPitchConstants.SampleRate;
        Console.WriteLine($"\n[{Path.GetFileName(audioPath)}] {duration:0.0} 秒");
        Console.WriteLine($"  {"段階",-28} {"正解率",7} {"誤検出",7} {"ちらつき/秒",12} {"遅れms",7} {"見逃し",5}");
        foreach (var st in stages)
        {
            var m = TimelineEvaluator.Measure(labels, RunStage(model, st, s, act, duration, mono).Chords, duration, simplifier);
            totals[st.Name].Add(m);
            PrintMetrics(st.Name, m);
        }
    }
    Console.WriteLine("\n[合計]");
    foreach (var st in stages) PrintMetrics(st.Name, TimelineMetrics.Sum(totals[st.Name]));
    return 0;
}

// Same order as the app: context → key from the result → context with the key.
ChordAnalysis AppPipeline(ChordDetectionService service, NoteActivations act, double duration, ChordSequenceRefiner? r = null)
{
    r ??= refiner;
    var analysis = service.AnalyzeActivations(act, duration);
    var refined = r.Refine(analysis);
    return keyEstimator.Estimate(refined) is { } key ? r.Refine(analysis, key.Key) : refined;
}

// Consecutive non-N.C. chords with the same name (without bass) merged, as the timeline shows them.
static List<(double Start, string Name)> Runs(IReadOnlyList<DetectedChord> chords)
{
    var runs = new List<(double Start, string Name)>();
    foreach (var c in chords.Where(c => !c.Chord.IsNoChord).OrderBy(c => c.StartSeconds))
        if (runs.Count == 0 || runs[^1].Name != c.Chord.NameWithoutBass) runs.Add((c.StartSeconds, c.Chord.NameWithoutBass));
    return runs;
}

// Duration-weighted probability the analysis gave to the labelled chord (N.C. segments count as 0).
static double TrueProbability(ChordAnalysis analysis, ChordResult expected)
{
    double total = 0, sum = 0;
    foreach (var c in analysis.Chords)
    {
        double d = c.EndSeconds - c.StartSeconds;
        total += d;
        sum += d * (c.Chord.Candidates.FirstOrDefault(x => x.Chord.Root == expected.Root && x.Chord.Type?.Symbol == expected.Type!.Symbol)?.Probability ?? 0);
    }
    return total > 0 ? sum / total : 0;
}

void Sweep()
{
    Console.WriteLine();
    Console.WriteLine("== 設定の探索（AI の出力を使い回し、デコード以降を組み合わせごとに実行） ==");
    var rows = new List<(string Name, int Detailed, int Basic, double Recall, double Precision)>();
    foreach (double frame in new[] { 0.2, 0.3, 0.4, 0.5 })
    foreach (double onset in new[] { 0.4, 0.5, 0.6, 0.7 })
    foreach (double minAmp in new[] { 0.2, 0.3, 0.4 })
    foreach (double presence in new[] { 0.10, 0.15, 0.20, 0.25 })
    foreach (bool harmonics in new[] { true, false })
    {
        var service = new ChordDetectionService(model,
            decoder: new NoteDecoder(new NoteDecoderOptions { FrameThreshold = frame, OnsetThreshold = onset, MinFrequencyHz = DetectionProfiles.LowCutHz }),
            segmenter: new NoteSegmenter(new NoteSegmenterOptions { MinAmplitude = minAmp }),
            classifier: new RuleBasedChordClassifier(null, new ChordScoringOptions { PresenceThreshold = presence }),
            disableHarmonicFilter: !harmonics);
        var rs = inputs.Select(i => Evaluate("sweep", refiner.Refine(service.AnalyzeActivations(i.Activations, i.Duration)), i.Label, presence, null)).ToList();
        rows.Add(($"frame {frame:0.0} onset {onset:0.0} minAmp {minAmp:0.0} presence {presence:0.00} 倍音{(harmonics ? "ON " : "OFF")}",
            rs.Count(r => r.Detailed), rs.Count(r => r.Basic), rs.Average(r => r.Recall), rs.Average(r => r.Precision)));
    }
    double F(double r, double p) => r + p == 0 ? 0 : 2 * r * p / (r + p);
    foreach (var r in rows.OrderByDescending(r => r.Detailed).ThenByDescending(r => r.Basic).ThenByDescending(r => F(r.Recall, r.Precision)).Take(10))
        Console.WriteLine($"{r.Name}  詳細 {r.Detailed}/{inputs.Count}  簡易 {r.Basic}/{inputs.Count}  再現率 {r.Recall:P0}  適合率 {r.Precision:P0}");
    if (sweepCsv is not null)
        File.WriteAllLines(sweepCsv, rows.Select(r => $"{r.Name},{r.Detailed},{r.Basic},{r.Recall:0.000},{r.Precision:0.000}"), new UTF8Encoding(true));
    var current = rows.First(r => r.Name.StartsWith("frame 0.4 onset 0.6 minAmp 0.4 presence 0.15 倍音ON"));
    Console.WriteLine($"（今の標準）{current.Name}  詳細 {current.Detailed}/{inputs.Count}  簡易 {current.Basic}/{inputs.Count}  再現率 {current.Recall:P0}  適合率 {current.Precision:P0}");
}

// 厳しめ（Strict）の各設定を1つずつ標準に戻して、どれが正解数を下げているかを調べる。
void Ablate()
{
    Console.WriteLine();
    Console.WriteLine("== 厳しめの切り分け（1項目ずつ標準の値に戻す） ==");
    var strictDecoder = DetectionProfiles.Decoder(DetectionSensitivity.Strict);
    var strictSegmenter = DetectionProfiles.Segmenter(DetectionSensitivity.Strict);
    var strictScoring = DetectionProfiles.Scoring(DetectionSensitivity.Strict);
    var normalDecoder = DetectionProfiles.Decoder(DetectionSensitivity.Normal);
    var normalSegmenter = DetectionProfiles.Segmenter(DetectionSensitivity.Normal);
    var normalScoring = DetectionProfiles.Scoring(DetectionSensitivity.Normal);
    var cases = new (string Name, NoteDecoderOptions D, NoteSegmenterOptions S, ChordScoringOptions C)[]
    {
        ("厳しめそのまま", strictDecoder, strictSegmenter, strictScoring),
        ("onset 0.7→0.6", strictDecoder with { OnsetThreshold = normalDecoder.OnsetThreshold }, strictSegmenter, strictScoring),
        ("frame 0.5→0.4", strictDecoder with { FrameThreshold = normalDecoder.FrameThreshold }, strictSegmenter, strictScoring),
        ("推測onsetをON", strictDecoder with { InferOnsets = true }, strictSegmenter, strictScoring),
        ("Melodia を ON", strictDecoder with { MelodiaTrick = true }, strictSegmenter, strictScoring),
        ("推測onset+Melodia ON", strictDecoder with { InferOnsets = true, MelodiaTrick = true }, strictSegmenter, strictScoring),
        ("上限 700→1000Hz", strictDecoder with { MaxFrequencyHz = normalDecoder.MaxFrequencyHz }, strictSegmenter, strictScoring),
        ("残り 0.15→0.3", strictDecoder, strictSegmenter with { SustainedNoteWeight = normalSegmenter.SustainedNoteWeight }, strictScoring),
        ("presence 0.25→0.15", strictDecoder, strictSegmenter, normalScoring),
        ("標準", normalDecoder, normalSegmenter, normalScoring),
        ("標準 frame 0.3", normalDecoder with { FrameThreshold = 0.3 }, normalSegmenter, normalScoring),
        ("標準 frame 0.2", normalDecoder with { FrameThreshold = 0.2 }, normalSegmenter, normalScoring),
    };
    foreach (var (name, d, s, c) in cases)
    {
        var service = new ChordDetectionService(model, decoder: new NoteDecoder(d), segmenter: new NoteSegmenter(s), classifier: new RuleBasedChordClassifier(null, c));
        var rs = inputs.Select(i => Evaluate(name, refiner.Refine(service.AnalyzeActivations(i.Activations, i.Duration)), i.Label, c.PresenceThreshold, null)).ToList();
        var wrong = rs.Where(r => !r.Detailed).Select(r => $"{r.Label.Chord}→{r.Detected}");
        Console.WriteLine($"{name,-22} 詳細 {rs.Count(r => r.Detailed),2}/{rs.Count}  再現率 {rs.Average(r => r.Recall):P0}  外れ: {string.Join(" ", wrong)}");
    }
}

// Unlabelled recording: the chord timeline with the former 標準 and every current profile, side by side.
static int CompareOnRecording(string path)
{
    using var model = new BasicPitchModel();
    var mono = new AudioPreprocessor().Process(AudioFileLoader.Load(path));
    var activations = model.Predict(mono);
    double duration = (double)mono.Length / BasicPitchConstants.SampleRate;
    var refiner = new ChordSequenceRefiner();
    var simplifier = new ChordSimplifier();
    var alsoShown = new HashSet<string>(StringComparer.Ordinal) { "7", "M7", "m7", "m7b5", "6", "add9", "sus4", "7sus4", "aug", "dim" };
    var former = new ChordDetectionService(model,
        decoder: new NoteDecoder(new NoteDecoderOptions { MinFrequencyHz = DetectionProfiles.LowCutHz }),
        segmenter: new NoteSegmenter(new NoteSegmenterOptions()),
        classifier: new RuleBasedChordClassifier(null, new ChordScoringOptions()));
    // 標準 before the activation evidence and tone weights (decoder etc. as now).
    var previous = new ChordDetectionService(model,
        decoder: new NoteDecoder(DetectionProfiles.Decoder(DetectionSensitivity.Normal)),
        segmenter: new NoteSegmenter(DetectionProfiles.Segmenter(DetectionSensitivity.Normal)),
        classifier: new RuleBasedChordClassifier(null, DetectionProfiles.Scoring(DetectionSensitivity.Normal) with { Roles = new() }));
    var oldRefiner = new ChordSequenceRefiner(new ChordSequenceOptions { ChangePenalty = 1.0, ShortSegmentSeconds = 0, MinChordSeconds = 0 });
    var variants = new List<(string Name, ChordDetectionService Service, ChordSequenceRefiner Refiner)>
    {
        ("旧標準", former, oldRefiner),
        ("前回の標準（確率の補助・重みなし）", previous, oldRefiner),
        ("Normal + 補正 change1.0", DetectionProfiles.CreateService(model, DetectionSensitivity.Normal), oldRefiner),
    };
    foreach (var (cp, sh, mc) in new[] { (1.5, 0.6, 0.35), (2.0, 0.0, 0.0), (2.0, 0.6, 0.35), (2.0, 0.6, 0.5) })
        variants.Add(($"Normal + 補正 change{cp} short{sh} min{mc}", DetectionProfiles.CreateService(model, DetectionSensitivity.Normal),
            new ChordSequenceRefiner(new ChordSequenceOptions { ChangePenalty = cp, ShortSegmentSeconds = sh, MinChordSeconds = mc })));
    variants.AddRange(Enum.GetValues<DetectionSensitivity>().Select(s => (s.ToString() + "（既定）", DetectionProfiles.CreateService(model, s), refiner)));

    var keyEstimator = new KeyEstimator();
    Console.WriteLine($"{Path.GetFileName(path)}  {duration:0.0} 秒（表示と同じく簡易レベル＋7th など）");
    foreach (var (name, service, r) in variants)
    {
        var raw = service.AnalyzeActivations(activations, duration, mono);
        var first = r.Refine(raw);
        var analysis = keyEstimator.Estimate(first) is { } key ? r.Refine(raw, key.Key) : first;
        var shown = simplifier.SimplifyTimeline(analysis.Chords, DisplayLevel.Basic, alsoShown: alsoShown);
        double nc = analysis.Chords.Where(c => c.Chord.IsNoChord).Sum(c => c.EndSeconds - c.StartSeconds);
        var chords = shown.Where(c => !c.Chord.IsNoChord).ToList();
        Console.WriteLine($"\n[{name}] コード {chords.Count} 個 / N.C. の時間 {nc:0.0} 秒 / 平均の確からしさ {chords.Average(c => c.Chord.Confidence ?? 0):P0}");
        Console.WriteLine("  " + string.Join("  ", chords.Select(c => $"{c.StartSeconds:0.0}:{c.Name}")));
    }
    foreach (var (bname, unit) in new[] { ("拍ごと（拍を推定）", BeatUnit.Beat), ("拍ごと・半拍（拍を推定）", BeatUnit.HalfBeat) })
    {
        var service = new ChordDetectionService(model, decoder: new NoteDecoder(DetectionProfiles.Decoder(DetectionSensitivity.Normal)),
            beats: new BeatChordPipeline(DetectionProfiles.BeatsLegacy(DetectionSensitivity.Normal) with { Unit = unit }, null, DetectionProfiles.StrokeQuality(DetectionSensitivity.Normal)));
        var analysis = service.AnalyzeActivations(activations, duration, mono);
        if (Environment.GetEnvironmentVariable("BEATS_CSV") is { } beatsOut && unit == BeatUnit.Beat && analysis.BeatRows is { } rows)
            File.WriteAllLines(beatsOut, [BeatRow.CsvHeader, .. rows.Select(r => r.ToCsv())], new UTF8Encoding(true));
        var shown = simplifier.SimplifyTimeline(analysis.Chords, DisplayLevel.Basic, alsoShown: alsoShown);
        double nc = analysis.Chords.Where(c => c.Chord.IsNoChord).Sum(c => c.EndSeconds - c.StartSeconds);
        var chords = shown.Where(c => !c.Chord.IsNoChord).ToList();
        Console.WriteLine($"\n[{bname}] コード {chords.Count} 個 / N.C. の時間 {nc:0.0} 秒 / BPM {analysis.Beats?.Bpm:0.0} / 平均の確からしさ {chords.Average(c => c.Chord.Confidence ?? 0):P0}");
        Console.WriteLine("  " + string.Join("  ", chords.Select(c => $"{c.StartSeconds:0.0}:{c.Name}")));
    }
    foreach (var st in Stages(DetectionSensitivity.Normal))
    {
        var analysis = RunStage(model, st, DetectionSensitivity.Normal, activations, duration, mono);
        var shown = simplifier.SimplifyTimeline(analysis.Chords, DisplayLevel.Basic, alsoShown: alsoShown);
        double nc = analysis.Chords.Where(c => c.Chord.IsNoChord).Sum(c => c.EndSeconds - c.StartSeconds);
        var chords = shown.Where(c => !c.Chord.IsNoChord).ToList();
        int brushed = analysis.Chords.Count(c => c.Segment?.Quality is { IsBrushing: true });
        Console.WriteLine($"\n[Normal {st.Name}] コード {chords.Count} 個 / N.C. の時間 {nc:0.0} 秒 / 平均の確からしさ {chords.Average(c => c.Chord.Confidence ?? 0):P0} / ブラッシングと見た区間 {brushed}");
        Console.WriteLine("  " + string.Join("  ", chords.Select(c => $"{c.StartSeconds:0.0}:{c.Name}")));
    }
    return 0;
}

static string Names(IEnumerable<int> pcs) => string.Join(" ", pcs.Order().Select(PitchClasses.Name));

record Label(string Chord_, string File, ChordResult Chord, int[] Midi, HashSet<int> PitchClasses)
{
    public string ChordName => Chord_;
}
record Stage(string Name, StrokeQualityOptions? Quality, ChordSequenceOptions Refiner, ChordStabilizerOptions Stabilizer);
record Input(Label Label, float[] Mono, NoteActivations Activations, double Duration);
record Variant(string Name, ChordDetectionService Service, double Presence, DetectionSensitivity Sensitivity);
record Result(string Variant, Label Label, string Detected, bool Detailed, bool Basic, double? Confidence,
    double Recall, double Precision, HashSet<int> Missing, HashSet<int> Extra, List<string> MissingWhy, double TrueProbability);
