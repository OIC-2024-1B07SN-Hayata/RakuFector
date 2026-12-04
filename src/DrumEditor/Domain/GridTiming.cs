namespace DrumEditor.Domain;

public static class GridTiming
{
    public const int Unit = 5;
    public static readonly int[] Divisions = [1, 2, 4, 8, 16, 32, 64, 12, 24, 48, 96];
    public static readonly string[] Labels = ["1/1", "1/2", "1/4", "1/8", "1/16", "1/32", "1/64",
        "1/8 3連", "1/16 3連", "1/32 3連", "1/64 3連"];
    public static bool Supported(int division) => Array.IndexOf(Divisions, division) >= 0;
    public static int Step(int division) => Supported(division) ? 3840 / division :
        throw new InvalidDataException("配置の刻みが不正です。");
    public static int Snap(int tick, int division) => Math.Max(0, tick) / Step(division) * Step(division);
}
public enum RollStrength { Constant, Alternating, Crescendo }
public sealed record RollOptions(Instrument Instrument, int Start, int Length, int Division,
    RollStrength Strength, int FirstVelocity, int LastVelocity);

public static class RollOperations
{
    public static Guid[] Apply(Pattern pattern, RollOptions options) =>
        ApplyCore(pattern,options,GridTiming.Step(options.Division));

    public static Guid[] ApplyCell(Pattern pattern, Note note, int parts)
    {
        if(parts is not (1 or 2 or 4 or 8 or 16))
            throw new InvalidDataException("分割数は1・2・4・8・16から選んでください。");
        int start=note.Tick/240*240;
        return ApplyCore(pattern,new(note.Instrument,start,240,16,RollStrength.Constant,
            note.Velocity,note.Velocity),240/parts);
    }

    static Guid[] ApplyCore(Pattern pattern, RollOptions options,int step)
    {
        if (!Enum.IsDefined(options.Instrument) || !GridTiming.Supported(options.Division) ||
            !Enum.IsDefined(options.Strength) || options.Start < 0 || options.Start % GridTiming.Unit != 0 ||
            options.Length <= 0 || options.Length % GridTiming.Unit != 0 ||
            (long)options.Start + options.Length > pattern.Length ||
            options.FirstVelocity is < 1 or > 127 || options.LastVelocity is < 1 or > 127)
            throw new InvalidDataException("ロールの範囲・刻み・強さを確認してください。");

        int count=(options.Length+step-1)/step, end=options.Start+options.Length;
        var kept=pattern.Notes.Where(n=>n.Instrument!=options.Instrument || n.Tick<options.Start || n.Tick>=end).ToList();
        if(kept.Count+count>InstrumentCatalog.MaxNotes)
            throw new InvalidDataException($"適用後の音符数が{InstrumentCatalog.MaxNotes:N0}音を超えます。");
        var ids=new Guid[count];
        for(int i=0;i<count;i++)
        {
            int velocity=options.Strength switch
            {
                RollStrength.Alternating => i%2==0?options.FirstVelocity:options.LastVelocity,
                RollStrength.Crescendo when count>1 => (int)Math.Round(options.FirstVelocity+
                    (options.LastVelocity-options.FirstVelocity)*i/(double)(count-1),MidpointRounding.AwayFromZero),
                _ => options.FirstVelocity
            };
            ids[i]=Guid.NewGuid();
            kept.Add(new(ids[i],options.Instrument,options.Start+i*step,velocity));
        }
        var draft=pattern.Copy();
        draft.Notes=kept;
        draft.Phrases=PhraseArrangement.Reconcile(draft);
        draft.Validate();
        pattern.Notes=kept;
        return ids;
    }
}
