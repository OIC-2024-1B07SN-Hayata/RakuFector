namespace ChordDetection.Core.Chords;

public sealed record ChordStabilizerOptions
{
    /// <summary>判定保留: keep the previous chord over a doubtful segment that also heard it.</summary>
    public bool HoldEnabled { get; init; } = true;

    /// <summary>Confidence below which a segment is doubtful (判定保留).</summary>
    public double HoldBelow { get; init; } = 0.35;

    /// <summary>ヒステリシス: change only when the new chord is clearly more probable than the current one in that segment.</summary>
    public bool HysteresisEnabled { get; init; } = true;

    /// <summary>Probability lead the new chord needs over the current chord (both from the segment's candidates).</summary>
    public double SwitchMargin { get; init; } = 0.15;

    /// <summary>
    /// The new chord must also be the result of this many segments in a row (1 = no such condition). As the analysis runs
    /// on a recording, the change is still placed at the first of them, so this adds no delay.
    /// </summary>
    public int MinSwitchSegments { get; init; } = 1;

    /// <summary>A silence longer than this forgets the current chord.</summary>
    public double MaxGapSeconds { get; init; } = 1.0;

    /// <summary>
    /// A gap between two chords up to this long is filled by the earlier chord (0 = off). Brush strokes and muted strings
    /// usually make the pitch model hear nothing, which left the chord blocks of a cutting pattern full of holes.
    /// </summary>
    public double FillGapSeconds { get; init; } = 0.6;
}

/// <summary>
/// Last step after <see cref="ChordSequenceRefiner"/>: keeps the current chord unless a segment clearly shows another one.
/// A segment only switches away from the current chord when the current chord is not even among its candidates, or when
/// the new chord leads it by <see cref="ChordStabilizerOptions.SwitchMargin"/>, is not doubtful, and lasts for
/// <see cref="ChordStabilizerOptions.MinSwitchSegments"/> segments. Kept segments show the current chord with the
/// probability the segment gave it, so their confidence (%) stays honest.
/// </summary>
public sealed class ChordStabilizer
{
    private readonly ChordStabilizerOptions _options;

    public ChordStabilizer(ChordStabilizerOptions? options = null)
    {
        _options = options ?? new ChordStabilizerOptions();
    }

    public ChordAnalysis Stabilize(ChordAnalysis analysis)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        return analysis with { Chords = Stabilize(analysis.Chords) };
    }

    public IReadOnlyList<DetectedChord> Stabilize(IReadOnlyList<DetectedChord> chords)
    {
        ArgumentNullException.ThrowIfNull(chords);
        var o = _options;
        var ordered = FillGaps(chords.OrderBy(c => c.StartSeconds).ToList());
        if (!o.HoldEnabled && !o.HysteresisEnabled && o.MinSwitchSegments <= 1) return ordered;

        var result = new List<DetectedChord>(ordered.Count);
        string? current = null;
        double currentEnd = double.NegativeInfinity;
        for (int i = 0; i < ordered.Count; i++)
        {
            var c = ordered[i];
            if (c.Chord.IsNoChord)
            {
                result.Add(c);
                current = null;
                continue;
            }
            if (current is not null && c.StartSeconds - currentEnd > o.MaxGapSeconds) current = null;

            string name = c.Chord.NameWithoutBass;
            if (current is not null && name != current && Keeps(ordered, i, current))
                c = ChordSequenceRefiner.Retarget(c, current);
            result.Add(c);
            current = c.Chord.NameWithoutBass;
            currentEnd = c.EndSeconds;
        }
        return result;
    }

    /// <summary>Extends a chord over a following gap of up to <see cref="ChordStabilizerOptions.FillGapSeconds"/> before the next chord.</summary>
    private List<DetectedChord> FillGaps(List<DetectedChord> ordered)
    {
        if (_options.FillGapSeconds <= 0) return ordered;
        for (int i = 0; i + 1 < ordered.Count; i++)
        {
            var (a, b) = (ordered[i], ordered[i + 1]);
            double gap = b.StartSeconds - a.EndSeconds;
            if (a.Chord.IsNoChord || b.Chord.IsNoChord || gap <= 0 || gap > _options.FillGapSeconds) continue;
            ordered[i] = a with { EndSeconds = b.StartSeconds };
        }
        return ordered;
    }

    /// <summary>True when segment <paramref name="i"/> should keep <paramref name="current"/> instead of its own result.</summary>
    private bool Keeps(List<DetectedChord> chords, int i, string current)
    {
        var c = chords[i].Chord;
        double pCurrent = c.Candidates.FirstOrDefault(x => x.Chord.NameWithoutBass == current)?.Probability ?? 0;
        if (pCurrent <= 0) return false; // the current chord was not heard at all: follow the sound
        double pNew = c.Candidates.Count > 0 ? c.Candidates[0].Probability : 0;

        if (_options.HoldEnabled && (c.Confidence ?? 1) < _options.HoldBelow) return true;
        if (_options.HysteresisEnabled && pNew - pCurrent < _options.SwitchMargin) return true;
        if (_options.MinSwitchSegments > 1)
        {
            string name = c.NameWithoutBass;
            for (int k = 1; k < _options.MinSwitchSegments; k++)
            {
                if (i + k >= chords.Count || chords[i + k].Chord.IsNoChord) break; // the end or a silence: nothing contradicts it
                if (chords[i + k].Chord.NameWithoutBass != name) return true;
            }
        }
        return false;
    }
}
