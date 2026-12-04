namespace DrumEditor.Domain;

public sealed class Phrase
{
    public string Name { get; set; } = "フレーズ";
    public int StartBar { get; set; } = 1;
    public int Bars { get; set; } = 1;
    public int Meter { get; set; } = 4;
    public int Repeats { get; set; } = 1;
    public List<Note> Notes { get; set; } = [];
    public Phrase Copy() => new() { Name = Name, StartBar = StartBar, Bars = Bars, Meter = Meter, Repeats = Repeats, Notes = [..Notes] };
}

public static class PhraseArrangement
{
    public static bool Same(List<Phrase> first, List<Phrase> second) =>
        first.Count == second.Count && first.Zip(second).All(pair =>
            pair.First.StartBar == pair.Second.StartBar && pair.First.Name == pair.Second.Name && pair.First.Bars == pair.Second.Bars &&
            pair.First.Meter == pair.Second.Meter && pair.First.Repeats == pair.Second.Repeats &&
            pair.First.Notes.SequenceEqual(pair.Second.Notes));

    public static void Validate(List<Phrase> phrases)
    {
        if (phrases == null || phrases.Count > 250 || phrases.Any(p => p == null))
            throw new InvalidDataException("フレーズ一覧が不正です。");
        long total = 0;
        foreach (var phrase in phrases)
        {
            if (string.IsNullOrWhiteSpace(phrase.Name) || phrase.Name.Length > 80 ||
                phrase.StartBar is < 1 or > Pattern.MaxBars || phrase.StartBar+phrase.Bars-1>Pattern.MaxBars || phrase.Bars is < 1 or > Pattern.MaxBars || phrase.Meter is < 3 or > 6 ||
                phrase.Repeats is < 1 or > 250 || phrase.Notes == null)
                throw new InvalidDataException("フレーズ名・小節数・拍子・反復回数が不正です。");
            // A phrase keeps its own meter when the editor's meter changes.
            var pattern = new Pattern { Bars = phrase.Bars, BeatsPerBar = phrase.Meter, Notes = phrase.Notes };
            pattern.Validate();
            total += phrase.Bars;
        }
        if (total > Pattern.MaxBars) throw new InvalidDataException("フレーズ本体の合計は250小節以内にしてください。");
    }

    static bool SameNotes(IEnumerable<Note> first, IEnumerable<Note> second) =>
        first.OrderBy(n=>n.Tick).ThenBy(n=>n.Instrument)
            .Select(n=>(n.Instrument,n.Tick,n.Velocity,n.TimingOffsetTick))
            .SequenceEqual(second.OrderBy(n=>n.Tick).ThenBy(n=>n.Instrument)
                .Select(n=>(n.Instrument,n.Tick,n.Velocity,n.TimingOffsetTick)));

    public static List<Phrase> Reconcile(Pattern pattern)
    {
        if(pattern.Phrases.Count==0 || pattern.Notes.Count==0)return [];
        var result=new List<Phrase>();
        foreach(var phrase in pattern.Phrases.OrderBy(p=>p.StartBar))
        {
            if(phrase.Meter!=pattern.BeatsPerBar || phrase.StartBar+phrase.Bars-1>pattern.Bars)continue;
            int tick=(phrase.StartBar-1)*phrase.Meter*960;
            int end=tick+phrase.Bars*phrase.Meter*960;
            var notes=pattern.Notes.Where(n=>n.Tick>=tick&&n.Tick<end)
                .Select(n=>n with {Tick=n.Tick-tick}).ToList();
            var current=phrase.Copy();
            if(!SameNotes(current.Notes,notes))current.Notes=notes;
            result.Add(current);
        }
        return result;
    }

    public static void MigrateExpanded(Pattern pattern)
    {
        if(pattern.Phrases.Count==0)return;
        if(pattern.Phrases.Sum(p=>p.Bars*p.Repeats)!=pattern.Bars)
        { pattern.Phrases=[];return; }
        int tick=0;
        foreach(var phrase in pattern.Phrases)
            for(int repeat=0;repeat<phrase.Repeats;repeat++)
            {
                int end=tick+phrase.Bars*phrase.Meter*960;
                if(!SameNotes(phrase.Notes,pattern.Notes.Where(n=>n.Tick>=tick&&n.Tick<end)
                    .Select(n=>n with {Tick=n.Tick-tick})))
                {pattern.Phrases=[];return;}
                tick=end;
            }
        int position=0;
        pattern.Notes=[];
        foreach(var phrase in pattern.Phrases)
        {
            phrase.StartBar=position/(pattern.BeatsPerBar*960)+1;
            pattern.Notes.AddRange(phrase.Notes.Select(n=>n with {Id=Guid.NewGuid(),Tick=position+n.Tick}));
            position+=phrase.Bars*pattern.BeatsPerBar*960;
        }
        pattern.Bars=position/(pattern.BeatsPerBar*960);
    }
    public static Pattern Compile(Pattern source, List<Phrase> phrases)
    {
        Validate(phrases);

        if (phrases.Any(p => p.Meter != source.BeatsPerBar))
            throw new InvalidDataException("フレーズと編集中パターンの拍子を合わせてください。");
        var result=source.Copy();
        result.Phrases=phrases.OrderBy(p=>p.StartBar).Select(p=>p.Copy()).ToList();
        int end=0;
        foreach(var phrase in result.Phrases)
        {
            if(phrase.StartBar<=end || phrase.StartBar+phrase.Bars-1>source.Bars)
                throw new InvalidDataException("フレーズ範囲が重なっているか、グリッドの小節数を超えています。");
            end=phrase.StartBar+phrase.Bars-1;
        }
        result.Phrases=Reconcile(result);
        result.Validate();
        return result;
    }

    public static Phrase Capture(Pattern source, int first, int last, string name)
    {
        var clipboard = EditingOperations.CopyBars(source, first, last);
        Timing.ValidateRange(source, (first - 1) * source.BeatsPerBar * 960, last * source.BeatsPerBar * 960);
        return new Phrase { Name = name, StartBar = first, Bars = clipboard.Bars, Meter = clipboard.Meter, Notes = [..clipboard.Notes] };
    }
}
