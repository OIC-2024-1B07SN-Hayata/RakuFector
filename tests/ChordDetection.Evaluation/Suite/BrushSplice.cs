using ChordDetection.Core.Beats;

namespace ChordDetection.Evaluation.Suite;

/// <summary>A piece of a recording put into the spliced take: from <see cref="Source"/> seconds of take <see cref="Take"/>, at <see cref="At"/>.</summary>
public sealed record SplicePiece(int Take, double Source, double At, double Length, bool Brush);

/// <summary>
/// The test parts of chord-only and brush-only recordings put together on a fixed beat: chord beats, then brush-stroke beats, again
/// and again. In a brush-stroke beat the chord before it should go on, so the chord the app gives the last chord beat is the answer
/// there. Only windows of the test parts (after <see cref="BrushCut.TestStart"/>) are used.
/// </summary>
public static class BrushSplice
{
    public const double DefaultBeat = 0.5, DefaultMinShare = 0.5;
    public const int DefaultChordBeats = 4, DefaultBrushBeats = 2;

    /// <summary>
    /// Windows of <paramref name="length"/> seconds, one after the other from the first frame labelled <paramref name="label"/>,
    /// where at least <paramref name="minShare"/> of the frames have that label (frames without a label in the part count against it).
    /// </summary>
    public static List<(int Take, double Start)> Windows(IReadOnlyList<BrushTrainTake> parts, sbyte label, double length, double minShare = DefaultMinShare)
    {
        var result = new List<(int, double)>();
        for (int k = 0; k < parts.Count; k++)
        {
            var t = parts[k];
            int first = Array.FindIndex(t.Labels, l => l == label), last = Array.FindLastIndex(t.Labels, l => l == label);
            if (first < 0) continue;
            for (double s = t.Frames.Times[first]; s + length <= t.Frames.Times[last] + 1e-9; s += length)
            {
                var inside = Enumerable.Range(0, t.Labels.Length).Where(i => t.Frames.Times[i] >= s && t.Frames.Times[i] < s + length).ToList();
                if (inside.Count > 0 && inside.Count(i => t.Labels[i] == label) >= minShare * inside.Count) result.Add((k, s));
            }
        }
        return result;
    }

    /// <summary>
    /// Every chord window once, each followed by a brush window (they are used again, in turn, when there are fewer of them).
    /// Chord takes are numbered first, then brush takes (<see cref="SplicePiece.Take"/> = chordParts.Count + index).
    /// </summary>
    public static List<SplicePiece> Plan(IReadOnlyList<BrushTrainTake> chordParts, IReadOnlyList<BrushTrainTake> brushParts, double beat = DefaultBeat,
        int chordBeats = DefaultChordBeats, int brushBeats = DefaultBrushBeats, double minShare = DefaultMinShare)
    {
        double cl = chordBeats * beat, bl = brushBeats * beat;
        var chords = Windows(chordParts, BrushLabels.Chord, cl, minShare);
        var brushes = Windows(brushParts, BrushLabels.Brush, bl, minShare);
        var plan = new List<SplicePiece>();
        if (brushes.Count == 0) return plan;
        for (int k = 0; k < chords.Count; k++)
        {
            double at = k * (cl + bl);
            plan.Add(new SplicePiece(chords[k].Take, chords[k].Start, at, cl, false));
            var b = brushes[k % brushes.Count];
            plan.Add(new SplicePiece(chordParts.Count + b.Take, b.Start, at + cl, bl, true));
        }
        return plan;
    }

    /// <summary>The audio of the plan; 5 ms fades at every join so that no click is heard as a stroke.</summary>
    public static float[] Audio(IReadOnlyList<SplicePiece> plan, IReadOnlyList<float[]> takes, int sampleRate)
    {
        if (plan.Count == 0) return [];
        var y = new float[(int)Math.Round((plan[^1].At + plan[^1].Length) * sampleRate)];
        int fade = (int)(0.005 * sampleRate);
        foreach (var p in plan)
        {
            int from = (int)Math.Round(p.Source * sampleRate), to = (int)Math.Round(p.At * sampleRate), n = (int)Math.Round(p.Length * sampleRate);
            var x = takes[p.Take];
            for (int i = 0; i < n && to + i < y.Length; i++)
            {
                float v = from + i < x.Length ? x[from + i] : 0;
                double g = Math.Min(1, Math.Min((i + 1.0) / fade, (double)(n - i) / fade));
                y[to + i] = (float)(v * g);
            }
        }
        return y;
    }

    /// <summary>A beat every <paramref name="beat"/> seconds over the plan.</summary>
    public static BeatTimeline Beats(IReadOnlyList<SplicePiece> plan, double beat = DefaultBeat)
    {
        double end = plan.Count == 0 ? 0 : plan[^1].At + plan[^1].Length;
        int n = (int)Math.Round(end / beat);
        return new BeatTimeline([.. Enumerable.Range(0, n + 1).Select(i => i * beat)], 60 / beat, 4, 0, false);
    }

    public enum Keep { Kept, Tied, Lost }

    /// <summary>
    /// Is the answer first in the beat's probabilities? <see cref="Keep.Tied"/> when the first two are the same (a beat made
    /// "all the same", which only the Viterbi can carry on), so a tie never counts as kept.
    /// </summary>
    public static Keep Judge(BeatRow row, string answer) =>
        row.Top1Probability - row.Top2Probability <= 1e-12 ? Keep.Tied : row.Top1 == answer ? Keep.Kept : Keep.Lost;
}
