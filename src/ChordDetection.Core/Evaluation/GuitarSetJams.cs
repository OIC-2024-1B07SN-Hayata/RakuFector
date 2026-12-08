using System.Globalization;
using System.Text;
using System.Text.Json;

namespace ChordDetection.Core.Evaluation;

/// <summary>A reference chord span reduced to major / minor: "C", "Am", "N", or null = not scored (dim, aug, sus, …).</summary>
public sealed record MajMinSpan(double StartSeconds, double EndSeconds, string? Label, string Original);

/// <summary>An annotated beat: its time and its position in the bar (1 = downbeat).</summary>
public sealed record AnnotatedBeat(double Seconds, int Position, int BeatsPerBar);

/// <summary>A played note from the per-string transcription (note_midi): MIDI rounded, string 0 = low E.</summary>
public sealed record PlayedNote(double StartSeconds, double EndSeconds, int Midi, int String);

/// <summary>What one GuitarSet JAMS file gives for the evaluation.</summary>
public sealed record GuitarSetTrack(string Name, IReadOnlyList<MajMinSpan> Chords, double? Bpm, IReadOnlyList<AnnotatedBeat> Beats,
    string ChordSource)
{
    /// <summary>Notes of all six strings (note_midi), by start time; empty when the file has none.</summary>
    public IReadOnlyList<PlayedNote> Notes { get; init; } = [];

    /// <summary>Index of the first downbeat in <see cref="Beats"/> (0 when none is marked).</summary>
    public int DownbeatIndex => Math.Max(0, Beats.ToList().FindIndex(b => b.Position == 1));

    public int BeatsPerBar => Beats.Count > 0 ? Math.Max(1, Beats[0].BeatsPerBar) : 4;

    /// <summary>Reference labels as "start_sec,end_sec,chord" (X = not scored).</summary>
    public string LabelsCsv()
    {
        var sb = new StringBuilder("start_sec,end_sec,chord\n");
        foreach (var c in Chords)
            sb.Append(F(c.StartSeconds)).Append(',').Append(F(c.EndSeconds)).Append(',').Append(c.Label ?? MajMinLabels.Other).Append('\n');
        return sb.ToString();
    }

    /// <summary>Annotated beats as "time_sec,position,beats_per_bar".</summary>
    public string BeatsCsv()
    {
        var sb = new StringBuilder("time_sec,position,beats_per_bar\n");
        foreach (var b in Beats)
            sb.Append(F(b.Seconds)).Append(',').Append(b.Position.ToString(CultureInfo.InvariantCulture)).Append(',')
              .Append(b.BeatsPerBar.ToString(CultureInfo.InvariantCulture)).Append('\n');
        return sb.ToString();
    }

    private static string F(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
}

/// <summary>
/// Reads GuitarSet annotation files (JAMS = JSON) with System.Text.Json only (no jams package).
/// Of the two "chord" annotations the one whose annotation_metadata.data_source contains "Semi-automatic" (what was actually
/// played) is the reference; without one, the second chord annotation is used.
/// </summary>
public static class GuitarSetJams
{
    /// <summary>Only the accompaniment takes ("_comp"); the solos ("_solo") are left out.</summary>
    public static bool IsComp(string path) =>
        Path.GetFileNameWithoutExtension(path).EndsWith("_comp", StringComparison.OrdinalIgnoreCase);

    /// <summary>Player id: the first two characters of the file name ("00" … "05").</summary>
    public static string Player(string path) => Path.GetFileName(path)[..2];

    public static GuitarSetTrack Load(string path) => Parse(Path.GetFileNameWithoutExtension(path), File.ReadAllText(path));

    public static GuitarSetTrack Parse(string name, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var annotations = doc.RootElement.GetProperty("annotations").EnumerateArray().ToList();
        string Namespace(JsonElement a) => a.TryGetProperty("namespace", out var ns) ? ns.GetString() ?? "" : "";

        var chordAnnotations = annotations.Where(a => Namespace(a) == "chord").ToList();
        if (chordAnnotations.Count == 0) throw new InvalidDataException($"{name}: no chord annotation");
        var chosen = chordAnnotations.FirstOrDefault(a => DataSource(a).Contains("Semi-automatic", StringComparison.OrdinalIgnoreCase));
        string source;
        if (chosen.ValueKind != JsonValueKind.Undefined) source = DataSource(chosen);
        else
        {
            chosen = chordAnnotations[Math.Min(1, chordAnnotations.Count - 1)];
            source = $"(2つ目) {DataSource(chosen)}";
        }

        var chords = Observations(chosen)
            .Select(o => new MajMinSpan(o.Time, o.Time + o.Duration, MajMinLabels.FromHarte(o.Value.GetString() ?? ""), o.Value.GetString() ?? ""))
            .OrderBy(c => c.StartSeconds)
            .ToList();

        double? bpm = null;
        var tempo = annotations.FirstOrDefault(a => Namespace(a) == "tempo");
        if (tempo.ValueKind != JsonValueKind.Undefined)
            bpm = Observations(tempo).Select(o => o.Value.ValueKind == JsonValueKind.Number ? o.Value.GetDouble() : (double?)null).FirstOrDefault(v => v is not null);

        var beats = new List<AnnotatedBeat>();
        var beatAnnotation = annotations.FirstOrDefault(a => Namespace(a) == "beat_position");
        if (beatAnnotation.ValueKind != JsonValueKind.Undefined)
            foreach (var o in Observations(beatAnnotation))
            {
                int position = 0, perBar = 4;
                if (o.Value.ValueKind == JsonValueKind.Object)
                {
                    if (o.Value.TryGetProperty("position", out var p) && p.ValueKind == JsonValueKind.Number) position = (int)Math.Round(p.GetDouble());
                    if (o.Value.TryGetProperty("num_beats", out var nb) && nb.ValueKind == JsonValueKind.Number) perBar = (int)Math.Round(nb.GetDouble());
                }
                beats.Add(new AnnotatedBeat(o.Time, position, perBar));
            }
        beats.Sort((a, b) => a.Seconds.CompareTo(b.Seconds));

        // note_midi: one annotation per string, data_source "0" (low E) … "5"; values are fractional MIDI (pitch bends).
        var notes = new List<PlayedNote>();
        int stringIndex = 0;
        foreach (var a in annotations.Where(a => Namespace(a) == "note_midi"))
        {
            int s = int.TryParse(DataSource(a), out int parsed) ? parsed : stringIndex;
            foreach (var o in Observations(a))
                if (o.Value.ValueKind == JsonValueKind.Number && o.Duration > 0)
                    notes.Add(new PlayedNote(o.Time, o.Time + o.Duration, (int)Math.Round(o.Value.GetDouble()), s));
            stringIndex++;
        }
        notes.Sort((a, b) => a.StartSeconds.CompareTo(b.StartSeconds));
        return new GuitarSetTrack(name, chords, bpm, beats, source) { Notes = notes };
    }

    private static string DataSource(JsonElement annotation) =>
        annotation.TryGetProperty("annotation_metadata", out var m) && m.TryGetProperty("data_source", out var ds) && ds.ValueKind == JsonValueKind.String
            ? ds.GetString() ?? "" : "";

    private readonly record struct Observation(double Time, double Duration, JsonElement Value);

    /// <summary>The observations of an annotation: a list of {time, duration, value} or, in older files, parallel lists.</summary>
    private static List<Observation> Observations(JsonElement annotation)
    {
        var list = new List<Observation>();
        if (!annotation.TryGetProperty("data", out var data)) return list;
        if (data.ValueKind == JsonValueKind.Array)
        {
            foreach (var o in data.EnumerateArray())
                list.Add(new Observation(o.GetProperty("time").GetDouble(),
                    o.TryGetProperty("duration", out var d) && d.ValueKind == JsonValueKind.Number ? d.GetDouble() : 0,
                    o.TryGetProperty("value", out var v) ? v.Clone() : default));
        }
        else if (data.ValueKind == JsonValueKind.Object)
        {
            var times = data.GetProperty("time").EnumerateArray().Select(t => t.GetDouble()).ToList();
            var durations = data.TryGetProperty("duration", out var ds) ? ds.EnumerateArray().Select(t => t.GetDouble()).ToList() : [];
            var values = data.TryGetProperty("value", out var vs) ? vs.EnumerateArray().Select(v => v.Clone()).ToList() : [];
            for (int i = 0; i < times.Count; i++)
                list.Add(new Observation(times[i], i < durations.Count ? durations[i] : 0, i < values.Count ? values[i] : default));
        }
        return list;
    }
}
