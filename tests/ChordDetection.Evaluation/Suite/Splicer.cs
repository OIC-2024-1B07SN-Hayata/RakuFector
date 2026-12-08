using System.Globalization;
using System.Text;
using ChordDetection.Core.Evaluation;

namespace ChordDetection.Evaluation.Suite;

/// <summary>How the spliced set is made (eval_suite.json "spliced").</summary>
public sealed record SpliceSettings
{
    public int Seed { get; init; } = 1204;
    public int SongsPerSplit { get; init; } = 20;
    public double LengthSeconds { get; init; } = 30;
    /// <summary>The chord must cover the beat and this much before and after it.</summary>
    public double MarginSeconds { get; init; } = 0.05;
    public double CrossfadeMs { get; init; } = 10;
    /// <summary>Pieces of one song come from takes whose tempo is within this ratio of the first take's.</summary>
    public double TempoTolerance { get; init; } = 0.05;
    public string[] Patterns { get; init; } = ["beat1", "beat2", "bar"];
    public string[] TunePlayers { get; init; } = ["00", "01", "02", "03"];
    public string[] TestPlayers { get; init; } = ["04", "05"];

    public string[] PlayersOf(string split) => split == "tune" ? TunePlayers : TestPlayers;

    /// <summary>"beat1" → 1 beat per chord, "beat2" → 2, "bar" → a bar (the take's beats per bar).</summary>
    public static int BeatsPerChord(string pattern, int beatsPerBar) => pattern switch
    {
        "beat1" => 1, "beat2" => 2, "bar" => beatsPerBar,
        _ => int.TryParse(pattern.TrimStart('b', 'e', 'a', 't'), out int n) && n > 0 ? n : throw new ArgumentException($"パターン {pattern} は不明です"),
    };
}

/// <summary>One annotated take that pieces may come from (audio supplied separately, by name).</summary>
public sealed record SpliceSource(string Name, string Player, double Tempo, int BeatsPerBar, IReadOnlyList<double> Beats, IReadOnlyList<RefSpan> Chords);

/// <summary>One beat of a source take that a single major / minor chord covers with margin.</summary>
public sealed record BeatPiece(string Source, string Player, double Start, double End, string Chord, string MajMin, int? Bass);

/// <summary>A planned song: its beats in order (each keeps its own length).</summary>
public sealed record SplicedSong(string Name, string Pattern, string Split, string Player, int BeatsPerBar, IReadOnlyList<BeatPiece> Pieces, int SampleRate)
{
    public int Length(BeatPiece p) => (int)Math.Round(p.End * SampleRate) - (int)Math.Round(p.Start * SampleRate);

    /// <summary>Beat start times in the song, then its end.</summary>
    public IReadOnlyList<double> BeatTimes
    {
        get
        {
            var t = new List<double> { 0 };
            long pos = 0;
            foreach (var p in Pieces) { pos += Length(p); t.Add((double)pos / SampleRate); }
            return t;
        }
    }

    public double Duration => BeatTimes[^1];

    /// <summary>The reference: consecutive beats of the same chord joined.</summary>
    public List<(double Start, double End, string Name)> Labels()
    {
        var times = BeatTimes;
        var result = new List<(double Start, double End, string Name)>();
        for (int i = 0; i < Pieces.Count; i++)
        {
            if (result.Count > 0 && result[^1].Name == Pieces[i].Chord) result[^1] = (result[^1].Start, times[i + 1], result[^1].Name);
            else result.Add((times[i], times[i + 1], Pieces[i].Chord));
        }
        return result;
    }

    public string BeatsCsv()
    {
        var sb = new StringBuilder("time_sec,position,beats_per_bar\n");
        var times = BeatTimes;
        for (int i = 0; i + 1 < times.Count; i++)
            sb.Append(times[i].ToString("0.000000", CultureInfo.InvariantCulture)).Append(',').Append(i % BeatsPerBar + 1).Append(',').Append(BeatsPerBar).Append('\n');
        return sb.ToString();
    }
}

/// <summary>
/// The spliced set: songs whose chord changes every beat, every two beats or every bar, put together from beats of
/// GuitarSet takes that one chord covers whole. One song uses one player only; the seed fixes everything.
/// </summary>
public static class Splicer
{
    /// <summary>Beats of <paramref name="source"/> that one scored chord (not N, not X) covers from <c>start − margin</c> to <c>end + margin</c>.</summary>
    public static List<BeatPiece> Pieces(SpliceSource source, double margin)
    {
        var pieces = new List<BeatPiece>();
        for (int i = 0; i + 1 < source.Beats.Count; i++)
        {
            double b0 = source.Beats[i], b1 = source.Beats[i + 1];
            if (b0 - margin < 0) continue;
            var cover = source.Chords.FirstOrDefault(c => c.Start <= b0 - margin + 1e-9 && c.End >= b1 + margin - 1e-9);
            if (cover is null || cover.Unknown || cover.MajMin is null or MajMinLabels.NoChord) continue;
            pieces.Add(new BeatPiece(source.Name, source.Player, b0, b1, SuiteLabels.AppName(cover.MajMin, cover.Bass), cover.MajMin, cover.Bass));
        }
        return pieces;
    }

    /// <summary>A deterministic mix of integers (string.GetHashCode changes between runs, so it is not used).</summary>
    public static int Mix(params int[] values)
    {
        unchecked
        {
            uint h = 2166136261;
            foreach (int v in values)
                for (int s = 0; s < 32; s += 8) { h ^= (uint)(v >> s) & 0xFF; h *= 16777619; }
            return (int)(h & 0x7FFFFFFF);
        }
    }

    private static int Stable(string text) => Mix([.. text.Select(c => (int)c)]);

    /// <summary>The songs of one pattern and split (no audio yet).</summary>
    public static List<SplicedSong> Plan(IReadOnlyList<SpliceSource> sources, SpliceSettings settings, string pattern, string split, int sampleRate)
    {
        var players = settings.PlayersOf(split);
        var piecesOf = sources.ToDictionary(s => s.Name, s => Pieces(s, settings.MarginSeconds));
        var songs = new List<SplicedSong>();
        for (int k = 0; k < settings.SongsPerSplit; k++)
        {
            var rng = new Random(Mix(settings.Seed, Stable(pattern), Stable(split), k));
            string player = players[k % players.Length];
            var mine = sources.Where(s => s.Player == player).OrderBy(s => s.Name, StringComparer.Ordinal).ToList();
            List<SpliceSource> Pool(SpliceSource anchor) =>
                [.. mine.Where(s => Math.Abs(s.Tempo / anchor.Tempo - 1) <= settings.TempoTolerance + 1e-9)];
            // Anchors whose pool has at least two chords of different major / minor label.
            var anchors = mine.Where(a => Pool(a).SelectMany(s => piecesOf[s.Name]).Select(p => p.MajMin).Distinct().Count() >= 2).ToList();
            if (anchors.Count == 0) continue;
            var anchor = anchors[rng.Next(anchors.Count)];
            var pool = Pool(anchor);
            var material = pool.SelectMany(s => piecesOf[s.Name]).GroupBy(p => p.Chord)
                .ToDictionary(g => g.Key, g => g.OrderBy(p => p.Source, StringComparer.Ordinal).ThenBy(p => p.Start).ToList());
            var names = material.Keys.Order(StringComparer.Ordinal).ToList();
            string MajMinOf(string chord) => material[chord][0].MajMin;

            // Progressions actually played: consecutive chords of the pool's references (both with pieces, different labels).
            var transitions = new Dictionary<string, Dictionary<string, int>>();
            foreach (var s in pool)
            {
                var spans = s.Chords.Where(c => !c.Unknown && c.MajMin is not null and not MajMinLabels.NoChord).OrderBy(c => c.Start)
                    .Select(c => SuiteLabels.AppName(c.MajMin!, c.Bass)).ToList();
                for (int i = 1; i < spans.Count; i++)
                {
                    if (!material.ContainsKey(spans[i - 1]) || !material.ContainsKey(spans[i]) || MajMinOf(spans[i - 1]) == MajMinOf(spans[i])) continue;
                    var next = transitions.TryGetValue(spans[i - 1], out var d) ? d : transitions[spans[i - 1]] = [];
                    next[spans[i]] = next.GetValueOrDefault(spans[i]) + 1;
                }
            }

            int perChord = SpliceSettings.BeatsPerChord(pattern, anchor.BeatsPerBar);
            var chosen = new List<BeatPiece>();
            string current = names[rng.Next(names.Count)];
            double length = 0;
            BeatPiece? previous = null;
            while (length < settings.LengthSeconds)
            {
                var list = material[current];
                for (int b = 0; b < perChord; b++)
                {
                    int idx = rng.Next(list.Count);
                    if (list[idx] == previous && list.Count > 1) idx = (idx + 1) % list.Count;
                    previous = list[idx];
                    chosen.Add(previous);
                    length += previous.End - previous.Start;
                }
                var successors = transitions.TryGetValue(current, out var succ)
                    ? succ.Where(p => MajMinOf(p.Key) != MajMinOf(current)).OrderBy(p => p.Key, StringComparer.Ordinal).ToList() : [];
                if (successors.Count > 0)
                {
                    int r = rng.Next(successors.Sum(p => p.Value));
                    current = successors.First(p => (r -= p.Value) < 0).Key;
                }
                else
                {
                    var others = names.Where(n => MajMinOf(n) != MajMinOf(current)).ToList();
                    current = others[rng.Next(others.Count)];
                }
            }
            songs.Add(new SplicedSong($"{pattern}_{split}_{k + 1:00}_p{player}", pattern, split, player, anchor.BeatsPerBar, chosen, sampleRate));
        }
        return songs;
    }

    /// <summary>
    /// The song's audio: every beat cut from its source with <paramref name="crossfadeMs"/> of equal-power crossfade centred
    /// on each join (half before, half after, so the beat times stay exact); the song fades in and out over the same length.
    /// </summary>
    public static float[] Render(SplicedSong song, Func<string, float[]> audioOf, double crossfadeMs)
    {
        int sr = song.SampleRate;
        int half = Math.Max(1, (int)Math.Round(crossfadeMs / 2 * sr / 1000));
        int total = song.Pieces.Sum(song.Length);
        var output = new float[total];
        int pos = 0;
        for (int k = 0; k < song.Pieces.Count; k++)
        {
            var p = song.Pieces[k];
            var src = audioOf(p.Source);
            int len = song.Length(p);
            int s0 = (int)Math.Round(p.Start * sr);
            int headStart = k > 0 ? pos - half : 0, headEnd = k > 0 ? pos + half : Math.Min(total, 2 * half);
            int tailStart = k + 1 < song.Pieces.Count ? pos + len - half : Math.Max(0, total - 2 * half);
            int tailEnd = k + 1 < song.Pieces.Count ? pos + len + half : total;
            for (int o = Math.Max(0, headStart); o < Math.Min(total, tailEnd); o++)
            {
                int si = s0 + (o - pos);
                if (si < 0 || si >= src.Length) continue;
                double g = 1;
                if (o < headEnd) g *= Math.Sin((o - headStart + 0.5) / (headEnd - headStart) * Math.PI / 2);
                if (o >= tailStart) g *= Math.Cos((o - tailStart + 0.5) / (tailEnd - tailStart) * Math.PI / 2);
                output[o] += (float)(src[si] * g);
            }
            pos += len;
        }
        return output;
    }

    /// <summary>16-bit PCM mono WAV.</summary>
    public static byte[] WavBytes(float[] mono, int sampleRate)
    {
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.ASCII, leaveOpen: true))
        {
            w.Write("RIFF"u8); w.Write(36 + mono.Length * 2); w.Write("WAVE"u8);
            w.Write("fmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1); w.Write(sampleRate); w.Write(sampleRate * 2); w.Write((short)2); w.Write((short)16);
            w.Write("data"u8); w.Write(mono.Length * 2);
            foreach (float v in mono) w.Write((short)Math.Round(Math.Clamp(v, -1f, 1f) * 32767));
        }
        return ms.ToArray();
    }
}
