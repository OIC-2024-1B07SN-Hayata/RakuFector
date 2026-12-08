using ChordDetection.Core.Chords;
using ChordDetection.Core.Models;

namespace ChordDetection.Core.Evaluation;

/// <summary>
/// The major / minor vocabulary used to score against GuitarSet (MIREX "majmin"): "C", "Am", … or "N" (no chord).
/// Labels that do not reduce to major or minor (dim, aug, sus, hdim7, power chords) are left out of the score.
/// </summary>
public static class MajMinLabels
{
    public const string NoChord = "N";

    /// <summary>Label of an estimate that is neither major, minor nor N (never matches a reference).</summary>
    public const string Other = "X";

    private static readonly HashSet<string> MajorQualities = new(StringComparer.Ordinal)
        { "", "maj", "7", "maj7", "9", "maj9", "11", "maj11", "13", "maj13", "6", "maj6", "69", "add9" };

    private static readonly HashSet<string> MinorQualities = new(StringComparer.Ordinal)
        { "min", "min7", "min9", "min11", "min13", "min6", "minmaj7", "min69" };

    /// <summary>
    /// A Harte-syntax label as used by JAMS (e.g. "A:min7/1", "F:maj7/5", "G:7", "N") → "Am", "F", "G", "N";
    /// null when it cannot be reduced to major / minor (dim, aug, sus, hdim7, "X" = unknown, …): not scored.
    /// </summary>
    public static string? FromHarte(string label)
    {
        ArgumentNullException.ThrowIfNull(label);
        string text = label.Trim();
        if (text == "N") return NoChord;
        if (text.Length == 0 || text == "X") return null;

        int slash = text.IndexOf('/');
        if (slash >= 0) text = text[..slash]; // the bass does not matter for major / minor
        int colon = text.IndexOf(':');
        string rootText = colon >= 0 ? text[..colon] : text;
        string quality = colon >= 0 ? text[(colon + 1)..] : "";
        if (!PitchClasses.TryParse(rootText, out int root)) return null;

        // Extensions in parentheses: "*3" removes the third (not reducible); "C:(1,b3,5)" names the intervals directly.
        int paren = quality.IndexOf('(');
        string extensions = paren >= 0 ? quality[paren..] : "";
        if (paren >= 0) quality = quality[..paren];
        if (extensions.Contains("*3") || extensions.Contains("*b3")) return null;
        if (quality.Length == 0 && extensions.Length > 0)
        {
            var parts = extensions.Trim('(', ')').Split(',', StringSplitOptions.TrimEntries);
            if (parts.Contains("b3") && !parts.Contains("3")) return Name(root, minor: true);
            if (parts.Contains("3")) return Name(root, minor: false);
            return null;
        }

        if (MajorQualities.Contains(quality)) return Name(root, minor: false);
        if (MinorQualities.Contains(quality)) return Name(root, minor: true);
        return null;
    }

    /// <summary>
    /// A detected chord → "C" / "Am" / "N", or <see cref="Other"/> when it has neither a major nor a minor triad
    /// (dim, aug, sus, power chord). A major 3rd wins over a minor one; the 5th may be missing only where the type allows it.
    /// </summary>
    public static string FromChord(ChordResult chord)
    {
        ArgumentNullException.ThrowIfNull(chord);
        if (chord.IsNoChord) return NoChord;
        var t = chord.Type!;
        bool fifth = t.Contains(7) || t.OptionalFifth;
        if (!fifth) return Other;
        if (t.Contains(4)) return Name(chord.Root, minor: false);
        if (t.Contains(3)) return Name(chord.Root, minor: true);
        return Other;
    }

    public static string Name(int root, bool minor) => PitchClasses.Name(((root % 12) + 12) % 12) + (minor ? "m" : "");

    /// <summary>Root pitch class of a "C" / "Am" label; −1 for N, X or unknown.</summary>
    public static int Root(string label)
    {
        if (label is NoChord or Other || label.Length == 0) return -1;
        string root = label.EndsWith('m') ? label[..^1] : label;
        return PitchClasses.TryParse(root, out int pc) ? pc : -1;
    }

    public static bool IsMinor(string label) => label.Length > 1 && label.EndsWith('m');
}
