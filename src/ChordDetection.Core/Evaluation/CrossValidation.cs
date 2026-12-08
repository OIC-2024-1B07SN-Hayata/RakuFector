using ChordDetection.Core.Models;

namespace ChordDetection.Core.Evaluation;

/// <summary>One fold of a leave-one-player-out cross-validation.</summary>
/// <param name="Test">The player measured in this fold.</param>
/// <param name="Tune">The players whose takes choose the parameters (never <paramref name="Test"/>).</param>
public sealed record CrossValidationFold(string Test, IReadOnlyList<string> Tune);

public static class CrossValidation
{
    /// <summary>One fold per player (in sorted order): that player is measured, all the others tune.</summary>
    public static List<CrossValidationFold> LeaveOnePlayerOut(IEnumerable<string> players)
    {
        var all = players.Distinct().Order(StringComparer.Ordinal).ToList();
        return [.. all.Select(p => new CrossValidationFold(p, [.. all.Where(q => q != p)]))];
    }

    /// <summary>Sample standard deviation (n − 1); 0 for fewer than two values.</summary>
    public static double StandardDeviation(IReadOnlyList<double> values)
    {
        if (values.Count < 2) return 0;
        double mean = values.Average();
        return Math.Sqrt(values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1));
    }
}

/// <summary>Per-beat checks of the root against what was played (GuitarSet note_midi) and what was detected.</summary>
public static class RootStats
{
    /// <summary>True when the root pitch class of a "C" / "Am" label is among the played notes (any octave); false for N / X.</summary>
    public static bool IsRootPlayed(string label, IReadOnlySet<int> played)
    {
        int root = MajMinLabels.Root(label);
        return root >= 0 && played.Any(m => PitchClasses.Of(m) == root);
    }

    /// <summary>True when the lowest played note has the label's root pitch class.</summary>
    public static bool IsRootLowestPlayed(string label, IReadOnlySet<int> played)
    {
        int root = MajMinLabels.Root(label);
        return root >= 0 && played.Count > 0 && PitchClasses.Of(played.Min()) == root;
    }

    /// <summary>The lowest MIDI number among the detected notes (<see cref="NoteOveruse.DetectedNotes"/>); −1 when none.</summary>
    public static int LowestDetected(double[] notes88)
    {
        var d = NoteOveruse.DetectedNotes(notes88);
        return d.Count > 0 ? d.Min(x => x.Midi) : -1;
    }

    /// <summary>(a − b) mod 12 in 0–11.</summary>
    public static int Interval(int a, int b) => ((a - b) % 12 + 12) % 12;
}
