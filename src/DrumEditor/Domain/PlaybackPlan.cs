namespace DrumEditor.Domain;

public sealed record PlaybackSegment(int Start, int End, int Offset, int Repetition, int Repeats, string Name)
{
    public int Length => End-Start;
}

public sealed class PlaybackPlan
{
    public PlaybackSegment[] Segments { get; }
    public int Length { get; }
    public PlaybackPlan(Pattern pattern, int first, int last)
    {
        var segments=new List<PlaybackSegment>();
        int offset=0;
        void Add(int start,int end,int repetition,int repeats,string name)
        {
            if(end<=start)return;
            Timing.ValidateRange(pattern,start,end);
            segments.Add(new(start,end,offset,repetition,repeats,name));
            offset=checked(offset+end-start);
        }
        int cursor=first;
        foreach(var phrase in pattern.Phrases.OrderBy(p=>p.StartBar))
        {
            if(phrase.Meter!=pattern.BeatsPerBar)continue;
            int start=Math.Max(first,(phrase.StartBar-1)*pattern.BeatsPerBar*960);
            int end=Math.Min(last,(phrase.StartBar-1+phrase.Bars)*pattern.BeatsPerBar*960);
            if(end<=start)continue;
            if(start<cursor)throw new InvalidDataException("フレーズ範囲が重複しています。");
            Add(cursor,start,1,1,"");
            for(int repeat=1;repeat<=phrase.Repeats;repeat++)Add(start,end,repeat,phrase.Repeats,phrase.Name);
            cursor=end;
        }
        Add(cursor,last,1,1,"");
        Segments=segments.ToArray();
        Length=offset;
    }
    public IEnumerable<Note> Notes(Pattern pattern)
    {
        foreach(var segment in Segments)
            foreach(var note in pattern.Notes.Where(n=>n.Tick>=segment.Start&&n.Tick<segment.End))
                yield return note with { Tick=segment.Offset+Timing.EffectiveTick(pattern,note)-segment.Start, TimingOffsetTick=0 };
    }
}
