namespace ChordDetection.Core.Chords;

/// <summary>What a chord tone does in its chord; see <see cref="RuleBasedChordClassifier.RoleOf"/>.</summary>
public enum ToneRole { Root, Third, Fifth, Seventh, Tension }

/// <summary>
/// Importance of each chord tone. Multiplies both the points for a present tone and the penalty for a missing one.
/// All 1 = every tone counts the same (the former scoring).
/// </summary>
public sealed record ToneRoleWeights
{
    public double Root { get; init; } = 1.0;

    /// <summary>The 3rd (or the 2nd / 4th of sus chords): decides major / minor, the character of the chord.</summary>
    public double Third { get; init; } = 1.0;

    /// <summary>The 5th of a chord with a 3rd: often left out or weak on guitar. (In a power chord it counts like the root.)</summary>
    public double Fifth { get; init; } = 1.0;

    /// <summary>The 7th or 6th.</summary>
    public double Seventh { get; init; } = 1.0;

    /// <summary>Added tones such as the 9th of add9.</summary>
    public double Tension { get; init; } = 1.0;

    public double Of(ToneRole role) => role switch
    {
        ToneRole.Root => Root,
        ToneRole.Third => Third,
        ToneRole.Fifth => Fifth,
        ToneRole.Seventh => Seventh,
        _ => Tension,
    };
}

public sealed record ChordScoringOptions
{
    /// <summary>Normalised weight from which a pitch class counts as "present".</summary>
    public double PresenceThreshold { get; init; } = 0.15;

    /// <summary>Points per chord tone, multiplied by its weight.</summary>
    public double MatchWeight { get; init; } = 1.0;

    /// <summary>Penalty for each chord tone that is not present.</summary>
    public double MissingPenalty { get; init; } = 1.0;

    /// <summary>Penalty per non-chord tone, multiplied by its weight.</summary>
    public double ExtraPenalty { get; init; } = 1.0;

    /// <summary>Bonus when the bass note is the root.</summary>
    public double BassRootBonus { get; init; } = 0.5;

    /// <summary>
    /// Results scoring below this become N.C. A full triad scores 3 (3.5 with the root in the bass),
    /// a chord missing one tone about 1.5, so noise and incomplete chords are rejected.
    /// A 7th chord without the 5th is accepted through <see cref="OptionalFifthInSeventhChords"/>.
    /// </summary>
    public double MinScore { get; init; } = 2.0;

    /// <summary>
    /// True: a missing perfect 5th is not penalised in chord types marked <see cref="ChordType.OptionalFifth"/> (7, M7, m7). Guitar voicings often leave it out
    /// (open C7 x32310 = C E Bb C E); with the penalty they scored about 1.3–1.8 on real recordings and became N.C.
    /// </summary>
    public bool OptionalFifthInSeventhChords { get; init; } = true;

    /// <summary>Fewer present pitch classes than this → N.C. (a single note is not a chord).</summary>
    public int MinPitchClasses { get; init; } = 2;

    /// <summary>
    /// Softmax temperature turning scores into probabilities (確からしさ). Smaller = the winner takes more.
    /// Scores are in "points" (a full triad ≈ 3), so at 0.4 a chord one tone short (−1 point) gets e^−2.5 ≈ 8 % of the winner's weight.
    /// </summary>
    public double ConfidenceTemperature { get; init; } = 0.4;

    /// <summary>Candidates kept per result; more than are shown so that simplification can add them up.</summary>
    public int CandidateCount { get; init; } = 8;

    /// <summary>
    /// When the winner leads the runner-up by less than this (in probability), the confidence is lowered
    /// further, down to 60 % of the winner's probability at a tie: the classifier is torn between the two.
    /// </summary>
    public double AmbiguousMargin { get; init; } = ChordConfidence.DefaultAmbiguousMargin;

    /// <summary>Importance of root / 3rd / 5th / 7th (all 1 = equal).</summary>
    public ToneRoleWeights Roles { get; init; } = new();

    /// <summary>
    /// Penalty factor for a non-chord tone a semitone away from a chord tone that is clearly stronger than it
    /// (bleed between neighbouring pitches, which the model produces next to loud notes). 1 = off.
    /// </summary>
    public double NeighborExtraFactor { get; init; } = 1.0;
}

/// <summary>
/// Stage 6: scores every (root × chord type) pair against the dictionary and returns the best one.
/// score = Σ match(weight) − missing tones − Σ extra(weight) + bass bonus.
/// </summary>
public sealed class RuleBasedChordClassifier : IChordClassifier
{
    private readonly ChordCatalog _catalog;
    private readonly ChordScoringOptions _options;

    public RuleBasedChordClassifier(ChordCatalog? catalog = null, ChordScoringOptions? options = null)
    {
        _catalog = catalog ?? ChordCatalog.Default;
        _options = options ?? new ChordScoringOptions();
    }

    public ChordResult Classify(PitchClassProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        int present = Enumerable.Range(0, 12).Count(pc => profile[pc] >= _options.PresenceThreshold);
        if (present < _options.MinPitchClasses) return ChordResult.NoChord;

        var scored = new List<ChordResult>(12 * _catalog.Types.Count);
        for (int root = 0; root < 12; root++)
            foreach (var type in _catalog.Types)
                scored.Add(new ChordResult(root, type, profile.BassPitchClass, Score(profile, root, type)));
        // The winner is chosen exactly as before (IsBetter's tie rules); the rest follow by score.
        var best = scored[0];
        foreach (var c in scored) if (IsBetter(c, best)) best = c;
        if (best.Score < _options.MinScore) return ChordResult.NoChord;
        scored = [best, .. scored.Where(c => !ReferenceEquals(c, best)).OrderByDescending(c => c.Score)];

        // Softmax over every (root × type) pair, shifted by the best score for numerical safety.
        double t = Math.Max(1e-6, _options.ConfidenceTemperature);
        var weights = scored.Select(c => Math.Exp((c.Score - best.Score) / t)).ToArray();
        double sum = weights.Sum();
        var candidates = scored.Take(Math.Max(1, _options.CandidateCount))
            .Select((c, i) => new ChordCandidate(c, weights[i] / sum))
            .ToList();

        return best with
        {
            Confidence = ChordConfidence.Of(candidates, _options.AmbiguousMargin),
            Candidates = candidates,
        };
    }

    /// <summary>Score of one candidate. Public so that the UI or tests can show the reasoning.</summary>
    public double Score(PitchClassProfile profile, int root, ChordType type)
    {
        double score = 0;
        for (int pc = 0; pc < 12; pc++)
        {
            double w = profile[pc];
            int interval = ((pc - root) % 12 + 12) % 12;
            if (type.Contains(interval))
            {
                double importance = _options.Roles.Of(RoleOf(type, interval));
                score += _options.MatchWeight * importance * w;
                if (w < _options.PresenceThreshold && !IsOptionalFifth(type, interval)) score -= _options.MissingPenalty * importance;
            }
            else
            {
                score -= _options.ExtraPenalty * w * (IsBleed(profile, root, type, pc) ? _options.NeighborExtraFactor : 1.0);
            }
        }

        if (profile.BassPitchClass == root) score += _options.BassRootBonus;
        return score;
    }

    /// <summary>
    /// Role of <paramref name="interval"/> in <paramref name="type"/>: 3/4 (and 2/5 of chords without a 3rd) = 3rd,
    /// 6/7/8 = 5th (but root-like in a power chord, which has nothing else), 9/10/11 = 7th, any other = tension.
    /// </summary>
    public static ToneRole RoleOf(ChordType type, int interval)
    {
        bool hasThird = type.Contains(3) || type.Contains(4);
        return interval switch
        {
            0 => ToneRole.Root,
            3 or 4 => ToneRole.Third,
            2 or 5 when !hasThird => ToneRole.Third,
            6 or 7 or 8 when !hasThird && !type.Contains(2) && !type.Contains(5) => ToneRole.Root,
            6 or 7 or 8 => ToneRole.Fifth,
            9 or 10 or 11 => ToneRole.Seventh,
            _ => ToneRole.Tension,
        };
    }

    /// <summary>A non-chord tone right next to a chord tone at least twice as strong (pitch bleed).</summary>
    private bool IsBleed(PitchClassProfile profile, int root, ChordType type, int pc)
    {
        if (_options.NeighborExtraFactor == 1.0) return false;
        double w = profile[pc];
        foreach (int neighbour in new[] { pc - 1, pc + 1 })
        {
            int interval = ((neighbour - root) % 12 + 12) % 12;
            if (type.Contains(interval) && profile[neighbour] >= 2 * w) return true;
        }
        return false;
    }

    private bool IsOptionalFifth(ChordType type, int interval) =>
        _options.OptionalFifthInSeventhChords && interval == 7 && type.OptionalFifth;

    /// <summary>Higher score wins; ties prefer bass = root, then simpler chords.</summary>
    private static bool IsBetter(ChordResult a, ChordResult b)
    {
        const double eps = 1e-9;
        if (a.Score > b.Score + eps) return true;
        if (a.Score < b.Score - eps) return false;

        bool aBass = a.Bass == a.Root, bBass = b.Bass == b.Root;
        if (aBass != bBass) return aBass;
        if (a.Type!.Level != b.Type!.Level) return a.Type.Level < b.Type.Level;
        return a.Type.Intervals.Count < b.Type.Intervals.Count;
    }
}
