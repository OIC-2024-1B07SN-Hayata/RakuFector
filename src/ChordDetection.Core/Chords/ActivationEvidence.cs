using ChordDetection.Core.Models;
using ChordDetection.Core.Segmentation;

namespace ChordDetection.Core.Chords;

public sealed record ActivationEvidenceOptions
{
    /// <summary>
    /// How much a pitch heard only by the model counts compared with a decoded note of the same strength and length.
    /// 0 = off (only decoded notes are used, as before).
    /// </summary>
    public double Weight { get; init; } = 0.5;

    /// <summary>Mean frame activation over the segment from which a pitch without a note is added.</summary>
    public double MinMeanActivation { get; init; } = 0.15;
}

/// <summary>
/// Adds the pitches the model heard in a segment but that never became notes (below the decoder's thresholds,
/// e.g. a softly played 7th at 0.25–0.35), so the chord decision is not an all-or-nothing cut at the threshold.
/// Pitches that already have a note in the segment are left as they are, so notes ringing on from the previous chord
/// (weakened by <see cref="NoteSegmenterOptions.SustainedNoteWeight"/>) are not strengthened again.
/// The bass is not changed. The added notes go through <see cref="HarmonicFilter"/> like every other note.
/// </summary>
public sealed class ActivationEvidence
{
    private const int Bins = BasicPitchConstants.NoteBins;
    private const double FrameSeconds = (double)BasicPitchConstants.FftHop / BasicPitchConstants.SampleRate;

    public ActivationEvidence(ActivationEvidenceOptions? options = null)
    {
        Options = options ?? new ActivationEvidenceOptions();
    }

    public ActivationEvidenceOptions Options { get; }

    /// <param name="activations">Model output (whole audio, or a tail of it starting at <paramref name="firstFrame"/>).</param>
    /// <param name="firstFrame">Whole-audio frame index of the first frame of <paramref name="activations"/>.</param>
    /// <param name="minBin">First pitch bin to read (the decoder's lower frequency limit).</param>
    /// <param name="maxBin">Pitch bin after the last one to read (the decoder's upper frequency limit).</param>
    /// <param name="scale">Multiplies <see cref="ActivationEvidenceOptions.Weight"/> (e.g. the segment's reliability).</param>
    public NoteSegment Augment(NoteSegment segment, NoteActivations activations, int firstFrame = 0, int minBin = 0, int maxBin = Bins,
        double scale = 1)
    {
        ArgumentNullException.ThrowIfNull(segment);
        ArgumentNullException.ThrowIfNull(activations);
        double weight = Options.Weight * scale;
        if (weight <= 0) return segment;

        int start = SecondsToFrame(segment.StartSeconds) - firstFrame;
        int end = SecondsToFrame(segment.EndSeconds) - firstFrame;
        start = Math.Max(0, start);
        end = Math.Min(activations.FrameCount, end);
        if (end <= start) return segment;

        var present = segment.Notes.Select(n => n.Pitch).ToHashSet();
        var added = new List<SegmentNote>();
        int count = end - start;
        for (int bin = Math.Max(0, minBin); bin < Math.Min(Bins, maxBin); bin++)
        {
            int pitch = bin + BasicPitchConstants.MidiOffset;
            if (present.Contains(pitch)) continue;

            double sum = 0;
            int heard = 0;
            for (int t = start; t < end; t++)
            {
                double v = activations.Frames[t * Bins + bin];
                sum += v;
                if (v >= Options.MinMeanActivation) heard++;
            }
            double mean = sum / count;
            if (mean < Options.MinMeanActivation) continue;
            // Same scale as a decoded note: overlap seconds × amplitude (= mean activation).
            added.Add(new SegmentNote(pitch, weight * mean * count * FrameSeconds, (double)heard / count));
        }
        if (added.Count == 0) return segment;
        return segment with { Notes = [.. segment.Notes.Concat(added).OrderBy(n => n.Pitch)] };
    }

    /// <summary>First frame whose time (<see cref="BasicPitchConstants.FrameToSeconds"/>) is not before <paramref name="seconds"/>.</summary>
    public static int SecondsToFrame(double seconds)
    {
        if (seconds <= 0) return 0;
        // FrameToSeconds is increasing; start from the plain estimate and correct for the window alignment.
        int frame = (int)Math.Floor(seconds / FrameSeconds);
        while (frame > 0 && BasicPitchConstants.FrameToSeconds(frame - 1) >= seconds) frame--;
        while (BasicPitchConstants.FrameToSeconds(frame) < seconds) frame++;
        return frame;
    }
}
