namespace ChordDetection.Core.Chords;

/// <summary>
/// One possible reading of a segment and its share of the softmax over all scored chords.
/// The probability is a measure of confidence (確からしさ), not an accuracy.
/// </summary>
public sealed record ChordCandidate(ChordResult Chord, double Probability);
