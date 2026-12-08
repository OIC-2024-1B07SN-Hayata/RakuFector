namespace ChordDetection.Core.Beats;

/// <summary>
/// How readily the beat-wise pipeline changes chords (切り替えの速さ). Default leaves the options as they are; the other three set
/// the change cost κ (in score units). The app's settings (<see cref="DetectionProfiles.Beats"/>) are ふつう, so Default and
/// Normal give the same result there.
/// Chosen by the user; the scores of a take are kept, so switching only reruns the Viterbi (<see cref="BeatChordPipeline.Decode"/>).
/// </summary>
public enum ChangeSpeed
{
    /// <summary>The options unchanged.</summary>
    Default,

    /// <summary>ゆっくり: κ = 0.5, for slow songs.</summary>
    Slow,

    /// <summary>ふつう: κ = 0.333.</summary>
    Normal,

    /// <summary>速い: κ = 0.2, for chords that change every beat.</summary>
    Fast,
}

/// <summary>
/// The presets of <see cref="ChangeSpeed"/>. Only the Viterbi's stay changes, so the shown probabilities do not; the stay
/// probability is set from κ: stay = e^(κ/T) / (24 + e^(κ/T)), i.e. κ = T · ln(24 · stay / (1 − stay)) for 25 states.
/// Evaluated with the recommended values (temperature 0.05; eval_results/fast_change).
/// </summary>
public static class ChangeSpeeds
{
    /// <summary>Weight λ of the weak key prior evaluated with the presets (<see cref="DetectionProfiles.Beats"/> turns it on).</summary>
    public const double KeyPriorLambda = 0.03;

    /// <summary>κ of a preset; null for Default.</summary>
    public static double? Kappa(ChangeSpeed speed) => speed switch
    {
        ChangeSpeed.Slow => 0.5,
        ChangeSpeed.Normal => 0.333,
        ChangeSpeed.Fast => 0.2,
        _ => null,
    };

    public static double StayFor(double temperature, double kappa, int states = 25)
    {
        double e = Math.Exp(kappa / Math.Max(1e-9, temperature));
        return e / (states - 1 + e);
    }

    public static double KappaOf(double temperature, double stay, int states = 25) =>
        temperature * Math.Log((states - 1) * stay / (1 - stay));

    /// <summary>The options with the preset's fixed stay (from κ and the temperature); Default returns them unchanged.</summary>
    public static BeatChordOptions Apply(BeatChordOptions o, ChangeSpeed speed) =>
        Kappa(speed) is not double k ? o : o with { Stay = StayMode.Fixed, SelfTransition = StayFor(o.Temperature, k) };
}
