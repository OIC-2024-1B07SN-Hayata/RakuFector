using System.Collections.Concurrent;
using System.Globalization;
using System.Text;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Evaluation;
using ChordDetection.Core.Models;
using ChordDetection.Infrastructure.Audio;
using ChordDetection.Infrastructure.BasicPitch;

/// <summary>
/// GuitarSet evaluation of the note-based (旧) and the beat-wise posterior (新) pipelines, major / minor.
/// Layout (not in the repository; datasets/ is git-ignored):
///   datasets/guitarset/annotation/*.jams
///   datasets/guitarset/audio_mono-pickup_mix/*_mix.wav        (mono pickup mix), or instead
///   datasets/guitarset/audio_hex-pickup_original/*_hex.wav    (6 channels, one per string: summed to mono here)
/// Written by this tool:
///   datasets/guitarset/converted/&lt;name&gt;.labels.csv  (# bpm=…, start_sec,end_sec,chord; X = not scored)
///   datasets/guitarset/converted/&lt;name&gt;.beats.csv   (time_sec,position,beats_per_bar)
///   datasets/guitarset/cache/&lt;name&gt;.act             (Basic Pitch output, reused by every run)
/// Players 00–03 tune the parameters (grid search), players 04–05 are measured once with the chosen values.
/// </summary>
public static partial class GuitarSetEval
{
    public sealed record Settings(string Root, DetectionSensitivity Sensitivity, bool ConvertOnly, bool QuickGrid, int Limit,
        string? ReportPath, string? BeatsCsvPath)
    {
        /// <summary>Run the note-filter experiment (F1–F5) instead, writing into this folder.</summary>
        public string? NoiseFiltersOut { get; init; }

        /// <summary>Run the cross-validation and root experiment instead, writing into this folder.</summary>
        public string? RootCvOut { get; init; }

        /// <summary>Run the stay / display check instead, writing into this folder.</summary>
        public string? StayCheckOut { get; init; }
    }

    private sealed record Take(string Name, string Player, GuitarSetTrack Track, string AudioPath, bool Hex);

    private sealed record Loaded(Take Take, NoteActivations Activations, float[] Mono, double Duration)
    {
        public BeatTimeline TrueBeats => BeatTimeline.FromBeatTimes(Take.Track.Beats.Select(b => b.Seconds).ToList(),
            Take.Track.BeatsPerBar, Take.Track.DownbeatIndex);
    }

    /// <summary>One point of the grid (the five parameters of the request).</summary>
    public sealed record GridPoint(double Floor, double S, double BassBonus, double Temp, double Stay)
    {
        public BeatChordOptions Apply(BeatChordOptions o) =>
            o with { Floor = Floor, HarmonicDecay = S, BassRootBonus = BassBonus, Temperature = Temp, SelfTransition = Stay };

        public override string ToString() => string.Create(CultureInfo.InvariantCulture,
            $"floor={Floor} s={S} bass_bonus={BassBonus} temp={Temp} stay={Stay}");
    }

    public static int Run(Settings settings, Func<NoteActivations, double, float[], ChordAnalysis> oldPipeline)
    {
        string annotationDir = Path.Combine(settings.Root, "annotation");
        string monoDir = Path.Combine(settings.Root, "audio_mono-pickup_mix");
        string hexDir = Path.Combine(settings.Root, "audio_hex-pickup_original");
        bool hex = !Directory.Exists(monoDir) && Directory.Exists(hexDir);
        string audioDir = hex ? hexDir : monoDir;
        if (!Directory.Exists(annotationDir) || !Directory.Exists(audioDir))
        {
            Console.WriteLine($"GuitarSet が見つかりません: {annotationDir} と {monoDir}（または {hexDir}）を置いてください。");
            return 2;
        }
        Console.WriteLine(hex ? $"音声: {hexDir}（6チャンネルを足し合わせてモノラルにする）" : $"音声: {monoDir}");

        var takes = Convert(settings.Root, annotationDir, audioDir, hex);
        if (settings.Limit > 0) takes = takes.GroupBy(t => t.Player).SelectMany(g => g.Take(settings.Limit)).ToList();
        if (settings.ConvertOnly) return 0;
        if (settings.NoiseFiltersOut is not null) return RunNoiseFilters(settings, takes, oldPipeline);
        if (settings.RootCvOut is not null) return RunRootCv(settings, takes);
        if (settings.StayCheckOut is not null) return RunStayCheck(settings, takes, oldPipeline);
        if (!takes.Any(t => t.Player is "00" or "01" or "02" or "03") || !takes.Any(t => t.Player is "04" or "05"))
        {
            Console.WriteLine("調整用（00〜03）と最終評価用（04〜05）の両方の音声が必要です（名前: <注釈名>_mix.wav または <注釈名>_hex.wav）。");
            return 2;
        }

        var report = new StringBuilder();
        void Out(string line = "") { Console.WriteLine(line); report.AppendLine(line); }

        string cacheDir = Path.Combine(settings.Root, "cache");
        using (var model = new BasicPitchModel()) EnsureCache(takes, model, cacheDir);
        Loaded Open(Take t) => LoadOne(t, cacheDir); // one take at a time: all 180 at once would take about 1 GB
        var tune = takes.Where(t => t.Player is "00" or "01" or "02" or "03").ToList();
        var test = takes.Where(t => t.Player is "04" or "05").ToList();
        Out($"# GuitarSet 評価（感度 {settings.Sensitivity}）");
        Out($"調整用 {tune.Count} 曲（演奏者 00〜03）、最終評価用 {test.Count} 曲（演奏者 04〜05）");

        var baseOptions = DetectionProfiles.BeatsLegacy(settings.Sensitivity);
        var strokes = DetectionProfiles.StrokeQuality(settings.Sensitivity);

        // ---- grid search on the tuning players (annotated beats) ----
        var grid = Grid(settings.QuickGrid);
        Out($"\n## グリッド探索（調整用・正解の拍、{grid.Count} 通り）");
        var sums = new MajMinMetrics[grid.Count][];
        for (int g = 0; g < grid.Count; g++) sums[g] = new MajMinMetrics[tune.Count];
        var defaults = new MajMinMetrics[tune.Count];
        var pipelines = grid.Select(p => new BeatChordPipeline(p.Apply(baseOptions), null, strokes)).ToList();
        var defaultPipeline = new BeatChordPipeline(baseOptions, null, strokes);
        int done = 0;
        Parallel.For(0, tune.Count, i =>
        {
            var l = Open(tune[i]);
            // Beats and brush strokes do not depend on the five parameters: found once per take.
            var context = defaultPipeline.Prepare(l.Activations, l.Mono, l.Duration, knownBeats: l.TrueBeats);
            defaults[i] = MajMinEvaluator.Measure(l.Take.Track.Chords, defaultPipeline.Decide(context, l.Activations, [], l.Mono, l.Duration).Chords, l.Duration);
            for (int g = 0; g < grid.Count; g++)
                sums[g][i] = MajMinEvaluator.Measure(l.Take.Track.Chords, pipelines[g].Decide(context, l.Activations, [], l.Mono, l.Duration).Chords, l.Duration);
            int n = Interlocked.Increment(ref done);
            if (n % 10 == 0 || n == tune.Count) Console.WriteLine($"  探索 {n}/{tune.Count} 曲");
        });
        var ranked = Enumerable.Range(0, grid.Count)
            .Select(g => (Point: grid[g], M: MajMinMetrics.Sum(sums[g])))
            .OrderByDescending(r => r.M.Accuracy).ThenBy(r => r.M.ChangesPerMinute)
            .ToList();
        Out("上位5通り:");
        Out("| 順位 | パラメータ | 正解率 | 切り替え/分 |");
        Out("|---|---|---|---|");
        for (int i = 0; i < Math.Min(5, ranked.Count); i++)
            Out($"| {i + 1} | {ranked[i].Point} | {ranked[i].M.Accuracy:P1} | {ranked[i].M.ChangesPerMinute:0.0} |");
        var defaultPoint = new GridPoint(baseOptions.Floor, baseOptions.HarmonicDecay, baseOptions.BassRootBonus, baseOptions.Temperature, baseOptions.SelfTransition);
        var defaultOnTune = MajMinMetrics.Sum(defaults);
        Out($"初期値（{defaultPoint}）: 正解率 {defaultOnTune.Accuracy:P1}、切り替え {defaultOnTune.ChangesPerMinute:0.0}/分");
        var best = ranked[0].Point;
        var tuned = best.Apply(baseOptions);
        Out($"\n**選ばれたパラメータ: {best}**");

        // ---- final measurement, once, on players 04–05 ----
        Out("\n## 最終評価（演奏者 04〜05、1回だけ）");
        var rows = new ConcurrentDictionary<string, ConcurrentBag<(Take T, MajMinMetrics M)>>();
        var beatCsv = new ConcurrentBag<string>();
        var newPipeline = new BeatChordPipeline(tuned, null, strokes);
        Parallel.ForEach(test, t =>
        {
            var l = Open(t);
            var old = oldPipeline(l.Activations, l.Duration, l.Mono);
            var mOld = MajMinEvaluator.Measure(l.Take.Track.Chords, old.Chords, l.Duration);
            var withTrue = newPipeline.Analyze(l.Activations, [], l.Mono, l.Duration, knownBeats: l.TrueBeats);
            var withEst = newPipeline.Analyze(l.Activations, [], l.Mono, l.Duration);
            rows.GetOrAdd("old", _ => []).Add((t, mOld));
            rows.GetOrAdd("new-true", _ => []).Add((t, MajMinEvaluator.Measure(t.Track.Chords, withTrue.Chords, l.Duration)));
            rows.GetOrAdd("new-est", _ => []).Add((t, MajMinEvaluator.Measure(t.Track.Chords, withEst.Chords, l.Duration)));
            if (settings.BeatsCsvPath is not null && withTrue.BeatRows is { } br)
                foreach (var r in br) beatCsv.Add(t.Name + "," + r.ToCsv());
        });
        MajMinMetrics Total(string key) => MajMinMetrics.Sum(rows[key].Select(r => r.M));
        var refChanges = Total("new-true").ReferenceChangesPerMinute;
        Out("| 方式 | 拍 | 正解率 | 切り替え/分 |");
        Out("|---|---|---|---|");
        Out($"| 旧（ストロークごと） | 正解の拍 | {Total("old").Accuracy:P1} | {Total("old").ChangesPerMinute:0.0} |");
        Out($"| 旧（ストロークごと） | 推定の拍 | {Total("old").Accuracy:P1} | {Total("old").ChangesPerMinute:0.0} |");
        Out($"| 新（確率値・拍ごと） | 正解の拍 | {Total("new-true").Accuracy:P1} | {Total("new-true").ChangesPerMinute:0.0} |");
        Out($"| 新（確率値・拍ごと） | 推定の拍 | {Total("new-est").Accuracy:P1} | {Total("new-est").ChangesPerMinute:0.0} |");
        Out($"（旧方式は拍を使わないので2行は同じ値。正解ラベル自体の切り替えは {refChanges:0.0}/分）");

        Out("\n### 取り違えの内訳（評価対象の時間に対する割合）");
        Out("| 方式 | 正解 | メジャー↔マイナー | ルート違い | コード→N | N→コード | 語彙外（dim/sus等） |");
        Out("|---|---|---|---|---|---|---|");
        foreach (var (key, name) in new[] { ("old", "旧"), ("new-true", "新・正解の拍"), ("new-est", "新・推定の拍") })
        {
            var m = Total(key);
            Out($"| {name} | {m.Accuracy:P1} | {m.Share(m.QualitySeconds):P1} | {m.Share(m.RootSeconds):P1} | {m.Share(m.MissedSeconds):P1} | {m.Share(m.FalseSeconds):P1} | {m.Share(m.OtherSeconds):P1} |");
        }

        Out("\n### 精度が低かった曲 上位5曲（新・正解の拍）");
        Out("| 曲 | スタイル | テンポ | キー | 新 | 旧 | メジャー↔マイナー | ルート違い | コード→N | 切り替え/分（正解） |");
        Out("|---|---|---|---|---|---|---|---|---|---|");
        var oldByName = rows["old"].ToDictionary(r => r.T.Name, r => r.M);
        foreach (var (t, m) in rows["new-true"].Where(r => r.M.ScoredSeconds > 0).OrderBy(r => r.M.Accuracy).Take(5))
        {
            var (style, tempo, key) = Describe(t.Name);
            Out($"| {t.Name} | {style} | {tempo} | {key} | {m.Accuracy:P1} | {oldByName[t.Name].Accuracy:P1} | {m.Share(m.QualitySeconds):P0} | {m.Share(m.RootSeconds):P0} | {m.Share(m.MissedSeconds):P0} | {m.ChangesPerMinute:0.0}（{m.ReferenceChangesPerMinute:0.0}） |");
        }

        Out("\n### スタイル別（新・正解の拍 / 旧）");
        Out("| スタイル | 曲数 | 新 | 旧 |");
        Out("|---|---|---|---|");
        foreach (var g in rows["new-true"].GroupBy(r => Describe(r.T.Name).Style).OrderBy(g => g.Key))
        {
            var mNew = MajMinMetrics.Sum(g.Select(r => r.M));
            var mOld = MajMinMetrics.Sum(g.Select(r => oldByName[r.T.Name]));
            Out($"| {g.Key} | {g.Count()} | {mNew.Accuracy:P1} | {mOld.Accuracy:P1} |");
        }

        if (settings.BeatsCsvPath is not null)
        {
            File.WriteAllText(settings.BeatsCsvPath, "file," + BeatRow.CsvHeader + "\n" + string.Join("\n", beatCsv.Order()) + "\n", new UTF8Encoding(true));
            Out($"\n拍ごとの CSV: {settings.BeatsCsvPath}");
        }
        if (settings.ReportPath is not null)
        {
            File.WriteAllText(settings.ReportPath, report.ToString(), new UTF8Encoding(false));
            Console.WriteLine($"レポート: {settings.ReportPath}");
        }
        return 0;
    }

    /// <summary>floor × s × bass_bonus × temp × stay (4 × 4 × 4 × 4 × 5 = 1280; quick = 2 × 2 × 2 × 2 × 3 = 48).</summary>
    public static List<GridPoint> Grid(bool quick)
    {
        double[] floors = quick ? [0.1, 0.2] : [0.05, 0.1, 0.15, 0.2];
        double[] ss = quick ? [0.2, 0.4] : [0.1, 0.2, 0.3, 0.45];
        double[] bonuses = quick ? [0.1, 0.3] : [0.0, 0.1, 0.2, 0.4];
        double[] temps = quick ? [0.05, 0.1] : [0.03, 0.05, 0.1, 0.2];
        double[] stays = quick ? [0.6, 0.85, 0.95] : [0.6, 0.75, 0.85, 0.92, 0.97];
        return [.. from f in floors from s in ss from b in bonuses from t in temps from st in stays select new GridPoint(f, s, b, t, st)];
    }

    /// <summary>"05_SS3-98-C_comp" → (SS = singer-songwriter, 98, C).</summary>
    private static (string Style, string Tempo, string Key) Describe(string name)
    {
        var parts = name.Split('_');
        if (parts.Length < 2) return ("?", "?", "?");
        var fields = parts[1].Split('-');
        string code = new([.. fields[0].TakeWhile(char.IsLetter)]);
        string style = code switch
        {
            "BN" => "Bossa Nova", "Funk" => "Funk", "Jazz" => "Jazz", "Rock" => "Rock", "SS" => "Singer-Songwriter", _ => code,
        };
        return (style, fields.Length > 1 ? fields[1] : "?", fields.Length > 2 ? fields[2] : "?");
    }

    /// <summary>Step G: every "_comp" JAMS → labels / beats files; returns the takes whose audio exists.</summary>
    private static List<Take> Convert(string root, string annotationDir, string audioDir, bool hex, string? suffix = null)
    {
        string outDir = Path.Combine(root, "converted");
        Directory.CreateDirectory(outDir);
        var takes = new List<Take>();
        int solos = 0, missingAudio = 0, semi = 0;
        double scored = 0, excluded = 0;
        var excludedLabels = new Dictionary<string, int>();
        foreach (var path in Directory.GetFiles(annotationDir, "*.jams").Order())
        {
            if (!GuitarSetJams.IsComp(path)) { solos++; continue; }
            var track = GuitarSetJams.Load(path);
            if (track.ChordSource.Contains("Semi-automatic", StringComparison.OrdinalIgnoreCase)) semi++;
            string name = track.Name;
            var head = track.Bpm is { } bpm ? $"# bpm={bpm.ToString("0.###", CultureInfo.InvariantCulture)} beats_per_bar={track.BeatsPerBar}\n" : "";
            File.WriteAllText(Path.Combine(outDir, name + ".labels.csv"), head + track.LabelsCsv());
            File.WriteAllText(Path.Combine(outDir, name + ".beats.csv"), track.BeatsCsv());
            foreach (var c in track.Chords)
            {
                if (c.Label is null)
                {
                    excluded += c.EndSeconds - c.StartSeconds;
                    string q = c.Original.Contains(':') ? c.Original[(c.Original.IndexOf(':') + 1)..].Split('/')[0] : c.Original;
                    excludedLabels[q] = excludedLabels.GetValueOrDefault(q) + 1;
                }
                else scored += c.EndSeconds - c.StartSeconds;
            }
            string audio = Path.Combine(audioDir, name + (suffix ?? (hex ? "_hex.wav" : "_mix.wav")));
            if (!File.Exists(audio)) { missingAudio++; continue; }
            takes.Add(new Take(name, GuitarSetJams.Player(path), track, audio, hex));
        }
        Console.WriteLine($"変換: _comp {takes.Count + missingAudio} 曲（_solo {solos} 曲は除外、音声なし {missingAudio} 曲）→ {outDir}");
        Console.WriteLine($"  正解に使った注釈: Semi-automatic {semi} 曲、それ以外は2つ目");
        Console.WriteLine($"  評価対象外の時間 {excluded / Math.Max(1e-9, scored + excluded):P1}（{string.Join(", ", excludedLabels.OrderByDescending(p => p.Value).Take(8).Select(p => $"{p.Key}×{p.Value}"))}）");
        return takes;
    }

    /// <summary>Runs Basic Pitch on every take without a cache file (once; later runs only read the cache).</summary>
    private static void EnsureCache(List<Take> takes, BasicPitchModel model, string cacheDir)
    {
        Directory.CreateDirectory(cacheDir);
        int computed = 0;
        foreach (var t in takes)
        {
            string cache = Path.Combine(cacheDir, t.Name + ".act");
            var mono = new AudioPreprocessor().Process(LoadAudio(t));
            if (ActivationCache.TryRead(cache, mono.Length) is not null) continue;
            ActivationCache.Write(cache, model.Predict(mono), mono.Length);
            if (++computed % 10 == 0) Console.WriteLine($"  Basic Pitch {computed} 曲（キャッシュに保存）");
        }
        Console.WriteLine($"Basic Pitch: 新しく実行 {computed} 曲、残り {takes.Count - computed} 曲はキャッシュ（{cacheDir}）");
    }

    /// <summary>
    /// The take's audio. A hex-pickup file (one channel per string) is summed to mono, like the official mono pickup mix,
    /// and its peak set to −1 dBFS: averaging (the preprocessor's default) would make it about 16 dB quieter and trip the
    /// silence / noise-gate thresholds (−45 / −50 dBFS).
    /// </summary>
    private static AudioData LoadAudio(Take t)
    {
        return t.Hex ? SumToMono(ReadPcmWav(t.AudioPath), PeakTarget) : AudioFileLoader.Load(t.AudioPath);
    }

    /// <summary>
    /// Integer PCM WAV of any channel count, also WAVE_FORMAT_EXTENSIBLE (the 6-channel hex files, which NAudio's
    /// sample provider refuses). 16, 24 and 32 bit.
    /// </summary>
    public static AudioData ReadPcmWav(string path)
    {
        using var r = new BinaryReader(File.OpenRead(path));
        if (new string(r.ReadChars(4)) != "RIFF") throw new InvalidDataException($"{path}: not RIFF");
        r.ReadInt32();
        if (new string(r.ReadChars(4)) != "WAVE") throw new InvalidDataException($"{path}: not WAVE");
        int channels = 0, rate = 0, bits = 0;
        while (r.BaseStream.Position + 8 <= r.BaseStream.Length)
        {
            string id = new(r.ReadChars(4));
            int size = r.ReadInt32();
            long next = r.BaseStream.Position + size + (size & 1);
            if (id == "fmt ")
            {
                int tag = r.ReadUInt16();
                channels = r.ReadUInt16();
                rate = r.ReadInt32();
                r.ReadInt32();
                r.ReadUInt16();
                bits = r.ReadUInt16();
                if (tag != 1 && tag != 0xFFFE) throw new InvalidDataException($"{path}: format {tag} is not integer PCM");
            }
            else if (id == "data")
            {
                if (channels == 0 || bits is not (16 or 24 or 32)) throw new InvalidDataException($"{path}: unsupported {bits}-bit / {channels} ch");
                int bytesPer = bits / 8;
                var bytes = r.ReadBytes(size);
                int n = bytes.Length / bytesPer;
                var samples = new float[n - n % channels];
                for (int i = 0; i < samples.Length; i++)
                {
                    int o = i * bytesPer;
                    samples[i] = bits switch
                    {
                        16 => BitConverter.ToInt16(bytes, o) / 32768f,
                        24 => ((bytes[o] | bytes[o + 1] << 8 | bytes[o + 2] << 16) << 8 >> 8) / 8388608f,
                        _ => BitConverter.ToInt32(bytes, o) / 2147483648f,
                    };
                }
                return new AudioData(samples, rate, channels);
            }
            r.BaseStream.Position = next;
        }
        throw new InvalidDataException($"{path}: no data chunk");
    }

    private const float PeakTarget = 0.891f; // −1 dBFS

    public static AudioData SumToMono(AudioData audio, float peakTarget)
    {
        int ch = audio.Channels, frames = audio.FrameCount;
        var mono = new float[frames];
        for (int f = 0; f < frames; f++)
        {
            float sum = 0;
            for (int c = 0; c < ch; c++) sum += audio.Samples[f * ch + c];
            mono[f] = sum;
        }
        float peak = 0;
        foreach (float v in mono) peak = Math.Max(peak, Math.Abs(v));
        if (peak > 0) { float g = peakTarget / peak; for (int i = 0; i < mono.Length; i++) mono[i] *= g; }
        return new AudioData(mono, audio.SampleRate, 1);
    }

    /// <summary>Preprocessed audio and the cached Basic Pitch output of one take.</summary>
    private static Loaded LoadOne(Take t, string cacheDir)
    {
        var mono = new AudioPreprocessor().Process(LoadAudio(t));
        var act = ActivationCache.TryRead(Path.Combine(cacheDir, t.Name + ".act"), mono.Length)
            ?? throw new InvalidDataException($"cache missing for {t.Name}");
        return new Loaded(t, act, mono, (double)mono.Length / BasicPitchConstants.SampleRate);
    }
}

/// <summary>Basic Pitch output on disk: "BPA1", frame count, sample count, then note and onset (float32, frame-major).</summary>
public static class ActivationCache
{
    private const int Magic = 0x31415042; // "BPA1"

    public static void Write(string path, NoteActivations act, int samples)
    {
        using var w = new BinaryWriter(File.Create(path));
        w.Write(Magic);
        w.Write(act.FrameCount);
        w.Write(samples);
        foreach (float v in act.Frames) w.Write(v);
        foreach (float v in act.Onsets) w.Write(v);
    }

    /// <summary>null when missing, broken or made from audio of another length.</summary>
    public static NoteActivations? TryRead(string path, int samples)
    {
        if (!File.Exists(path)) return null;
        try
        {
            using var r = new BinaryReader(File.OpenRead(path));
            if (r.ReadInt32() != Magic) return null;
            int frames = r.ReadInt32();
            if (r.ReadInt32() != samples) return null;
            int n = frames * BasicPitchConstants.NoteBins;
            var note = new float[n];
            var onset = new float[n];
            var bytes = r.ReadBytes(n * 4);
            if (bytes.Length != n * 4) return null;
            Buffer.BlockCopy(bytes, 0, note, 0, bytes.Length);
            bytes = r.ReadBytes(n * 4);
            if (bytes.Length != n * 4) return null;
            Buffer.BlockCopy(bytes, 0, onset, 0, bytes.Length);
            return new NoteActivations(note, onset);
        }
        catch (Exception e) when (e is IOException or EndOfStreamException)
        {
            return null;
        }
    }
}

/// <summary>A pitch model that is never run: the old pipeline is fed cached activations directly.</summary>
public sealed class SilentModel : IPitchModel
{
    public NoteActivations Predict(float[] monoAudio, IProgress<double>? progress = null, CancellationToken cancellationToken = default) => NoteActivations.Empty;
    public void Dispose() { }
}
