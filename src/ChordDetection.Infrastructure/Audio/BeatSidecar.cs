using System.Text.Json;
using ChordDetection.Core.Music;

namespace ChordDetection.Infrastructure.Audio;

/// <summary>
/// Tempo and bar 1 of a take recorded with the drums / click, kept next to the audio as "rec_xxx.beats.json"
/// (e.g. {"bpm":120,"beatsPerBar":4,"barOneSeconds":0.25}) so the beats are still known when the file is opened again.
/// barOneSeconds is the position of bar 1 in the recording, with the output latency already corrected.
/// </summary>
public static class BeatSidecar
{
    private sealed record Data(double Bpm, int BeatsPerBar, double BarOneSeconds);

    private static readonly JsonSerializerOptions Json = new() { PropertyNamingPolicy = JsonNamingPolicy.CamelCase, WriteIndented = false };

    /// <summary>"x.wav" → "x.beats.json".</summary>
    public static string PathFor(string audioPath) => Path.ChangeExtension(audioPath, ".beats.json");

    public static void Save(string audioPath, BarGrid grid)
    {
        ArgumentNullException.ThrowIfNull(grid);
        File.WriteAllText(PathFor(audioPath), JsonSerializer.Serialize(new Data(grid.Bpm, grid.BeatsPerBar, grid.OffsetSeconds), Json));
    }

    /// <summary>The grid saved with <paramref name="audioPath"/>; null when there is none or it cannot be read.</summary>
    public static BarGrid? TryLoad(string audioPath)
    {
        try
        {
            string path = PathFor(audioPath);
            if (!File.Exists(path)) return null;
            var data = JsonSerializer.Deserialize<Data>(File.ReadAllText(path), Json);
            if (data is null || data.Bpm < BarGrid.MinBpm || data.Bpm > BarGrid.MaxBpm || data.BeatsPerBar <= 0) return null;
            return new BarGrid(data.Bpm, data.BeatsPerBar, data.BarOneSeconds);
        }
        catch (Exception e) when (e is IOException or JsonException or UnauthorizedAccessException)
        {
            return null;
        }
    }
}
