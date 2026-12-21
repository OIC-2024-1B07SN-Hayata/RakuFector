using ChordDetection.Core.Music;

namespace ChordDetection.Core.Beats;

/// <summary>Beat positions of a take.</summary>
/// <param name="Beats">Beat times (s), increasing, all ≥ 0.</param>
/// <param name="Bpm">Tempo.</param>
/// <param name="BeatsPerBar">Beats per bar.</param>
/// <param name="DownbeatIndex">Index in <see cref="Beats"/> of a bar's first beat (bars start every BeatsPerBar beats from it).</param>
/// <param name="Estimated">True when the beats were estimated from the sound (no tempo was recorded with the take).</param>
public sealed record BeatTimeline(IReadOnlyList<double> Beats, double Bpm, int BeatsPerBar, int DownbeatIndex, bool Estimated)
{
    public double BeatSeconds => 60.0 / Bpm;

    /// <summary>Every time multiplied by <paramref name="factor"/> (the tempo divided by it).</summary>
    public BeatTimeline ScaleTime(double factor) =>
        this with { Beats = [.. Beats.Select(b => b * factor)], Bpm = Bpm / factor };

    /// <summary>
    /// A bar grid for the timeline display (bar lines), from the first downbeat. For estimated beats the tempo and bar 1 come
    /// from a straight line fitted to the beats (<see cref="FitLine"/>): the tempo estimate (<see cref="Bpm"/>, from the
    /// autocorrelation) and the placed beats can differ by a few BPM, and lines drawn at that tempo then drifted from the beats
    /// and the chords by half a beat or more over a song. Known beats (recorded grid, annotations) keep their own tempo.
    /// </summary>
    public BarGrid? ToBarGrid()
    {
        if (Beats.Count == 0) return null;
        int downbeatIndex = Math.Clamp(DownbeatIndex, 0, Beats.Count - 1);
        double bpm = Bpm, downbeat = Beats[downbeatIndex];
        if (Estimated && FitLine(Beats, 60.0 / Bpm) is { } fit)
        {
            bpm = 60.0 / fit.BeatSeconds;
            downbeat = fit.TimeOf(fit.Numbers[downbeatIndex]);
        }
        if (!double.IsFinite(bpm) || bpm < BarGrid.MinBpm || bpm > BarGrid.MaxBpm) return null;
        return new BarGrid(bpm, BeatsPerBar, downbeat);
    }

    /// <summary>A straight line through beat times: beat number n is at <see cref="Start"/> + n · <see cref="BeatSeconds"/>.</summary>
    /// <param name="Numbers">The beat number given to each beat (a gap of about two beats skips a number).</param>
    public sealed record LineFit(double Start, double BeatSeconds, IReadOnlyList<int> Numbers)
    {
        public double TimeOf(int number) => Start + number * BeatSeconds;
    }

    /// <summary>
    /// Least-squares line through <paramref name="beats"/>, numbering them by their spacing in units of
    /// <paramref name="beatSeconds"/> (so a missed beat does not bend the line); null with fewer than 4 beats.
    /// </summary>
    public static LineFit? FitLine(IReadOnlyList<double> beats, double beatSeconds)
    {
        ArgumentNullException.ThrowIfNull(beats);
        if (beats.Count < 4 || !(beatSeconds > 0)) return null;
        var numbers = new int[beats.Count];
        for (int k = 1; k < beats.Count; k++)
            numbers[k] = numbers[k - 1] + Math.Max(1, (int)Math.Round((beats[k] - beats[k - 1]) / beatSeconds));
        double mn = numbers.Average(), mt = beats.Average(), sxy = 0, sxx = 0;
        for (int k = 0; k < beats.Count; k++) { sxy += (numbers[k] - mn) * (beats[k] - mt); sxx += (numbers[k] - mn) * (numbers[k] - mn); }
        if (sxx <= 0) return null;
        double step = sxy / sxx;
        return step > 0 ? new LineFit(mt - step * mn, step, numbers) : null;
    }

    /// <summary>
    /// Beats from a known grid (recorded with the drums / click): every beat from 0 s to <paramref name="durationSeconds"/>,
    /// including those before bar 1.
    /// </summary>
    public static BeatTimeline FromBarGrid(BarGrid grid, double durationSeconds)
    {
        ArgumentNullException.ThrowIfNull(grid);
        double beat = grid.BeatSeconds;
        int first = (int)Math.Ceiling(-grid.OffsetSeconds / beat - 1e-9); // first beat index at or after 0 s
        var beats = new List<double>();
        for (int k = first; grid.OffsetSeconds + k * beat < durationSeconds; k++) beats.Add(grid.OffsetSeconds + k * beat);
        int downbeat = ((-first) % grid.BeatsPerBar + grid.BeatsPerBar) % grid.BeatsPerBar; // beat k = 0 is bar 1's first beat
        return new BeatTimeline(beats, grid.Bpm, grid.BeatsPerBar, downbeat, Estimated: false);
    }

    /// <summary>
    /// Beats known as times (e.g. annotated beats): the tempo is the median spacing. Times below 0 are dropped.
    /// </summary>
    /// <param name="downbeatIndex">Index in <paramref name="beats"/> of a bar's first beat (0 when unknown).</param>
    public static BeatTimeline FromBeatTimes(IReadOnlyList<double> beats, int beatsPerBar = 4, int downbeatIndex = 0)
    {
        ArgumentNullException.ThrowIfNull(beats);
        if (beatsPerBar < 1) throw new ArgumentOutOfRangeException(nameof(beatsPerBar));
        int dropped = beats.TakeWhile(b => b < 0).Count();
        var kept = beats.Where(b => b >= 0).Order().ToList();
        var gaps = kept.Zip(kept.Skip(1), (a, b) => b - a).Where(g => g > 1e-6).Order().ToList();
        double bpm = gaps.Count > 0 ? 60.0 / gaps[gaps.Count / 2] : 120;
        int downbeat = (((downbeatIndex - dropped) % beatsPerBar) + beatsPerBar) % beatsPerBar;
        return new BeatTimeline(kept, bpm, beatsPerBar, downbeat, Estimated: false);
    }

    /// <summary>
    /// The time units judged as one chord each, covering 0 s to <paramref name="durationSeconds"/>:
    /// the part before the first beat, then beats (or half beats, or bars from the downbeat).
    /// </summary>
    public List<(double Start, double End)> Units(BeatUnit unit, double durationSeconds)
    {
        var units = new List<(double, double)>();
        if (Beats.Count == 0)
        {
            if (durationSeconds > 0) units.Add((0, durationSeconds));
            return units;
        }
        // Boundaries: 0, the beats, and the end (the last beat lasts one beat at most).
        var bounds = new List<double>();
        if (Beats[0] > 1e-6) bounds.Add(0);
        bounds.AddRange(Beats);
        double end = Math.Min(durationSeconds, Beats[^1] + BeatSeconds);
        if (end > bounds[^1] + 1e-6) bounds.Add(end);
        if (durationSeconds > bounds[^1] + 1e-6) bounds.Add(durationSeconds);
        int firstBeat = Beats[0] > 1e-6 ? 1 : 0; // index of Beats[0] in bounds

        switch (unit)
        {
            case BeatUnit.HalfBeat:
                for (int i = 0; i + 1 < bounds.Count; i++)
                {
                    double a = bounds[i], b = bounds[i + 1];
                    bool isBeat = i >= firstBeat && i - firstBeat < Beats.Count && b - a <= BeatSeconds * 1.5;
                    if (isBeat) { units.Add((a, (a + b) / 2)); units.Add(((a + b) / 2, b)); }
                    else units.Add((a, b));
                }
                break;
            case BeatUnit.Bar:
                double start = bounds[0];
                for (int i = 1; i < bounds.Count; i++)
                {
                    int beatIndex = i - firstBeat; // bounds[i] is Beats[beatIndex] when in range
                    bool barLine = beatIndex >= 0 && beatIndex < Beats.Count &&
                                   ((beatIndex - DownbeatIndex) % BeatsPerBar + BeatsPerBar) % BeatsPerBar == 0;
                    if (barLine || i == bounds.Count - 1)
                    {
                        if (bounds[i] > start + 1e-6) units.Add((start, bounds[i]));
                        start = bounds[i];
                    }
                }
                break;
            default:
                for (int i = 0; i + 1 < bounds.Count; i++) units.Add((bounds[i], bounds[i + 1]));
                break;
        }
        return units;
    }
}

/// <summary>
/// Beat tracking from the onset strength (the method of librosa.beat.beat_track, Ellis 2007): the tempo is the
/// autocorrelation peak weighted by a log-normal prior around <see cref="BeatChordOptions.TempoCenterBpm"/>; the beats
/// are then placed by dynamic programming, rewarding strong onsets and penalising spacing away from the tempo.
/// Cost: O(frames × lags) for the tempo and O(frames × period) for the beats.
/// </summary>
public static class BeatTracker
{
    public static BeatTimeline Track(OnsetEnvelope onsets, double durationSeconds, BeatChordOptions options)
    {
        ArgumentNullException.ThrowIfNull(onsets);
        var env = onsets.Strength;
        double fps = onsets.FramesPerSecond;
        int n = env.Length;
        if (n < 8 || env.All(v => v <= 0))
            return new BeatTimeline([], options.TempoCenterBpm, options.DefaultBeatsPerBar, 0, Estimated: true);

        // Normalise (zero mean, unit deviation) as librosa does.
        double mean = env.Average(), sd = Math.Sqrt(env.Select(v => (v - mean) * (v - mean)).Average());
        var x = env.Select(v => sd > 0 ? (v - mean) / sd : 0).ToArray();

        double bpm = EstimateTempo(x, fps, options);
        double period = 60 * fps / bpm;

        // Local score: onset strength smoothed with a Gaussian of period / 32.
        double sigma = Math.Max(1, period / 32);
        int radius = (int)Math.Ceiling(3 * sigma);
        var local = new double[n];
        for (int i = 0; i < n; i++)
        {
            double sum = 0;
            for (int k = -radius; k <= radius; k++)
                if (i + k >= 0 && i + k < n) sum += x[i + k] * Math.Exp(-0.5 * k * k / (sigma * sigma));
            local[i] = sum;
        }

        var score = new double[n];
        var back = new int[n];
        int minGap = (int)Math.Round(period / 2), maxGap = (int)Math.Round(period * 2);
        for (int i = 0; i < n; i++)
        {
            double best = double.NegativeInfinity;
            int arg = -1;
            for (int j = i - maxGap; j <= i - minGap; j++)
            {
                if (j < 0) continue;
                double gap = Math.Log((i - j) / period);
                double v = score[j] - options.Tightness * gap * gap;
                if (v > best) { best = v; arg = j; }
            }
            score[i] = local[i] + (arg >= 0 && best > 0 ? best : 0);
            back[i] = arg >= 0 && best > 0 ? arg : -1;
        }

        // Last beat: the best score within the last period; then follow the links back.
        int last = n - 1;
        double top = double.NegativeInfinity;
        for (int i = Math.Max(0, n - (int)Math.Ceiling(period)); i < n; i++)
            if (score[i] > top) { top = score[i]; last = i; }
        var frames = new List<int>();
        for (int i = last; i >= 0; i = back[i]) frames.Add(i);
        frames.Reverse();

        // Drop weak beats at the edges (silence before / after playing), like librosa's trimming.
        double rms = Math.Sqrt(frames.Select(f => local[f] * local[f]).Average());
        int from = 0, to = frames.Count - 1;
        while (from < to && local[frames[from]] < 0.5 * rms) from++;
        while (to > from && local[frames[to]] < 0.5 * rms) to--;
        var beats = frames.Skip(from).Take(to - from + 1).Select(f => onsets.Times[f]).Where(t => t >= 0 && t < durationSeconds).ToList();
        return new BeatTimeline(beats, bpm, options.DefaultBeatsPerBar, 0, Estimated: true);
    }

    /// <summary>Tempo (BPM) with the highest prior-weighted autocorrelation of the onset strength.</summary>
    public static double EstimateTempo(double[] x, double fps, BeatChordOptions options)
    {
        int n = x.Length;
        double best = double.NegativeInfinity, bestBpm = options.TempoCenterBpm;
        int minLag = Math.Max(1, (int)Math.Floor(60 * fps / options.MaxBpm));
        int maxLag = Math.Min(n - 1, (int)Math.Ceiling(60 * fps / options.MinBpm));
        for (int lag = minLag; lag <= maxLag; lag++)
        {
            double ac = 0;
            for (int i = 0; i + lag < n; i++) ac += x[i] * x[i + lag];
            ac /= n - lag;
            double bpm = 60 * fps / lag;
            double octaves = Math.Log2(bpm / options.TempoCenterBpm) / options.TempoSpreadOctaves;
            double weighted = ac * Math.Exp(-0.5 * octaves * octaves);
            if (weighted > best) { best = weighted; bestBpm = bpm; }
        }
        // Refine between lags with a parabola through the neighbours for a tempo finer than one frame.
        double lagBest = 60 * fps / bestBpm;
        int l0 = (int)Math.Round(lagBest);
        if (l0 > minLag && l0 < maxLag)
        {
            double A(int lag) { double s = 0; for (int i = 0; i + lag < n; i++) s += x[i] * x[i + lag]; return s / (n - lag); }
            double y0 = A(l0 - 1), y1 = A(l0), y2 = A(l0 + 1);
            double denom = y0 - 2 * y1 + y2;
            if (Math.Abs(denom) > 1e-12)
            {
                double shift = Math.Clamp(0.5 * (y0 - y2) / denom, -0.5, 0.5);
                bestBpm = 60 * fps / (l0 + shift);
            }
        }
        return bestBpm;
    }
}
