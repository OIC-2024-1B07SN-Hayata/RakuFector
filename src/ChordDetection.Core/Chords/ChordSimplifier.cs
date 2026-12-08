namespace ChordDetection.Core.Chords;

/// <summary>A chord as it appears on screen (after simplification and merging).</summary>
public sealed record DisplayedChord(double StartSeconds, double EndSeconds, ChordResult Chord)
{
    public string Name => Chord.Name;
    public double Duration => EndSeconds - StartSeconds;
}

/// <summary>
/// Stage 7: converts detailed results to the selected display level.
/// Classification is always done at the detailed level; only this step changes when the user
/// switches the level, so no re-analysis is needed (design ③).
/// </summary>
public sealed class ChordSimplifier
{
    private readonly ChordCatalog _catalog;

    public ChordSimplifier(ChordCatalog? catalog = null)
    {
        _catalog = catalog ?? ChordCatalog.Default;
    }

    /// <param name="alsoShown">Symbols kept as they are even above <paramref name="level"/> (e.g. "m7", "sus4").</param>
    public ChordResult Simplify(ChordResult chord, DisplayLevel level, IReadOnlySet<string>? alsoShown = null)
    {
        if (chord.IsNoChord) return chord;

        var type = chord.Type!;
        // Follow the SimplifiesTo chain until the type fits the level.
        int guard = 0;
        while (type.Level > (int)level && alsoShown?.Contains(type.Symbol) != true)
        {
            if (type.SimplifiesTo is null || ++guard > 16) break;
            type = _catalog[type.SimplifiesTo];
        }

        // Slash bass is shown only at the detailed level.
        int? bass = level >= DisplayLevel.Detailed ? chord.Bass : null;
        var simplified = chord with { Type = type, Bass = bass };
        if (chord.Candidates.Count == 0) return simplified;

        // Candidates that now read the same are one candidate: their probabilities add up
        // (at the basic level "A" collects A, A7sus4, Asus4 …).
        var merged = new List<ChordCandidate>();
        foreach (var c in chord.Candidates)
        {
            var s = SimplifyType(c.Chord, level, alsoShown);
            int i = merged.FindIndex(m => m.Chord.Name == s.Name);
            if (i < 0) merged.Add(new ChordCandidate(s, c.Probability));
            else merged[i] = merged[i] with { Probability = merged[i].Probability + c.Probability };
        }

        // The shown chord comes first whatever the sums say, so the list always starts with what is on screen.
        int self = merged.FindIndex(m => m.Chord.Name == simplified.Name);
        double selfProbability = self >= 0 ? merged[self].Probability : 0;
        if (self >= 0) merged.RemoveAt(self);
        var ordered = merged.OrderByDescending(m => m.Probability).ToList();
        ordered.Insert(0, new ChordCandidate(simplified with { Candidates = [] }, selfProbability));

        return simplified with { Candidates = ordered, Confidence = ChordConfidence.Of(ordered) };
    }

    /// <summary>Type and bass of <paramref name="chord"/> at the display level, without touching its candidates.</summary>
    private ChordResult SimplifyType(ChordResult chord, DisplayLevel level, IReadOnlySet<string>? alsoShown) =>
        Simplify(chord with { Candidates = [] }, level, alsoShown);

    /// <summary>
    /// Simplifies a timeline and merges neighbours that now have the same name
    /// (e.g. "C → Cmaj7" becomes one "C" at the basic level).
    /// </summary>
    /// <param name="triadWithBass">
    /// Show every chord as its major / minor triad with the bass as a slash (<see cref="TriadWithBass"/>);
    /// <paramref name="level"/> and <paramref name="alsoShown"/> are then not used.
    /// </param>
    /// <param name="sixthBassAsMinor">With <paramref name="triadWithBass"/>: a major triad over its major 6th as the relative minor (D/B → Bm).</param>
    public IReadOnlyList<DisplayedChord> SimplifyTimeline(
        IEnumerable<DetectedChord> chords, DisplayLevel level, double maxMergeGapSeconds = 0.5,
        IReadOnlySet<string>? alsoShown = null, bool triadWithBass = false, bool sixthBassAsMinor = false)
    {
        var result = new List<DisplayedChord>();
        foreach (var c in chords.OrderBy(c => c.StartSeconds))
        {
            var simplified = triadWithBass ? TriadWithBass(c, sixthBassAsMinor) : Simplify(c.Chord, level, alsoShown);
            if (result.Count > 0)
            {
                var last = result[^1];
                if (last.Name == simplified.Name && c.StartSeconds - last.EndSeconds <= maxMergeGapSeconds)
                {
                    result[^1] = Merge(last, c.StartSeconds, c.EndSeconds, simplified);
                    continue;
                }
            }
            result.Add(new DisplayedChord(c.StartSeconds, c.EndSeconds, simplified));
        }
        return result;
    }

    /// <summary>
    /// The chord as a major / minor triad (7th, sus and add chords as the triad they simplify to, a power chord as major)
    /// with the bass as a slash when it is not the root: the chord's own bass when it is an inversion, otherwise the lowest
    /// sounding pitch of its segment (the beat-wise pipeline always gives root-position chords). A7sus4/E → A/E, Bm7 → Bm,
    /// D5 → D, D over an A bass → D/A.
    /// </summary>
    public ChordResult TriadWithBass(DetectedChord detected) => TriadWithBass(detected, sixthBassAsMinor: false);

    /// <summary>
    /// <see cref="TriadWithBass(DetectedChord)"/>; with <paramref name="sixthBassAsMinor"/> a major triad whose bass is its major 6th
    /// is shown as the relative minor in root position (D/B → Bm, G/E → Em, A/F# → F#m): the bass and the triad are then the
    /// four notes of the minor 7th chord.
    /// </summary>
    public ChordResult TriadWithBass(DetectedChord detected, bool sixthBassAsMinor)
    {
        ArgumentNullException.ThrowIfNull(detected);
        var chord = detected.Chord;
        if (chord.IsNoChord) return chord;
        var triad = Simplify(chord, DisplayLevel.Basic);
        if (triad.Type?.Symbol == "5" && _catalog.TryGet("", out var major)) triad = Retype(triad, major);
        int? bass = chord.IsInversion ? chord.Bass
            : detected.Segment?.BassPitch is int pitch ? Models.PitchClasses.Of(pitch) : null;
        var shown = triad with { Bass = bass is int b && b != triad.Root ? b : null };
        return sixthBassAsMinor ? SixthBassAsMinor(shown) : shown;
    }

    /// <summary>A major triad over its major 6th as the relative minor in root position (D/B → Bm); any other chord unchanged.</summary>
    public ChordResult SixthBassAsMinor(ChordResult shown)
    {
        ArgumentNullException.ThrowIfNull(shown);
        if (shown.IsNoChord || shown.Bass is not int bass || shown.Type?.Symbol != ""
            || Models.PitchClasses.Of(bass - shown.Root) != 9 || !_catalog.TryGet("m", out var minor)) return shown;
        return shown with { Root = bass, Type = minor, Bass = null };
    }

    private static ChordResult Retype(ChordResult chord, ChordType type) => chord with
    {
        Type = type,
        Candidates = [.. chord.Candidates.Select(c => c with { Chord = c.Chord.Type?.Symbol == "5" ? c.Chord with { Type = type } : c.Chord })],
    };

    /// <summary>
    /// Joins a segment to the shown chord before it. The confidence is the duration-weighted mean; the candidates
    /// (and the rest of the chord) come from the longer part.
    /// </summary>
    private static DisplayedChord Merge(DisplayedChord last, double start, double end, ChordResult next)
    {
        double lastLength = Math.Max(0, last.EndSeconds - last.StartSeconds);
        double nextLength = Math.Max(0, end - start);
        var chord = nextLength > lastLength ? next : last.Chord;
        double? confidence = last.Chord.Confidence is { } a && next.Confidence is { } b && lastLength + nextLength > 0
            ? (a * lastLength + b * nextLength) / (lastLength + nextLength)
            : chord.Confidence;
        return last with
        {
            EndSeconds = Math.Max(last.EndSeconds, end),
            Chord = chord with { Confidence = confidence },
        };
    }
}
