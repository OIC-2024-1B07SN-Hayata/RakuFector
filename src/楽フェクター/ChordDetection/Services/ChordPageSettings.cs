using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChordDetection.App.Services;

/// <summary>
/// Display settings of the chord detection page kept between runs. Per-song values (capo, transposition),
/// drums and recording / analysis options are not kept.
/// </summary>
public sealed record ChordPageSettings
{
    /// <summary>
    /// Version of the detection defaults a file was written with. Raise it when the defaults of the judgement change:
    /// older files then lose their judgement settings (<see cref="Migrated"/>), so they do not hide the new defaults.
    /// 1 = the recommended values of the beat-wise pipeline, ふつう as the default change speed.
    /// </summary>
    public const int CurrentVersion = 1;

    /// <summary><see cref="CurrentVersion"/> when the file was written; 0 = a file from before the version was kept.</summary>
    public int Version { get; init; }

    public double TimelineSeconds { get; init; } = 30;
    public bool ShowDegrees { get; init; }

    /// <summary>"RelativeMajor" (default) or "MinorTonic" (<see cref="ChordDetection.Core.Music.MinorDegreeBase"/>).</summary>
    public string? MinorDegreeBase { get; init; }

    public int LineDivision { get; init; } = 32;

    /// <summary>"NoteName" (default) or "Interval": what the fretboard dots show.</summary>
    public string? FretLabelMode { get; init; }

    /// <summary>True when barre chords are shown in their easy form (かんたんコード); off by default.</summary>
    public bool ShowEasyChords { get; init; }

    /// <summary>True when the fretboard panel (指板) was open.</summary>
    public bool FretboardOpen { get; init; }

    /// <summary>Tab of the fretboard panel: "ChordForm" or "Scale".</summary>
    public string? FretboardTab { get; init; }

    /// <summary>Height of the fretboard in the panel (changed by dragging the panel's top edge); 0 = default.</summary>
    public double FretboardHeight { get; init; }

    /// <summary>Reference pitch (基準ピッチ) in Hz; the analysis pitches other values to 440 Hz.</summary>
    public int TuningHz { get; init; } = 440;

    /// <summary>
    /// 検出の感度 as written by earlier builds: "Strict", "Normal" or "Loose". Kept so files stay readable both ways, but no
    /// longer used: the analysis always runs at 標準 (<see cref="SensitivityFor"/>).
    /// </summary>
    public string? Sensitivity { get; init; }

    /// <summary>
    /// The sensitivity the analysis uses for a saved value (here or per song): always 標準. Measured on GuitarSet and code.wav,
    /// 厳しめ and 緩め were below 標準 at every change speed (eval_results/fast_change/app_defaults_004–006), so the choice was
    /// taken away (2026-12-18). Saved "Strict" / "Loose" are read as 標準; the files are not rewritten for it.
    /// </summary>
    public static ChordDetection.Core.DetectionSensitivity SensitivityFor(string? saved) => ChordDetection.Core.DetectionSensitivity.Normal;

    /// <summary>コード名の表し方: "Standard" (default; 7th, sus4 … shown) or "TriadWithBass" (三和音と分数コード).</summary>
    public string? ChordNameStyle { get; init; }

    /// <summary>切り替えの速さ (拍ごと): "Slow", "Normal" (default) or "Fast"; "Default" from earlier builds reads as Normal (<see cref="ChordDetection.Core.Beats.ChangeSpeed"/>).</summary>
    public string? ChangeSpeed { get; init; }

    // Written by earlier versions (コードの表示 with three choices, a check box for the minor base): read only.
    [JsonPropertyName("LabelMode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyLabelMode { get; init; }

    [JsonPropertyName("MinorTonicDegrees"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LegacyMinorTonicDegrees { get; init; }

    /// <summary>Degrees on, also from an older file whose コードの表示 was ディグリー or コード名＋ディグリー.</summary>
    [JsonIgnore]
    public bool WantsDegrees => ShowDegrees || LegacyLabelMode is "Degree" or "Both";

    /// <summary>The minor base, also from an older file's check box.</summary>
    [JsonIgnore]
    public ChordDetection.Core.Music.MinorDegreeBase MinorBase =>
        Enum.TryParse<ChordDetection.Core.Music.MinorDegreeBase>(MinorDegreeBase, out var value) ? value
        : LegacyMinorTonicDegrees == true ? ChordDetection.Core.Music.MinorDegreeBase.MinorTonic
        : ChordDetection.Core.Music.MinorDegreeBase.RelativeMajor;

    /// <summary>
    /// These settings, with the judgement settings (検出の感度, 切り替えの速さ) back at their defaults when the file is older than
    /// <see cref="CurrentVersion"/>. Display settings and the tuning of the guitar are kept.
    /// </summary>
    public ChordPageSettings Migrated() =>
        Version >= CurrentVersion ? this : this with { Version = CurrentVersion, Sensitivity = null, ChangeSpeed = null };

    /// <summary>
    /// What to write to chord-page.json. While a song is open (<paramref name="songOpen"/>), 検出の感度 and 切り替えの速さ belong to
    /// that song (曲ごとの設定), so they stay as they are in <paramref name="common"/>, the common settings last read or written.
    /// </summary>
    public ChordPageSettings ForCommonFile(bool songOpen, ChordPageSettings? common) =>
        songOpen ? this with { Sensitivity = common?.Sensitivity, ChangeSpeed = common?.ChangeSpeed } : this;

    /// <summary>Folder of the page's settings files.</summary>
    public static string DefaultDirectory => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FXForgeWpfCommonAudio");

    private static string PathIn(string? directory) => Path.Combine(directory ?? DefaultDirectory, "chord-page.json");

    /// <summary>The saved settings; null when there are none or the file cannot be read. <paramref name="directory"/>: null = <see cref="DefaultDirectory"/>.</summary>
    public static ChordPageSettings? Load(string? directory = null)
    {
        string path = PathIn(directory);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 65536) return null;
            return JsonSerializer.Deserialize<ChordPageSettings>(File.ReadAllText(path))?.Migrated();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            return null;
        }
    }

    /// <summary>Writes the settings (through a temporary file, so a crash never leaves half a file). Errors are ignored.</summary>
    public void Save(string? directory = null) => WriteAtomically(PathIn(directory), JsonSerializer.Serialize(this));

    /// <summary>
    /// Writes <paramref name="text"/> through a temporary file, so a crash never leaves half a file. Errors are ignored:
    /// not being able to keep the settings must not disturb the page.
    /// </summary>
    internal static void WriteAtomically(string path, string text)
    {
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(temp, text);
            File.Move(temp, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
        finally
        {
            try { if (File.Exists(temp)) File.Delete(temp); } catch (IOException) { }
        }
    }
}
