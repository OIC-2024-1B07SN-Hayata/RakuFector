using ChordDetection.Core.Chords;

namespace ChordDetection.App.ViewModels;

/// <summary>How sure the classifier is about a chord (正確さ), in three steps.</summary>
public enum ConfidenceLevel { High, Mid, Low }

/// <summary>Another reading of a chord shown as a chip under it, e.g. "Gmaj7" "21%".</summary>
public sealed record ChordAlternative(string Name, string PercentText);

/// <summary>One chord in the timeline.</summary>
public sealed class ChordRowViewModel
{
    /// <param name="chord">The sounding chord (already transposed).</param>
    /// <param name="name">Its name spelled for the key, e.g. "Bb".</param>
    /// <param name="degree">Degree shown below the name, e.g. "♭Ⅶ" (ディグリーを表示); empty otherwise.</param>
    /// <param name="shape">Shape to fret with the capo, e.g. "G"; null without a capo.</param>
    /// <param name="pixelsPerSecond">Timeline scale (タイムラインの幅).</param>
    /// <param name="alternatives">Other readings (候補), most probable first; shown under a doubtful chord.</param>
    /// <param name="easyForm">Easy form of a barre chord as TAB text, e.g. "xx321x" (かんたんコード); null when off or not needed.</param>
    public ChordRowViewModel(DisplayedChord chord, string name, string degree, string? shape, string notes, double pixelsPerSecond,
        IReadOnlyList<ChordAlternative>? alternatives = null, string? easyForm = null)
    {
        Confidence = chord.Chord.Confidence;
        ConfidenceLevel = Confidence is not { } c || c >= ChordConfidence.High ? ConfidenceLevel.High
            : c >= ChordConfidence.Low ? ConfidenceLevel.Mid
            : ConfidenceLevel.Low;
        Alternatives = alternatives ?? [];
        ShapeLabel = shape is null ? "" : $"({shape})";
        PixelsPerSecond = pixelsPerSecond;
        StartSeconds = chord.StartSeconds;
        EndSeconds = chord.EndSeconds;
        Name = name;
        Degree = degree;
        ShapeText = shape is null ? "" : $"押さえる形 {shape}";
        EasyForm = easyForm ?? "";
        Notes = notes;
        // Only the background fades with the confidence; the text stays white.
        Color = Faded(RootColor(chord.Chord), ConfidenceLevel);
    }

    /// <summary>Timeline scale the row was laid out with.</summary>
    public double PixelsPerSecond { get; }

    public double StartSeconds { get; }
    public double EndSeconds { get; }
    /// <summary>Sounding chord name.</summary>
    public string Name { get; }

    /// <summary>Confidence 0–1 (正確さ / 確からしさ); null when unknown.</summary>
    public double? Confidence { get; }

    public ConfidenceLevel ConfidenceLevel { get; }

    /// <summary>True below <see cref="ChordConfidence.High"/>: the % and the candidates are shown under the block.</summary>
    public bool ShowConfidence => ConfidenceLevel != ConfidenceLevel.High;

    /// <summary>True below <see cref="ChordConfidence.Low"/>: dashed outline and "?".</summary>
    public bool IsLowConfidence => ConfidenceLevel == ConfidenceLevel.Low;

    /// <summary>"58%" under the block; empty when unknown.</summary>
    public string PercentText => Confidence is { } c ? $"{c * 100:0}%" : "";

    /// <summary>Other readings shown as chips under a doubtful block.</summary>
    public IReadOnlyList<ChordAlternative> Alternatives { get; }

    /// <summary>"(G)": the shape to fret with a capo, after the name; empty without.</summary>
    public string ShapeLabel { get; }

    /// <summary>Degree below the name, e.g. "Ⅵm"; empty when not shown.</summary>
    public string Degree { get; }

    public bool HasDegree => Degree.Length > 0;

    /// <summary>Easy form as TAB text, e.g. "xx321x"; empty when かんたんコード is off or the chord needs none.</summary>
    public string EasyForm { get; }

    /// <summary>"かんたん xx321x" under the name; only the frets in a short block, empty when not even they fit.</summary>
    public string EasyLabel => EasyForm.Length == 0 ? ""
        : EasyRoom >= 116 ? $"かんたん {EasyForm}"
        : EasyRoom >= 60 ? EasyForm
        : "";

    public bool HasEasyLabel => EasyLabel.Length > 0;

    /// <summary>Width left for the label: without the block's padding and, on a doubtful chord, its "%" and "?".</summary>
    private double EasyRoom => Width - 16 - (ShowConfidence ? 60 : 0);

    /// <summary>"押さえる形 G" with a capo; empty without.</summary>
    public string ShapeText { get; }

    /// <summary>Detected notes, e.g. "E2 B2 E3".</summary>
    public string Notes { get; }

    public string StartText => FormatTime(StartSeconds);
    public string EndText => FormatTime(EndSeconds);
    public string DurationText => $"{EndSeconds - StartSeconds:0.00}s";

    /// <summary>Position in the timeline (N.C. is not shown, so its time stays empty).</summary>
    public double Left => StartSeconds * PixelsPerSecond;

    /// <summary>Width in the timeline (proportional to duration), with a small gap to the next chord.</summary>
    public double Width => Math.Max(3, (EndSeconds - StartSeconds) * PixelsPerSecond - 1);

    /// <summary>Tooltip: time, detailed-level names and notes.</summary>
    public string ToolTip => $"{Name}  {StartText} – {EndText}（{DurationText}）\n音: {Notes}"
        + (HasDegree ? $"\nディグリー {Degree}" : "")
        + (ShapeText.Length > 0 ? $"\n{ShapeText}" : "")
        + (EasyForm.Length > 0 ? $"\nかんたん {EasyForm}" : "");

    /// <summary>Background colour; the hue follows the root so equal chords look alike.</summary>
    public string Color { get; }

    private static string FormatTime(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return $"{(int)t.TotalMinutes}:{t.Seconds:00}.{t.Milliseconds / 10:00}";
    }

    private static string RootColor(ChordResult chord)
    {
        if (chord.IsNoChord) return "#9E9E9E";
        // Circle of fifths order so neighbouring keys get neighbouring hues.
        double hue = (chord.Root * 7 % 12) * 30.0;
        double lightness = chord.Type!.Intervals.Contains(3) ? 0.40 : 0.48; // minor-ish chords darker
        return HslToHex(hue, 0.55, lightness);
    }

    /// <summary>Dark neutral that doubtful chords fade towards (white text stays readable on it).</summary>
    private const string FadeTarget = "#1B2230";

    /// <summary>Background of a chord at <paramref name="level"/>: only the colour fades, never the text.</summary>
    private static string Faded(string color, ConfidenceLevel level) => level switch
    {
        ConfidenceLevel.Mid => Mix(color, FadeTarget, 0.45),
        ConfidenceLevel.Low => Mix(color, FadeTarget, 0.65),
        _ => color,
    };

    /// <summary>Sample colour of the legend under the timeline (a green chord).</summary>
    private static readonly string LegendSample = HslToHex(120, 0.55, 0.40);

    /// <summary>Legend swatches (正確さ 70%以上 / 40〜70% / 40%未満), faded exactly like the chord blocks.</summary>
    public static System.Windows.Media.Brush LegendHigh { get; } = Swatch(ConfidenceLevel.High);
    public static System.Windows.Media.Brush LegendMid { get; } = Swatch(ConfidenceLevel.Mid);
    public static System.Windows.Media.Brush LegendLow { get; } = Swatch(ConfidenceLevel.Low);

    private static System.Windows.Media.Brush Swatch(ConfidenceLevel level)
    {
        var color = (System.Windows.Media.Color)System.Windows.Media.ColorConverter.ConvertFromString(Faded(LegendSample, level));
        var brush = new System.Windows.Media.SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }

    /// <summary>Moves colour <paramref name="from"/> towards <paramref name="to"/> by <paramref name="amount"/> (0–1).</summary>
    private static string Mix(string from, string to, double amount)
    {
        static int Channel(string hex, int i) => Convert.ToInt32(hex.Substring(1 + 2 * i, 2), 16);
        var mixed = Enumerable.Range(0, 3)
            .Select(i => (int)Math.Round(Channel(from, i) + (Channel(to, i) - Channel(from, i)) * amount));
        return "#" + string.Concat(mixed.Select(v => v.ToString("X2")));
    }

    private static string HslToHex(double h, double s, double l)
    {
        double c = (1 - Math.Abs(2 * l - 1)) * s;
        double x = c * (1 - Math.Abs(h / 60 % 2 - 1));
        double m = l - c / 2;
        (double r, double g, double b) = (h / 60) switch
        {
            < 1 => (c, x, 0d),
            < 2 => (x, c, 0d),
            < 3 => (0d, c, x),
            < 4 => (0d, x, c),
            < 5 => (x, 0d, c),
            _ => (c, 0d, x),
        };
        static int To255(double v) => (int)Math.Round(Math.Clamp(v, 0, 1) * 255);
        return $"#{To255(r + m):X2}{To255(g + m):X2}{To255(b + m):X2}";
    }
}
