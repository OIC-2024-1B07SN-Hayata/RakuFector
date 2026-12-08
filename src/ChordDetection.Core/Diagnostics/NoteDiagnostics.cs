using System.Globalization;
using System.Text;
using ChordDetection.Core.Chords;
using ChordDetection.Core.Models;
using ChordDetection.Core.Notes;
using ChordDetection.Core.Segmentation;

namespace ChordDetection.Core.Diagnostics;

/// <summary>Where a pitch ended up in the chord decision of one segment.</summary>
public enum NoteFate
{
    /// <summary>Counted by the classifier (shown under the chord).</summary>
    Counted,

    /// <summary>Weakened as an overtone, then below the presence threshold.</summary>
    Overtone,

    /// <summary>In the segment, but too weak / too short compared with the strongest note.</summary>
    BelowPresence,

    /// <summary>Decoded as a note, but quieter than the segmenter's MinAmplitude, so never part of a segment.</summary>
    BelowMinAmplitude,

    /// <summary>The model heard it a little, but not enough to become a note (thresholds / onset / length).</summary>
    NotDecoded,

    /// <summary>Outside the decoder's frequency range (low cut / high limit).</summary>
    OutOfRange,
}

/// <summary>One row of the diagnostics log: a pitch in a segment and why it was or was not counted.</summary>
/// <param name="SoundingSeconds">Time the pitch sounds inside the segment.</param>
/// <param name="Amplitude">Mean model probability of the decoded note(s), 0..1; null when not decoded.</param>
/// <param name="Weight">Segment weight (seconds × amplitude, ringing-on notes reduced); null outside the segment.</param>
/// <param name="FilteredWeight">Weight after overtone suppression.</param>
/// <param name="Relative">FilteredWeight ÷ the strongest note's, compared with the presence threshold.</param>
/// <param name="RingingOn">True when the weight was reduced as a note ringing on from the previous chord.</param>
/// <param name="FramePeak">Highest "sounding" probability of the model for this pitch in the segment.</param>
/// <param name="OnsetPeak">Highest "starts here" probability of the model for this pitch in the segment.</param>
public sealed record NoteDiagnostic(
    double SegmentStart, double SegmentEnd, string Chord, int Pitch, NoteFate Fate, string Reason,
    double? NoteStart, double? NoteEnd, double? SoundingSeconds, double? Amplitude,
    double? Weight, double? FilteredWeight, double? Relative, bool RingingOn, string Overtone,
    double? FramePeak, double? OnsetPeak);

/// <summary>
/// Explains, for every segment, what happened to each pitch on the way to the chord: counted, weakened as an overtone,
/// too weak compared with the strongest note, below the note-amplitude limit, or heard by the model but never a note.
/// Shows at which stage a note that was played (e.g. the B of A B D) was lost, so the right setting can be changed.
/// </summary>
public static class NoteDiagnostics
{
    /// <summary>Model probabilities below this are not listed for pitches that never became notes (keeps the log short).</summary>
    public const double MinListedPeak = 0.1;

    public static IReadOnlyList<NoteDiagnostic> Explain(ChordAnalysis analysis, DetectionSensitivity sensitivity, HarmonicFilter? harmonics = null)
    {
        ArgumentNullException.ThrowIfNull(analysis);
        harmonics ??= new HarmonicFilter();
        var decoder = DetectionProfiles.Decoder(sensitivity);
        var segmenter = DetectionProfiles.Segmenter(sensitivity);
        double presence = DetectionProfiles.Scoring(sensitivity).PresenceThreshold;

        var rows = new List<NoteDiagnostic>();
        foreach (var chord in analysis.Chords.Where(c => c.Segment is not null).OrderBy(c => c.StartSeconds))
        {
            var segment = chord.Segment;
            double start = chord.StartSeconds, end = chord.EndSeconds;
            string name = chord.Chord.Name;
            var overlapping = analysis.Notes.Where(n => n.StartSeconds < end && n.EndSeconds > start).ToList();
            var peaks = Peaks(analysis, start, end);

            var filtered = harmonics.Apply(segment.Notes);
            double max = filtered.Count == 0 ? 0 : filtered.Max(n => n.Weight);
            var listed = new HashSet<int>();

            // 1. Notes of the segment: counted, overtone or too weak.
            for (int i = 0; i < segment.Notes.Count; i++)
            {
                var note = segment.Notes[i];
                double after = filtered[i].Weight;
                double relative = max > 0 ? after / max : 0;
                var raw = overlapping.Where(n => n.Pitch == note.Pitch).ToList();
                double sounding = raw.Sum(n => Math.Min(n.EndSeconds, end) - Math.Max(n.StartSeconds, start));
                double plain = raw.Sum(n => (Math.Min(n.EndSeconds, end) - Math.Max(n.StartSeconds, start)) * n.Amplitude);
                bool ringing = plain > 0 && note.Weight < plain * 0.99;
                var overtone = harmonics.Explain(note, segment.Notes);
                string overtoneText = overtone is null ? ""
                    : $"{PitchClasses.MidiName(overtone.LowerPitch)} の倍音（+{overtone.Interval}）×{overtone.Factor:0.##}";

                NoteFate fate;
                string reason;
                if (relative >= presence)
                {
                    fate = NoteFate.Counted;
                    reason = raw.Count == 0 ? "採用（音にはならなかったが、AI の確率から補った音）" : "採用";
                }
                else if (overtone is not null && note.Weight / max >= presence)
                {
                    fate = NoteFate.Overtone;
                    reason = $"倍音とみなして弱めた結果、基準未満（{relative:P0} < {presence:P0}）";
                }
                else
                {
                    fate = NoteFate.BelowPresence;
                    reason = $"一番強い音と比べて弱い・短い（{relative:P0} < {presence:P0}）" + (ringing ? "。前のコードの残りとして重みを下げている" : "");
                }

                rows.Add(new NoteDiagnostic(start, end, name, note.Pitch, fate, reason,
                    raw.Count > 0 ? raw.Min(n => n.StartSeconds) : null, raw.Count > 0 ? raw.Max(n => n.EndSeconds) : null,
                    sounding, raw.Count > 0 ? raw.Average(n => n.Amplitude) : null,
                    note.Weight, after, relative, ringing, overtoneText,
                    peaks?.Frame[note.Pitch], peaks?.Onset[note.Pitch]));
                listed.Add(note.Pitch);
            }

            // 2. Decoded notes too quiet for the segmenter.
            foreach (var group in overlapping.Where(n => !listed.Contains(n.Pitch)).GroupBy(n => n.Pitch))
            {
                double amplitude = group.Max(n => n.Amplitude);
                rows.Add(new NoteDiagnostic(start, end, name, group.Key, NoteFate.BelowMinAmplitude,
                    $"音として検出したが、強さが基準未満で区間に入らない（{amplitude:0.00} < {segmenter.MinAmplitude:0.00}）",
                    group.Min(n => n.StartSeconds), group.Max(n => n.EndSeconds),
                    group.Sum(n => Math.Min(n.EndSeconds, end) - Math.Max(n.StartSeconds, start)), group.Average(n => n.Amplitude),
                    null, null, null, false, "", peaks?.Frame[group.Key], peaks?.Onset[group.Key]));
                listed.Add(group.Key);
            }

            // 3. Pitches the model heard but that never became notes.
            if (peaks is { } p)
            {
                for (int pitch = 0; pitch < 128; pitch++)
                {
                    if (listed.Contains(pitch) || p.Frame[pitch] < MinListedPeak) continue;
                    var (fate, reason) = WhyNotDecoded(pitch, p.Frame[pitch], p.Onset[pitch], decoder);
                    rows.Add(new NoteDiagnostic(start, end, name, pitch, fate, reason,
                        null, null, null, null, null, null, null, false, "", p.Frame[pitch], p.Onset[pitch]));
                }
            }
        }
        return rows;
    }

    private static (NoteFate, string) WhyNotDecoded(int pitch, double frame, double onset, NoteDecoderOptions decoder)
    {
        double hz = 440 * Math.Pow(2, (pitch - 69) / 12.0);
        if (decoder.MinFrequencyHz is { } low && Bin(pitch) < Bin(low))
            return (NoteFate.OutOfRange, $"低い音のカット（{hz:0}Hz < {low:0}Hz）");
        if (decoder.MaxFrequencyHz is { } high && Bin(pitch) >= Bin(high))
            return (NoteFate.OutOfRange, $"高い音の上限（{hz:0}Hz ≥ {high:0}Hz）");
        if (frame < decoder.FrameThreshold)
            return (NoteFate.NotDecoded, $"AI の確率が鳴り続けの基準未満（最大 {frame:0.00} < {decoder.FrameThreshold:0.00}）");
        if (onset < decoder.OnsetThreshold && !decoder.MelodiaTrick)
            return (NoteFate.NotDecoded, $"鳴り始めの確率が基準未満（最大 {onset:0.00} < {decoder.OnsetThreshold:0.00}）");
        return (NoteFate.NotDecoded, $"確率は基準以上（鳴り続け {frame:0.00}・鳴り始め {onset:0.00}）だが音にならなかった（短すぎる・途切れる・他の音にまとめられた）");
    }

    private static int Bin(int midi) => midi;

    private static int Bin(double hz) => (int)Math.Round(12 * Math.Log2(hz / 440.0) + 69, MidpointRounding.ToEven);

    private sealed record PeakSet(double[] Frame, double[] Onset);

    /// <summary>Highest model probabilities per MIDI pitch in a real-time range; null without activations.</summary>
    private static PeakSet? Peaks(ChordAnalysis analysis, double start, double end)
    {
        if (analysis.Activations is not { FrameCount: > 0 } act) return null;
        double factor = analysis.ModelTimeFactor > 0 ? analysis.ModelTimeFactor : 1;
        int from = Math.Max(0, (int)Math.Floor(start / factor * BasicPitchConstants.FramesPerSecond) - 1);
        int to = Math.Min(act.FrameCount, (int)Math.Ceiling(end / factor * BasicPitchConstants.FramesPerSecond) + 1);
        var frame = new double[128];
        var onset = new double[128];
        int bins = BasicPitchConstants.NoteBins;
        for (int t = from; t < to; t++)
        {
            for (int b = 0; b < bins; b++)
            {
                int pitch = b + BasicPitchConstants.MidiOffset;
                frame[pitch] = Math.Max(frame[pitch], act.Frames[t * bins + b]);
                onset[pitch] = Math.Max(onset[pitch], act.Onsets[t * bins + b]);
            }
        }
        return new PeakSet(frame, onset);
    }

    /// <summary>CSV for Excel (Japanese headers; write it as UTF-8 with BOM).</summary>
    public static string ToCsv(IEnumerable<NoteDiagnostic> rows)
    {
        var inv = CultureInfo.InvariantCulture;
        string N(double? v, string format = "0.000") => v is { } x ? x.ToString(format, inv) : "";
        static string Q(string s) => s.Contains(',') || s.Contains('"') ? "\"" + s.Replace("\"", "\"\"") + "\"" : s;

        var sb = new StringBuilder();
        sb.AppendLine("区間開始,区間終了,コード,音,MIDI,結果,理由,鳴り始め,鳴り終わり,区間内で鳴った長さ(s),強さ(平均確率),重み,倍音処理後の重み,一番強い音との比,前のコードの残り,倍音,AIの確率(最大),AIの鳴り始め確率(最大)");
        foreach (var r in rows)
        {
            sb.AppendLine(string.Join(",",
                N(r.SegmentStart), N(r.SegmentEnd), Q(r.Chord), PitchClasses.MidiName(r.Pitch), r.Pitch.ToString(inv),
                FateName(r.Fate), Q(r.Reason), N(r.NoteStart), N(r.NoteEnd), N(r.SoundingSeconds), N(r.Amplitude, "0.00"),
                N(r.Weight), N(r.FilteredWeight), N(r.Relative, "0.00"), r.RingingOn ? "はい" : "", Q(r.Overtone),
                N(r.FramePeak, "0.00"), N(r.OnsetPeak, "0.00")));
        }
        return sb.ToString();
    }

    public static string FateName(NoteFate fate) => fate switch
    {
        NoteFate.Counted => "採用",
        NoteFate.Overtone => "倍音で除外",
        NoteFate.BelowPresence => "弱さの基準で除外",
        NoteFate.BelowMinAmplitude => "音量の基準で除外",
        NoteFate.NotDecoded => "音として未検出",
        NoteFate.OutOfRange => "周波数の範囲外",
        _ => fate.ToString(),
    };
}
