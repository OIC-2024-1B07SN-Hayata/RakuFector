using ChordDetection.Core.Chords;
using ChordDetection.Core.Models;

namespace ChordDetection.Core.Music;

/// <summary>
/// Easy forms (かんたんコード) of barre chords for beginners, in standard tuning: at most three fretted notes, so no
/// finger holds two strings, played on neighbouring strings among the four highest. Every tone of the chord is
/// kept; only doubled notes and the low strings are left out. F = "xx321x" instead of "133211".
/// </summary>
public static class EasyChordForms
{
    /// <summary>One finger per fretted note leaves the little finger free.</summary>
    public const int MaxFingers = 3;

    /// <summary>Distance between the lowest and the highest fretted note.</summary>
    private const int MaxSpan = 2;

    /// <summary>Highest string count used: the four highest strings, D G B E.</summary>
    private const int UsedStrings = 4;

    private const int MinStrings = 3;

    /// <summary>Extra cost of a form whose lowest note is not the root (in frets, see <see cref="Cost"/>).</summary>
    private const int InversionCost = 3;

    /// <summary>
    /// The easy form of <paramref name="chord"/> (its slash bass is ignored); null when the chord is not a barre chord
    /// (N.C., open chords, forms that are easy already) or no form keeps all of its tones.
    /// </summary>
    public static ChordForm? For(ChordResult chord, int maxFret = Fretboard.DefaultFretCount)
    {
        ArgumentNullException.ThrowIfNull(chord);
        var usual = ChordForms.For(chord, maxFret);
        if (usual.Count == 0 || !IsBarreChord(usual)) return null;

        int root = PitchClasses.Of(chord.Root);
        int tones = Mask(chord.Type!.Intervals.Select(i => PitchClasses.Of(root + i)));

        ChordForm? best = null;
        (int Strings, int Cost) bestKey = default;
        foreach (var form in Candidates(tones, maxFret))
        {
            // More strings sound fuller; then the easiest to reach. Ties keep the first one found.
            var key = (-form.Frets.Count(f => f is not null), Cost(form, root));
            if (best is null || key.CompareTo(bestKey) < 0) (best, bestKey) = (form, key);
        }
        return best;
    }

    /// <summary>True when the chord is usually played with a barre: its first form is neither open nor easy already.</summary>
    private static bool IsBarreChord(IReadOnlyList<ChordForm> usual) =>
        !usual[0].Frets.Contains(0) && usual[0].FrettedCount > MaxFingers && usual.Any(f => f.IsBarre);

    /// <summary>All forms on 3 or 4 neighbouring strings that sound exactly the chord's tones and need no barre.</summary>
    private static IEnumerable<ChordForm> Candidates(int tones, int maxFret)
    {
        int stringCount = Fretboard.StandardTuning.Count;
        for (int count = MinStrings; count <= UsedStrings; count++)
        {
            for (int lowest = UsedStrings - 1; lowest - count + 1 >= 0; lowest--)
            {
                // Frets from the lowest used string (index "lowest") up to the higher ones.
                foreach (var frets in Combinations(lowest, count, tones, maxFret))
                {
                    var tab = new int?[stringCount];
                    for (int i = 0; i < count; i++) tab[stringCount - 1 - lowest + i] = frets[i];
                    var form = new ChordForm(tab);
                    if (form.FrettedCount > MaxFingers || form.MaxFret - form.MinFret > MaxSpan) continue;
                    // An open string next to notes high up the neck is hard to follow for a beginner.
                    if (tab.Contains(0) && form.MaxFret > 4) continue;
                    if (Mask(frets.Select((f, i) => PitchClasses.Of(Fretboard.StandardTuning[lowest - i] + f))) == tones)
                        yield return form;
                }
            }
        }
    }

    private static IEnumerable<int[]> Combinations(int lowest, int count, int tones, int maxFret)
    {
        IEnumerable<int[]> all = [[]];
        for (int i = 0; i < count; i++)
        {
            int open = Fretboard.StandardTuning[lowest - i];
            var usable = Enumerable.Range(0, maxFret + 1).Where(f => (tones & 1 << PitchClasses.Of(open + f)) != 0).ToList();
            all = all.SelectMany(done => usable.Select(f => (int[])[.. done, f]));
        }
        return all;
    }

    /// <summary>How hard a form is to reach: its position and its stretch, and a little for a missing root in the bass.</summary>
    private static int Cost(ChordForm form, int root)
    {
        int lowest = Enumerable.Range(0, form.Frets.Count).Last(s => form.FretOn(s) is not null);
        bool rootInBass = PitchClasses.Of(Fretboard.StandardTuning[lowest] + form.FretOn(lowest)!.Value) == root;
        return form.MaxFret + (form.MaxFret - form.MinFret) + (rootInBass ? 0 : InversionCost);
    }

    private static int Mask(IEnumerable<int> pitchClasses) => pitchClasses.Aggregate(0, (mask, pc) => mask | 1 << pc);
}
