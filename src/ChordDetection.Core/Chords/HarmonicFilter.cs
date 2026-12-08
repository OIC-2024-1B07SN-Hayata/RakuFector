using ChordDetection.Core.Segmentation;

namespace ChordDetection.Core.Chords;

public sealed record HarmonicFilterOptions
{
    /// <summary>
    /// Semitones above a lower note where its overtones fall and add a NEW pitch class:
    /// 28 = 5th harmonic (major 3rd), 34 = 7th (minor 7th), 38 = 9th (major 2nd), 40 = 10th (major 3rd).
    /// Octaves (12, 24, 36) are left alone: they repeat the lower note's pitch class.
    /// </summary>
    public IReadOnlyList<int> Intervals { get; init; } = [28, 34, 38, 40];

    /// <summary>
    /// The 3rd and 6th harmonics (19, 31 = a fifth above): weakened only when nothing else plays that pitch class.
    /// Above the root they are the chord's own fifth, but above the 3rd or 5th they add a false tone
    /// (E → B makes C look like CM7, D above G makes G look like Gadd9). A real fifth is normally fretted
    /// as its own note (at +7), so a pitch class heard only at these positions is most likely an overtone.
    /// </summary>
    public IReadOnlyList<int> IsolatedIntervals { get; init; } = [19, 31];

    /// <summary>A note counts as an overtone only when it is not stronger than the lower note × this (2 = up to twice as loud).</summary>
    public double MaxRelativeWeight { get; init; } = 2.0;

    /// <summary>Weight multiplier for notes that look like overtones (0 = remove, 1 = keep).</summary>
    public double Attenuation { get; init; } = 0.3;

    /// <summary>
    /// Weight multiplier for lone fifth overtones (<see cref="IsolatedIntervals"/>). Stronger than <see cref="Attenuation"/>:
    /// the false tone completes a 7th or add9 chord, which gains a whole chord tone, so it must drop below the
    /// classifier's presence threshold to stop winning.
    /// </summary>
    public double IsolatedAttenuation { get; init; } = 0.15;
}

/// <summary>Why a note was taken as an overtone: the lower note it belongs to and the interval above it.</summary>
/// <param name="IsLoneFifth">True for a fifth overtone (+19 / +31) weakened because nothing else plays its pitch class.</param>
public sealed record OvertoneInfo(int LowerPitch, int Interval, bool IsLoneFifth, double Factor);

/// <summary>
/// Weakens notes that are probably overtones of a lower note in the same segment.
/// Distortion makes overtones strong enough to be detected as notes; without this, an E5 power chord
/// gains G# (5th harmonic) and D (7th harmonic) and is classified as E7, or scores too low (N.C.).
/// </summary>
public sealed class HarmonicFilter
{
    private readonly HarmonicFilterOptions _options;

    public HarmonicFilter(HarmonicFilterOptions? options = null)
    {
        _options = options ?? new HarmonicFilterOptions();
    }

    /// <summary>Returns the notes with overtone weights reduced (pitches and order unchanged).</summary>
    public IReadOnlyList<SegmentNote> Apply(IReadOnlyList<SegmentNote> notes)
    {
        ArgumentNullException.ThrowIfNull(notes);
        var result = new List<SegmentNote>(notes.Count);
        foreach (var note in notes)
        {
            // Compare with the original weights so that attenuations do not cascade.
            var info = Explain(note, notes);
            result.Add(info is null ? note : note with { Weight = note.Weight * info.Factor });
        }
        return result;
    }

    /// <summary>Why <paramref name="note"/> is weakened as an overtone of a lower note in <paramref name="notes"/>; null when it is not.</summary>
    public OvertoneInfo? Explain(SegmentNote note, IReadOnlyList<SegmentNote> notes)
    {
        if (LowerAt(note, notes, _options.Intervals) is { } lower)
            return new OvertoneInfo(lower.Pitch, note.Pitch - lower.Pitch, false, _options.Attenuation);
        if (LowerAt(note, notes, _options.IsolatedIntervals) is { } root && !PlayedElsewhere(note, notes))
            return new OvertoneInfo(root.Pitch, note.Pitch - root.Pitch, true, _options.IsolatedAttenuation);
        return null;
    }

    private SegmentNote? LowerAt(SegmentNote note, IReadOnlyList<SegmentNote> notes, IReadOnlyList<int> intervals) =>
        notes.FirstOrDefault(lower =>
            intervals.Contains(note.Pitch - lower.Pitch) &&
            note.Weight <= lower.Weight * _options.MaxRelativeWeight);

    /// <summary>True when <paramref name="note"/> sits at one of <paramref name="intervals"/> above a lower, not much weaker note.</summary>
    private bool IsOvertoneAt(SegmentNote note, IReadOnlyList<SegmentNote> notes, IReadOnlyList<int> intervals) =>
        LowerAt(note, notes, intervals) is not null;

    /// <summary>
    /// True when another note of the same pitch class sounds that is not itself at a fifth-overtone position,
    /// i.e. the pitch class is really played (then the note is kept).
    /// </summary>
    private bool PlayedElsewhere(SegmentNote note, IReadOnlyList<SegmentNote> notes) =>
        notes.Any(other =>
            !ReferenceEquals(other, note) && other.Pitch != note.Pitch &&
            ((other.Pitch - note.Pitch) % 12 + 12) % 12 == 0 &&
            !IsOvertoneAt(other, notes, _options.IsolatedIntervals));
}
