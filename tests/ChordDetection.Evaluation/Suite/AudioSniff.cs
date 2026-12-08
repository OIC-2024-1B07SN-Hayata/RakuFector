namespace ChordDetection.Evaluation.Suite;

public enum AudioKind { Unknown, Wav, Mp3, Mp4, Flac, Ogg }

/// <summary>The audio format from the first bytes of a file, not from its extension (a ".wav" may hold MP3).</summary>
public static class AudioSniff
{
    public static AudioKind Detect(ReadOnlySpan<byte> head)
    {
        if (head.Length >= 12 && head[..4].SequenceEqual("RIFF"u8) && head[8..12].SequenceEqual("WAVE"u8)) return AudioKind.Wav;
        if (head.Length >= 3 && head[..3].SequenceEqual("ID3"u8)) return AudioKind.Mp3;
        if (head.Length >= 2 && head[0] == 0xFF && (head[1] & 0xE0) == 0xE0 && (head[1] & 0x06) != 0) return AudioKind.Mp3; // MPEG audio frame sync, layer set
        if (head.Length >= 8 && head[4..8].SequenceEqual("ftyp"u8)) return AudioKind.Mp4;
        if (head.Length >= 4 && head[..4].SequenceEqual("fLaC"u8)) return AudioKind.Flac;
        if (head.Length >= 4 && head[..4].SequenceEqual("OggS"u8)) return AudioKind.Ogg;
        return AudioKind.Unknown;
    }

    public static AudioKind Detect(string path)
    {
        var head = new byte[16];
        using var f = File.OpenRead(path);
        int n = f.Read(head, 0, head.Length);
        return Detect(head.AsSpan(0, n));
    }
}
