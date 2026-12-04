namespace DrumEditor.Domain;

public static class Timing
{
    public static int EffectiveTick(Pattern p, Note n) => n.Tick + n.TimingOffsetTick;
    public static void ValidateRange(Pattern p,int start,int end)
    {
        if(p.Notes.Any(n=>n.Tick>=start&&n.Tick<end&&(EffectiveTick(p,n)<start||EffectiveTick(p,n)>=end)))throw new InvalidDataException("選択範囲の外へ発音する音符があります。微調整を確認してください。");
    }
}
public static class PolishOperations
{
    public static HashSet<Instrument> ResolveInstruments(int mode,Instrument selected,IReadOnlySet<Instrument> checkedInstruments)
    {
        return mode switch
        {
            0=>InstrumentCatalog.All.Select(d=>d.Id).ToHashSet(),
            1=>[selected],
            2=>InstrumentCatalog.All.Where(d=>checkedInstruments.Contains(d.Id)).Select(d=>d.Id).ToHashSet(),
            3=>InstrumentCatalog.All.Where(d=>!checkedInstruments.Contains(d.Id)).Select(d=>d.Id).ToHashSet(),
            _=>throw new InvalidDataException("対象楽器の指定が不正です。")
        };
    }
    public static void EditNote(Pattern p,Guid id,int bar,int beat,int subTick,int velocity,int offset)
    {
        if(bar<1||bar>p.Bars||beat<1||beat>p.BeatsPerBar||subTick is <0 or >959)throw new InvalidDataException("音符位置が範囲外です。");
        int index=p.Notes.FindIndex(n=>n.Id==id);if(index<0)throw new InvalidDataException("音符を選択してください。");
        p.Notes[index]=p.Notes[index] with{Tick=((bar-1)*p.BeatsPerBar+beat-1)*960+subTick,Velocity=velocity,TimingOffsetTick=offset};p.Validate();
    }
    public static void Target(Pattern p,IReadOnlySet<Instrument> instruments,int first,int last,bool random,int seed)
    {
        EditingOperations.ValidateBars(p,first,last);if(instruments.Count==0)throw new InvalidDataException("楽器を選択してください。");
        int start=(first-1)*p.BeatsPerBar*960,end=last*p.BeatsPerBar*960;
        p.Notes.RemoveAll(n=>instruments.Contains(n.Instrument)&&n.Tick>=start&&n.Tick<end);
        if(!random)return;
        var kept=p.Notes.Select(n=>(n.Instrument,n.Tick)).ToHashSet();var rng=new Random(seed);
        for(int tick=start;tick<end;tick+=GridTiming.Step(p.GridDivision))
        {
            bool closed=kept.Contains((Instrument.HiHat,tick)),open=kept.Contains((Instrument.OpenHH,tick));
            foreach(var d in InstrumentCatalog.All.Where(d=>instruments.Contains(d.Id)))
            {
                if(rng.NextDouble()>=d.RandomProbability||d.Id==Instrument.HiHat&&open||d.Id==Instrument.OpenHH&&closed)continue;
                p.Notes.Add(new(Guid.NewGuid(),d.Id,tick,rng.Next(80,111)));if(d.Id==Instrument.HiHat)closed=true;if(d.Id==Instrument.OpenHH)open=true;
            }
        }
    }
}
public sealed record RhythmPreset(string Id, string Name, int Bpm, Pattern Pattern, string Description = "");

public static class RhythmPresets
{
    public static RhythmPreset[] All { get; } = Create();

    static RhythmPreset[] Create()
    {
        // Steps are zero-based sixteenth notes. Step 16 is the next bar.
        const Instrument K = Instrument.Kick, S = Instrument.Snare, H = Instrument.HiHat,
            O = Instrument.OpenHH, X = Instrument.SideStick;
        return
        [
            Preset("builtin-1", "8ビート・ロック", 112, 1, "8分ハットと2・4拍のスネア。3拍裏にもキック。",
                (K,112,[0,8]), (K,92,[10]), (S,112,[4,12]), (H,86,[0,4,8,12]), (H,66,[2,6,10,14])),
            Preset("builtin-2", "16ビート・ポップ", 108, 2, "表拍を強くした16分ハット。2小節目の終わりでハットを開く。",
                (K,107,[0,6,8,16,19,24,27]), (K,88,[11,30]), (S,105,[4,12,20,28]),
                (H,87,[0,4,8,12,16,20,24,28]), (H,70,[2,6,10,14,18,22,26]),
                (H,52,[1,3,5,7,9,11,13,15,17,19,21,23,25,27,29,31]), (O,83,[30])),
            Preset("builtin-3", "ハーフタイム", 140, 1, "スネアを3拍目に置き、キックの間を広く取った重いビート。",
                (K,113,[0,6]), (K,91,[11]), (S,116,[8]),
                (H,82,[0,4,8,12]), (H,59,[2,6,10]), (O,76,[14])),
            Preset("builtin-4", "4つ打ち・ハウス", 124, 1, "全拍キック、2・4拍のクラップ、裏拍のオープンハット。",
                (K,111,[0,4,8,12]), (Instrument.Clap,104,[4,12]), (H,55,[0,4,8,12]), (O,88,[2,6,10,14])),
            Preset("builtin-5", "タムフィル", 110, 1, "スネアから高いタム、低いタムへ下がる1小節のフィル。",
                (S,109,[0,2]), (S,72,[1,3]), (Instrument.HighTom,101,[4,6]),
                (Instrument.HighMiddleTom,94,[5,7]), (Instrument.LowMiddleTom,105,[8,10]),
                (Instrument.LowTom,94,[9,11]), (Instrument.FloorTom,109,[12,14]),
                (Instrument.FloorTom,86,[13,15]), (K,106,[0,8,14])),
            Preset("builtin-6", "パンク", 184, 1, "速い8分ハットと、16分で続けて踏むキック。",
                (K,114,[0,6,8,14]), (K,98,[7,15]), (S,117,[4,12]),
                (H,92,[0,4,8,12]), (H,76,[2,6,10,14])),
            Preset("builtin-7", "ディスコ", 118, 2, "生ドラムの4つ打ちと裏拍のハット。2小節目の末尾に短いスネア。",
                (K,106,[0,4,8,12,16,20,24,28]), (S,109,[4,12,20,28]), (S,55,[31]),
                (H,66,[0,4,8,12,16,20,24,28]), (O,87,[2,6,10,14,18,22,26,30])),
            Preset("builtin-8", "ファンク", 102, 2, "シンコペーションしたキックと小さなゴーストノート。",
                (K,112,[0,7,10,16,22,26]), (K,90,[3,14,30]), (S,110,[4,12,20,28]),
                (S,46,[2,6,11,15,18,23,27,31]), (H,85,[0,4,8,12,16,20,24,28]),
                (H,66,[2,6,10,14,18,22,26]), (H,51,[1,5,9,13,17,21,25,29]), (O,76,[30])),
            Preset("builtin-9", "レゲエ・ワンドロップ", 78, 1, "1拍目のキックを空け、3拍目にキックとクロススティック。",
                (K,105,[8]), (X,97,[8]), (H,58,[0,4,8,12]), (H,83,[2,6,10]), (O,72,[14])),
            Preset("builtin-10", "ヒップホップ・ブーンバップ", 91, 2, "強いバックビートと、前後の小節で変化するキック。",
                (K,114,[0,6,11,16,19,24,27]), (S,116,[4,12,20,28]), (S,51,[15,26]),
                (H,78,[0,4,8,12,16,20,24,28]), (H,60,[2,6,10,14,18,22,26,30]),
                (H,48,[15,31])),
            Preset("builtin-11", "ラテン・ポップ", 108, 2, "クロススティックと2小節のクラーベに、シェイカーを重ねる。",
                (K,99,[0,8,16,24]), (K,78,[6,14,22,30]),
                (X,89,[4,12,20,28]), (Instrument.Perc,94,[0,6,12,20,24]),
                (Instrument.Shaker,78,[0,4,8,12,16,20,24,28]),
                (Instrument.Shaker,60,[2,6,10,14,18,22,26,30]))
        ];
    }

    static RhythmPreset Preset(string id, string name, int bpm, int bars, string description,
        params (Instrument Instrument, int Velocity, int[] Steps)[] tracks)
    {
        var pattern = new Pattern { Bars = bars, Bpm = bpm, Name = name };
        foreach(var track in tracks)
            foreach(int step in track.Steps)
                pattern.Notes.Add(new(Guid.NewGuid(), track.Instrument, step * 240, track.Velocity));
        pattern.Validate();
        return new(id, name, bpm, pattern, description);
    }

    public static void Apply(Pattern p, RhythmPreset preset, int? first, int? last, bool tempo)
    {
        var source = preset.Pattern;
        source.Validate();
        int firstBar = first ?? 1;
        int lastBar = last ?? p.Bars;
        EditingOperations.ValidateBars(p, firstBar, lastBar);

        int barTicks = p.BeatsPerBar * p.Ppq;
        int start = (firstBar - 1) * barTicks;
        int end = lastBar * barTicks;
        int sourceBarTicks = source.BeatsPerBar * source.Ppq;
        var notes = p.Notes.Where(note => note.Tick < start || note.Tick >= end).ToList();
        for(int bar = firstBar; bar <= lastBar; bar++)
        {
            int sourceStart = (bar - firstBar) % source.Bars * sourceBarTicks;
            int targetStart = (bar - 1) * barTicks;
            for(int offset = 0; offset < barTicks; offset += sourceBarTicks)
            {
                int span = Math.Min(sourceBarTicks, barTicks - offset);
                foreach(var note in source.Notes)
                {
                    int tick = note.Tick - sourceStart;
                    if(tick >= 0 && tick < span && tick + note.TimingOffsetTick >= 0 &&
                       tick + note.TimingOffsetTick < span)
                        notes.Add(note with { Id = Guid.NewGuid(), Tick = targetStart + offset + tick });
                }
            }
        }

        p.Notes = notes.OrderBy(note => note.Tick).ThenBy(note => note.Instrument).ToList();
        if(tempo) p.Bpm = preset.Bpm;
    }
}
