using ChordDetection.Core.Models;

namespace ChordDetection.Core.Evaluation;

/// <summary>Where an extra (not played) detected note probably came from, checked in this order.</summary>
public enum ExtraCause
{
    /// <summary>The beat was judged as a brush stroke.</summary>
    Brushing,
    /// <summary>At +12 / +19 / +24 / +28 semitones above a strong low note (an overtone).</summary>
    Overtone,
    /// <summary>Played in the previous beat but not in this one (ringing on).</summary>
    Ringing,
    Other,
    /// <summary>A semitone above or below a played note (bends, slides, tuning).</summary>
    Neighbor,
    /// <summary>An open-string pitch (E2 A2 D3 G3 B3 E4) not played in the beat (sympathetic ringing).</summary>
    OpenString,
    /// <summary>An octave (or several) away from a played note — only possible when extras are judged per MIDI number.</summary>
    Octave,
}

/// <summary>One unit's comparison of detected and played notes.</summary>
/// <param name="TruePitchClasses">Pitch classes played in the unit.</param>
/// <param name="DetectedPitchClasses">Pitch classes of the detected notes.</param>
/// <param name="ExtraEnergy">Chroma energy on pitch classes not played.</param>
/// <param name="TotalEnergy">All chroma energy of the unit.</param>
/// <param name="Extras">Detected notes whose pitch class was not played: MIDI, value, cause.</param>
public sealed record BeatOveruse(HashSet<int> TruePitchClasses, HashSet<int> DetectedPitchClasses, double ExtraEnergy, double TotalEnergy,
    IReadOnlyList<(int Midi, double Value, ExtraCause Cause)> Extras)
{
    /// <summary>Detected notes whose MIDI number was not played (an octave of a played note counts here): MIDI, value, cause.</summary>
    public IReadOnlyList<(int Midi, double Value, ExtraCause Cause)> MidiExtras { get; init; } = [];

    public int TruePositives => DetectedPitchClasses.Count(TruePitchClasses.Contains);
    public int FalsePositives => DetectedPitchClasses.Count(pc => !TruePitchClasses.Contains(pc));
    public int FalseNegatives => TruePitchClasses.Count(pc => !DetectedPitchClasses.Contains(pc));
}

/// <summary>"Too many notes" metrics, added up over units (and takes).</summary>
public sealed class OveruseMetrics
{
    public double ExtraEnergy { get; private set; }
    public double TotalEnergy { get; private set; }
    public int TruePositives { get; private set; }
    public int FalsePositives { get; private set; }
    public int FalseNegatives { get; private set; }
    public int Units { get; private set; }

    private static readonly int CauseCount = Enum.GetValues<ExtraCause>().Length;

    /// <summary>Value of the extra detected notes by cause (extras judged per pitch class).</summary>
    public double[] CauseValue { get; } = new double[CauseCount];

    /// <summary>Value of the extra detected notes by cause (extras judged per MIDI number).</summary>
    public double[] MidiCauseValue { get; } = new double[CauseCount];

    /// <summary>Share of chroma energy on pitch classes nobody played (no threshold involved).</summary>
    public double ExtraRatio => TotalEnergy > 0 ? ExtraEnergy / TotalEnergy : double.NaN;
    public double Precision => TruePositives + FalsePositives > 0 ? (double)TruePositives / (TruePositives + FalsePositives) : double.NaN;
    public double Recall => TruePositives + FalseNegatives > 0 ? (double)TruePositives / (TruePositives + FalseNegatives) : double.NaN;

    public double CauseShare(ExtraCause c) => CauseValue.Sum() is var s && s > 0 ? CauseValue[(int)c] / s : double.NaN;

    public double MidiCauseShare(ExtraCause c) => MidiCauseValue.Sum() is var s && s > 0 ? MidiCauseValue[(int)c] / s : double.NaN;

    public void Add(BeatOveruse b)
    {
        ExtraEnergy += b.ExtraEnergy;
        TotalEnergy += b.TotalEnergy;
        TruePositives += b.TruePositives;
        FalsePositives += b.FalsePositives;
        FalseNegatives += b.FalseNegatives;
        foreach (var e in b.Extras) CauseValue[(int)e.Cause] += e.Value;
        foreach (var e in b.MidiExtras) MidiCauseValue[(int)e.Cause] += e.Value;
        Units++;
    }

    public void Add(OveruseMetrics o)
    {
        ExtraEnergy += o.ExtraEnergy;
        TotalEnergy += o.TotalEnergy;
        TruePositives += o.TruePositives;
        FalsePositives += o.FalsePositives;
        FalseNegatives += o.FalseNegatives;
        for (int i = 0; i < CauseCount; i++) { CauseValue[i] += o.CauseValue[i]; MidiCauseValue[i] += o.MidiCauseValue[i]; }
        Units += o.Units;
    }
}

/// <summary>
/// Compares the notes each beat holds (88 values per unit, after the filters) with the notes played (GuitarSet note_midi).
/// A played note counts for a unit when it overlaps it by at least max(<see cref="MinOverlapSeconds"/>,
/// <see cref="MinOverlapShare"/> × the unit's length); a detected note is one at least <see cref="DetectedShare"/> × the unit's maximum.
/// </summary>
public static class NoteOveruse
{
    public const double MinOverlapSeconds = 0.05;
    public const double MinOverlapShare = 0.25;
    public const double DetectedShare = 0.25;

    /// <summary>Overtone positions (semitones above a strong low note).</summary>
    public static readonly int[] OvertoneSteps = [12, 19, 24, 28];

    /// <summary>Open strings in standard tuning (E2 A2 D3 G3 B3 E4).</summary>
    public static readonly int[] OpenStrings = [40, 45, 50, 55, 59, 64];

    /// <summary>A detected note at least this × the unit's maximum counts as a strong low note for <see cref="ExtraCause.Overtone"/>.</summary>
    public const double StrongShare = 0.5;

    /// <summary>MIDI numbers played in [start, end).</summary>
    public static HashSet<int> PlayedNotes(IReadOnlyList<PlayedNote> notes, double start, double end)
    {
        var set = new HashSet<int>();
        double need = Math.Max(MinOverlapSeconds, MinOverlapShare * (end - start));
        foreach (var n in notes)
        {
            if (n.StartSeconds >= end) break; // sorted by start
            double overlap = Math.Min(end, n.EndSeconds) - Math.Max(start, n.StartSeconds);
            if (overlap >= need - 1e-9) set.Add(n.Midi);
        }
        return set;
    }

    /// <summary>MIDI numbers of the 88 values that reach <see cref="DetectedShare"/> × their maximum (with their values).</summary>
    public static List<(int Midi, double Value)> DetectedNotes(double[] notes88)
    {
        var list = new List<(int, double)>();
        double max = notes88.Max();
        if (max <= 0) return list;
        for (int b = 0; b < notes88.Length; b++)
            if (notes88[b] >= DetectedShare * max) list.Add((b + BasicPitchConstants.MidiOffset, notes88[b]));
        return list;
    }

    /// <param name="notes88">The unit's 88 values (median over its frames, after the filters).</param>
    /// <param name="chroma">The unit's 12 strengths used for the chord.</param>
    /// <param name="played">MIDI numbers played in the unit.</param>
    /// <param name="previousPlayed">MIDI numbers played in the previous unit (empty for the first).</param>
    public static BeatOveruse Measure(double[] notes88, double[] chroma, HashSet<int> played, HashSet<int> previousPlayed, bool isBrushing)
    {
        var truePcs = played.Select(PitchClasses.Of).ToHashSet();
        var previousPcs = previousPlayed.Select(PitchClasses.Of).ToHashSet();
        var detected = DetectedNotes(notes88);
        var detectedPcs = detected.Select(d => PitchClasses.Of(d.Midi)).ToHashSet();

        double total = chroma.Sum(), extra = 0;
        for (int pc = 0; pc < 12; pc++) if (!truePcs.Contains(pc)) extra += chroma[pc];

        double max = notes88.Max();
        var strongLow = played.Concat(detected.Where(d => d.Value >= StrongShare * max).Select(d => d.Midi)).ToHashSet();
        // Order: ① brushing → ② overtone → ③ ringing → ⑤ a semitone off → ⑥ open string → ⑦ octave (per MIDI only) → ④ other.
        var extras = new List<(int, double, ExtraCause)>();
        var midiExtras = new List<(int, double, ExtraCause)>();
        foreach (var (midi, value) in detected)
        {
            int pc = PitchClasses.Of(midi);
            if (!truePcs.Contains(pc))
                extras.Add((midi, value, isBrushing ? ExtraCause.Brushing
                    : OvertoneSteps.Any(s => strongLow.Contains(midi - s)) ? ExtraCause.Overtone
                    : previousPcs.Contains(pc) ? ExtraCause.Ringing
                    : truePcs.Contains(PitchClasses.Of(midi + 1)) || truePcs.Contains(PitchClasses.Of(midi - 1)) ? ExtraCause.Neighbor
                    : OpenStrings.Contains(midi) ? ExtraCause.OpenString
                    : ExtraCause.Other));
            if (!played.Contains(midi))
                midiExtras.Add((midi, value, isBrushing ? ExtraCause.Brushing
                    : OvertoneSteps.Any(s => strongLow.Contains(midi - s)) ? ExtraCause.Overtone
                    : previousPlayed.Contains(midi) ? ExtraCause.Ringing
                    : played.Contains(midi + 1) || played.Contains(midi - 1) ? ExtraCause.Neighbor
                    : OpenStrings.Contains(midi) ? ExtraCause.OpenString
                    : played.Any(p => p != midi && (p - midi) % 12 == 0) ? ExtraCause.Octave
                    : ExtraCause.Other));
        }
        return new BeatOveruse(truePcs, detectedPcs, extra, total, extras) { MidiExtras = midiExtras };
    }
}
