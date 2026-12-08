using System.Globalization;
using System.Text;
using ChordDetection.Core;
using ChordDetection.Core.Beats;
using ChordDetection.Core.Chords;
using ChordDetection.Evaluation.Suite;

/// <summary>
/// What the app shows for an own recording with the beat-wise method (拍ごと, 検出の感度 標準): the same service as the app
/// (<see cref="DetectionProfiles.CreateService"/>), every change speed through <see cref="ChordDetectionService.Redecode"/>, and the
/// display simplification of the chord page (標準 and 三和音と分数コード). Uses the cached Basic Pitch output.
///   --app-display [name]   (default code). Results in eval_results/fast_change/app_display_NNN.
/// </summary>
public static partial class GuitarSetEval
{
    private static readonly IReadOnlySet<string> AppAlsoShown = new HashSet<string>(StringComparer.Ordinal)
        { "7", "M7", "m7", "m7b5", "6", "add9", "sus4", "7sus4", "aug", "dim" };

    public static int RunAppDisplay(string[] args)
    {
        string name = args.SkipWhile(a => a != "--app-display").Skip(1).FirstOrDefault() is { } v && !v.StartsWith("--") ? v : "code";
        var inv = CultureInfo.InvariantCulture;
        var config = SuiteConfig.Load(DefaultSuiteConfig);
        var take = OwnSuiteTakes(config.Datasets.First(d => d.Kind == "own"), []).First(t => t.Name == name);
        EnsureSuiteCache([take]);
        var l = LoadSuite(take);
        var catalog = ChordCatalog.Default;
        var simplifier = new ChordSimplifier(catalog);
        string outDir = NextDir(FastOut, "app_display");
        var log = new StringBuilder();
        void Out(string s = "") { Console.WriteLine(s); log.AppendLine(s); }
        string Line(IEnumerable<DisplayedChord> c) => string.Join(" ", c.Select(x => string.Create(inv, $"{x.StartSeconds:0.00}:{(x.Chord.IsNoChord ? "N.C." : x.Name)}")));

        Out($"# アプリの表示（{name}、判定方式 拍ごと、検出の感度 標準、Basic Pitch はキャッシュ）");
        foreach (var sens in new[] { DetectionSensitivity.Normal })
        {
            using var model = new SilentPitchModel();
            var service = DetectionProfiles.CreateService(model, sens, catalog, DetectionPipeline.Beats);
            var raw = service.AnalyzeActivations(l.Activations, l.Duration, l.Mono);
            Out($"- 保存されたスコア: {(raw.BeatScores is null ? "なし（切り替えの速さは効かない）" : $"あり（{raw.BeatScores.Features.Count} 拍）")}");
            Out();
            foreach (var speed in Enum.GetValues<ChangeSpeed>())
            {
                var a = service.Redecode(raw, speed) ?? raw;
                Out($"## {speed switch { ChangeSpeed.Default => "今の設定", ChangeSpeed.Slow => "ゆっくり", ChangeSpeed.Normal => "ふつう", _ => "速い" }}（stay {a.BeatStay:0.000}）");
                Out($"- 判定のまま: {string.Join(" ", a.Chords.Select(c => string.Create(inv, $"{c.StartSeconds:0.00}:{(c.Chord.IsNoChord ? "N.C." : c.Chord.Name)}")))}");
                Out($"- 表示（標準）: {Line(simplifier.SimplifyTimeline(a.Chords, DisplayLevel.Basic, alsoShown: AppAlsoShown))}");
                Out($"- 表示（三和音と分数コード）: {Line(simplifier.SimplifyTimeline(a.Chords, DisplayLevel.Basic, triadWithBass: true))}");
                Out();
            }
        }
        Out($"Moises（参考）: {string.Join(" ", Moises)}");
        File.WriteAllText(Path.Combine(outDir, "report.md"), log.ToString());
        Console.WriteLine($"保存先: {outDir}");
        return 0;
    }

    /// <summary>The service needs a model; the activations are passed in, so it is never called.</summary>
    private sealed class SilentPitchModel : ChordDetection.Core.IPitchModel
    {
        public ChordDetection.Core.Models.NoteActivations Predict(float[] monoAudio, IProgress<double>? progress = null, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("not used");
        public void Dispose() { }
    }
}
