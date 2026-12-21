using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ChordDetection.App.Services;

/// <summary>
/// Per-song overrides for Sensitivity and ChangeSpeed, stored separately from <see cref="ChordPageSettings"/>.
/// A song is identified by its file path (primary) and content hash (fallback when the file is moved or renamed).
/// </summary>
public sealed class SongSettingsStore
{
    /// <summary>One song's overrides.</summary>
    public sealed record Entry
    {
        public string Path { get; set; } = "";
        public string Hash { get; set; } = "";
        public string? Sensitivity { get; init; }
        public string? ChangeSpeed { get; init; }
    }

    private sealed record StoreFile
    {
        public List<Entry> Songs { get; init; } = [];
    }

    private List<Entry> _songs = [];
    private readonly string _filePath;

    /// <param name="directory">Folder of chord-song-overrides.json; null = the app's folder (the same as chord-page.json). Checks pass a temporary one.</param>
    public SongSettingsStore(string? directory = null) =>
        _filePath = System.IO.Path.Combine(directory ?? ChordPageSettings.DefaultDirectory, "chord-song-overrides.json");

    /// <summary>
    /// 検出の感度 and 切り替えの速さ to use for a song: its own when saved (<paramref name="song"/>), otherwise the common ones of
    /// chord-page.json (<paramref name="common"/>), otherwise the defaults. Also used when the overrides file could not be read.
    /// </summary>
    public static (string Sensitivity, string ChangeSpeed) Resolve(Entry? song, ChordPageSettings? common) =>
        (song?.Sensitivity ?? common?.Sensitivity ?? "Normal", song?.ChangeSpeed ?? common?.ChangeSpeed ?? "Normal");

    /// <summary>SHA-256 hex digest of the entire file; empty string on error.</summary>
    public static string ComputeHash(string path)
    {
        try
        {
            using var stream = File.OpenRead(path);
            var hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return "";
        }
    }

    /// <summary>
    /// Finds the per-song settings for a file.
    /// 1. Match by path → if the hash differs (re-recorded), update the stored hash.
    /// 2. If no path match, match by hash (the file was moved or renamed) → update the stored path.
    /// Returns null when no match is found.
    /// </summary>
    public Entry? Lookup(string path, string hash)
    {
        // 1. Try path match.
        int i = IndexOfPath(path);
        if (i >= 0)
        {
            var byPath = _songs[i];
            if (!string.Equals(byPath.Hash, hash, StringComparison.Ordinal) && hash.Length > 0)
            {
                // Same name but different content (re-recorded): keep settings, update hash.
                byPath.Hash = hash;
                SaveFile();
            }
            return byPath;
        }

        // 2. Try hash match (file moved or renamed).
        if (hash.Length == 0) return null;
        var byHash = _songs.FirstOrDefault(s => string.Equals(s.Hash, hash, StringComparison.Ordinal));
        if (byHash is not null)
        {
            byHash.Path = path;
            SaveFile();
            return byHash;
        }

        return null;
    }

    private (string Path, string Hash)? _open;

    /// <summary>True while a song is open: changes of 検出の感度 and 切り替えの速さ are then that song's (<see cref="SaveForOpenSong"/>).</summary>
    public bool HasOpenSong => _open is not null;

    /// <summary>Opens a song (a file opened, or a take after its recording stopped); returns its saved settings, or null.</summary>
    public Entry? Open(string path, string hash)
    {
        var entry = Lookup(path, hash);
        _open = (path, hash);
        return entry;
    }

    /// <summary>No song is open any more (a recording started, the page was cleared): changes then go to the common settings.</summary>
    public void Close() => _open = null;

    /// <summary>Saves the settings for the open song; nothing when no song is open.</summary>
    public void SaveForOpenSong(string? sensitivity, string? changeSpeed)
    {
        if (_open is { } song) Save(song.Path, song.Hash, sensitivity, changeSpeed);
    }

    /// <summary>Saves (or updates) the per-song settings for a file.</summary>
    public void Save(string path, string hash, string? sensitivity, string? changeSpeed)
    {
        int index = IndexOfPath(path);
        if (index >= 0)
        {
            // Update in place: replace the entry keeping its position; nothing to write when nothing changes.
            var existing = _songs[index];
            var updated = existing with { Hash = hash.Length > 0 ? hash : existing.Hash, Sensitivity = sensitivity, ChangeSpeed = changeSpeed };
            if (updated == existing) return;
            _songs[index] = updated;
        }
        else
        {
            _songs.Add(new Entry { Path = path, Hash = hash, Sensitivity = sensitivity, ChangeSpeed = changeSpeed });
        }
        SaveFile();
    }

    private int IndexOfPath(string path) => _songs.FindIndex(s => string.Equals(s.Path, path, StringComparison.OrdinalIgnoreCase));

    public void Load()
    {
        try
        {
            if (!File.Exists(_filePath) || new FileInfo(_filePath).Length > 1_048_576) { _songs = []; return; }
            var store = JsonSerializer.Deserialize<StoreFile>(File.ReadAllText(_filePath));
            _songs = [.. (store?.Songs ?? []).Where(s => s is not null)]; // `[null]` reads without an error
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _songs = [];
        }
    }

    private static readonly JsonSerializerOptions WriteOptions = new() { WriteIndented = true, DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

    private void SaveFile() =>
        ChordPageSettings.WriteAtomically(_filePath, JsonSerializer.Serialize(new StoreFile { Songs = _songs }, WriteOptions));
}
