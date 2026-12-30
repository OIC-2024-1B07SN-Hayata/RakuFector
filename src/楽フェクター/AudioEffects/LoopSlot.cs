using System.IO;
using System.Runtime.InteropServices;
using NAudio.Wave;

namespace FXForge.AudioEffects;

internal sealed class LoopSlot
{
    private const int MaxRecordingSeconds = 60;

    private enum Mode { Idle, Counting, Recording, PendingSave, Playing }

    private readonly object gate = new();
    private readonly string path;
    private Mode mode;
    private short[] samples = [];
    private int length, recordedRate, beatFrames, countFrame;
    private double position;

    public LoopSlot(string path) => this.path = path;

    public bool HasTakeInProgress
    {
        get
        {
            lock (gate)
                return mode is Mode.Counting or Mode.Recording or Mode.PendingSave;
        }
    }

    public string Status
    {
        get
        {
            lock (gate)
            {
                return mode switch
                {
                    Mode.Counting => $"カウント {1 + countFrame / beatFrames}/4",
                    Mode.Recording => "録音中",
                    Mode.PendingSave => "停止中・押して保存",
                    Mode.Playing => "再生中",
                    _ => ""
                };
            }
        }
    }

    // 画面側から呼び出す。ファイル操作中は音声処理のロックを保持しない。
    public string Press(int rate, int bpm, bool countIn, bool overwrite)
    {
        lock (gate)
        {
            if (mode is Mode.Playing or Mode.Counting)
            {
                mode = Mode.Idle;
                return "停止";
            }

            if (mode == Mode.Recording)
                mode = Mode.PendingSave;
        }

        if (HasTakeInProgress)
        {
            if (length > 0)
                Save();

            lock (gate)
            {
                mode = Mode.Idle;
                samples = [];
            }

            return length > 0 ? "保存済み" : "録音データなし";
        }

        if (overwrite || !File.Exists(path))
        {
            var buffer = new short[checked(rate * MaxRecordingSeconds)];

            lock (gate)
            {
                samples = buffer;
                length = countFrame = 0;
                recordedRate = rate;
                beatFrames = Math.Max(
                    1, (int)Math.Round(rate * 60d / Math.Max(1, bpm)));
                mode = countIn ? Mode.Counting : Mode.Recording;
            }
        }
        else
        {
            using var reader = new WaveFileReader(path);
            var format = reader.WaveFormat;

            if (format.Encoding != WaveFormatEncoding.Pcm ||
                format.Channels != 1 ||
                format.BitsPerSample != 16 ||
                format.SampleRate <= 0 ||
                reader.Length < 2 ||
                reader.Length % 2 != 0 ||
                reader.Length > (long)format.SampleRate * 360)
            {
                throw new InvalidDataException("ルーパーのWAV形式を確認してください。");
            }

            var data = new short[checked((int)(reader.Length / 2))];
            reader.ReadExactly(MemoryMarshal.AsBytes(data.AsSpan()));

            lock (gate)
            {
                samples = data;
                length = data.Length;
                recordedRate = format.SampleRate;
                position = 0;
                mode = Mode.Playing;
            }
        }

        return Status;
    }

    private void Save()
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";

        try
        {
            using (var writer = new WaveFileWriter(
                temp, new WaveFormat(recordedRate, 16, 1)))
            {
                writer.WriteSamples(samples, 0, length);
            }

            using (var file = new FileStream(
                temp, FileMode.Open, FileAccess.Write, FileShare.None))
            {
                file.Flush(true);
            }

            File.Move(temp, path, overwrite: true);
        }
        finally
        {
            File.Delete(temp);
        }
    }

    public void Process(float[] tone, float[] mix, int rate)
    {
        lock (gate)
        {
            if (mode is Mode.Idle or Mode.PendingSave)
                return;

            for (int i = 0; i < tone.Length; i++)
            {
                if (mode == Mode.Counting)
                {
                    int t = countFrame % beatFrames;

                    if (t < rate / 40)
                    {
                        mix[i] += (float)(
                            0.2 * Math.Sin(2 * Math.PI * 1200 * t / rate) *
                            Math.Exp(-200d * t / rate));
                    }

                    if (++countFrame == 4 * beatFrames)
                        mode = Mode.Recording;
                }
                else if (mode == Mode.Recording)
                {
                    samples[length++] = (short)Math.Round(
                        Math.Clamp(tone[i], -1f, 1f) * 32767);

                    if (length == samples.Length)
                    {
                        mode = Mode.PendingSave;
                        break;
                    }
                }
                else
                {
                    mix[i] += samples[(int)position] / 32768f;
                    position = (position + recordedRate / (double)rate) % length;
                }
            }
        }
    }
}