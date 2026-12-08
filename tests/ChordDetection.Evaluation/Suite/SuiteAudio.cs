using ChordDetection.Core.Models;
using ChordDetection.Infrastructure.Audio;

namespace ChordDetection.Evaluation.Suite;

/// <summary>Audio of any supported format, chosen by the file's content (<see cref="AudioSniff"/>), not by its extension.</summary>
public static class SuiteAudio
{
    public static readonly string[] Extensions = [".wav", ".mp3", ".m4a", ".mp4", ".aac", ".flac", ".ogg", ".wma"];

    public static AudioData Load(string path)
    {
        var kind = AudioSniff.Detect(path);
        if (kind == AudioKind.Wav)
        {
            try { return WavFileLoader.Load(path); }
            catch (Exception e) when (e is FormatException or InvalidDataException or ArgumentException && OperatingSystem.IsWindows())
            {
                return MediaFoundationFileLoader.Load(path); // a WAV NAudio's reader refuses (e.g. unusual headers)
            }
        }
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException($"{Path.GetFileName(path)}: WAV 以外（中身は {kind}）は Windows（Media Foundation）でのみ読めます。");
        return MediaFoundationFileLoader.Load(path);
    }
}
