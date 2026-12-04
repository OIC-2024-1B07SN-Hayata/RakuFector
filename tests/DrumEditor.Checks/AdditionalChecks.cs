using System.Text.Json.Nodes;
using DrumEditor.Domain;
using DrumEditor.Files;
using DrumEditor.Audio;

static class AdditionalChecks
{
    public static void Run(string dir, Action<bool,string> check, Action<Action,string> reject)
    {
        var editor=new Editor();var id=Guid.NewGuid();
        editor.Change(p=>p.Notes.Add(new(id,Instrument.Kick,0,80)));
        editor.Change(p=>{p.SelectedInstrument=Instrument.Ride;p.Fold=true;p.GridDivision=8;});
        editor.Undo();check(editor.Pattern.Notes.Count==0&&editor.Pattern.SelectedInstrument==Instrument.Ride&&editor.Pattern.Fold&&editor.Pattern.GridDivision==8,"表示操作をUndo履歴から分離して現在の表示を保持");
        editor.Change(p=>p.SelectedInstrument=Instrument.Clap);check(editor.CanRedo,"表示変更でRedoを消去しない");editor.Redo();check(editor.Pattern.Notes.Single().Id==id&&editor.Pattern.SelectedInstrument==Instrument.Clap,"Redoも現在の表示を保持");
        var p=new Pattern{Bars=3};p.Tracks[0]=p.Tracks[0] with{Enabled=false};p.Notes=[new(Guid.NewGuid(),Instrument.Kick,0,90),new(Guid.NewGuid(),Instrument.Ride,7440,100),new(Guid.NewGuid(),Instrument.Snare,7680,80)];
        var clip=EditingOperations.CopyBars(p,1,2);check(clip.Notes.Length==2&&clip.Notes[0].Instrument==Instrument.Kick&&clip.Notes[1].Tick==7440,"小節コピーはMuteを含め相対位置と強さを保持");
        var pasted=new Pattern{Bars=1};EditingOperations.PasteBars(pasted,clip,2);pasted.Validate();check(pasted.Bars==3&&pasted.Notes[0].Tick==3840&&pasted.Notes[1].Tick==11280&&pasted.Notes[0].Id!=clip.Notes[0].Id,"小節貼り付けは末尾を拡張して新しいIDを採番");
        reject(()=>EditingOperations.PasteBars(pasted,clip,Pattern.MaxBars),"250小節を超える貼り付けを拒否");reject(()=>EditingOperations.PasteBars(new Pattern{BeatsPerBar=3},clip,1),"異なる拍子の貼り付けを拒否");
        var copyEditor=new Editor();copyEditor.Change(q=>EditingOperations.PasteBars(q,clip,3));copyEditor.Undo();check(copyEditor.Pattern.Bars==3&&copyEditor.Pattern.Notes.Count==0,"小節拡張と音符をUndo1回で取り消す");
        var moving=p.Notes.Take(2).Select(n=>n.Id).ToHashSet();EditingOperations.MoveSelection(p,moving,240);check(p.Notes[0].Tick==240&&p.Notes[1].Tick==7680,"複数楽器の音符を同じ差分で移動");
        string before=p.Fingerprint();reject(()=>EditingOperations.MoveSelection(p,moving,-480),"複数移動の範囲外を拒否");check(p.Fingerprint()==before,"移動失敗時は全音符を保持");
        var collision=new Pattern();var selected=Guid.NewGuid();collision.Notes=[new(selected,Instrument.Kick,0,80),new(Guid.NewGuid(),Instrument.Kick,240,80)];reject(()=>EditingOperations.MoveSelection(collision,new HashSet<Guid>{selected},240),"選択外の音符との衝突を拒否");
        int clipped=EditingOperations.SetVelocities(p,moving,100,true);check(clipped==2&&p.Notes.Take(2).All(n=>n.Velocity==127)&&p.Notes[2].Velocity==80,"一括強さ変更は選択音符のみ対象とし上限件数を返す");
        EditingOperations.SetVelocities(p,moving,25,false);check(p.Notes.Take(2).All(n=>n.Velocity==25),"選択音符を同じ強さに設定");
        string json=Path.Combine(dir,"additional.drum.json");var saved=new Pattern();saved.Tracks[0]=saved.Tracks[0] with{VolumePercent=0};saved.Tracks[1]=saved.Tracks[1] with{VolumePercent=50};PatternStore.Save(json,saved);check(PatternStore.Load(json).Fingerprint()==saved.Fingerprint(),"現行版は全楽器の0～100%を保持");
        var old=JsonNode.Parse(saved.Fingerprint())!;old["schemaVersion"]=3;while(old["tracks"]!.AsArray().Count>InstrumentCatalog.LegacyCount)old["tracks"]!.AsArray().RemoveAt(InstrumentCatalog.LegacyCount);foreach(var track in old["tracks"]!.AsArray())track!.AsObject().Remove("volumePercent");File.WriteAllText(json,old.ToJsonString());var migrated=PatternStore.LoadWithMetadata(json);check(migrated.Migrated&&migrated.Pattern.SchemaVersion==Pattern.CurrentVersion&&migrated.Pattern.Tracks.All(t=>t.VolumePercent==100),"version 3は全楽器100%へ移行");
        old["schemaVersion"]=4;File.WriteAllText(json,old.ToJsonString());reject(()=>PatternStore.Load(json),"version 4の音量欠落を拒否");old=JsonNode.Parse(saved.Fingerprint())!;old["tracks"]![0]!["volumePercent"]="bad";File.WriteAllText(json,old.ToJsonString());reject(()=>PatternStore.Load(json),"version 4の非整数音量を拒否");
        string midi=Path.Combine(dir,"levels.mid");saved.Notes.Add(new(Guid.NewGuid(),Instrument.Kick,0,90));MidiCodec.Save(midi,saved);var imported=MidiCodec.Load(midi).Pattern;check(imported.Notes[0].Velocity==90&&imported.Tracks.All(t=>t.VolumePercent==100),"MIDIは元の強さを維持し楽器音量を初期化");
        var samples=Enumerable.Range(0,InstrumentCatalog.Count).Select(_=>new DrumSample(new float[]{1,1,0,0},1)).ToArray();var kit=new SampleKit("additional",44100,samples);
        float[] Render(Pattern pattern,int frames,int start=0,int? end=null){var source=new DrumRenderSource(kit);source.Publish(pattern,start,end);source.Start(0);var data=new float[frames*2];source.RenderAdd(data,frames,0,true);return data;}
        var volume=new Pattern{Bpm=120};volume.Notes.Add(new(Guid.NewGuid(),Instrument.Snare,0,127));var full=Render(volume,4);volume.Tracks[1]=volume.Tracks[1] with{VolumePercent=50};var half=Render(volume,4);check(half[0]==full[0]*.5f&&volume.Notes[0].Velocity==127,"楽器50%で振幅だけ半分になり音符の強さを保持");volume.Tracks[1]=volume.Tracks[1] with{VolumePercent=0};check(Render(volume,4).All(x=>x==0),"楽器0%で音符を変更せず無音");
        var ranged=new Pattern{Bpm=120,Bars=3};ranged.Notes=[new(Guid.NewGuid(),Instrument.Kick,0,127),new(Guid.NewGuid(),Instrument.Snare,4080,127),new(Guid.NewGuid(),Instrument.Ride,7680,127)];var rangeAudio=Render(ranged,100000,3840,7680);var hits=Enumerable.Range(0,100000).Where(i=>rangeAudio[i*2]>0).ToArray();check(hits.SequenceEqual(new[]{5513,93713}),"第2小節だけを範囲ループし範囲外を発音しない");
        var sourceA=new DrumRenderSource(kit);sourceA.Publish(ranged,3840,7680);sourceA.Start(0);var split=new float[200000];for(int start=0;start<100000;start+=500){var block=new float[1000];sourceA.RenderAdd(block,500,start,true);block.CopyTo(split,start*2);}check(split.SequenceEqual(rangeAudio),"範囲ループが音声ブロック分割に依存しない");
        string settings=Path.Combine(dir,"prefs/ui-settings.json");var expected=new UiSettings(0,20,1366,768,false,.35,dir);UiSettingsStore.Save(settings,expected);check(UiSettingsStore.Load(settings)==expected,"画面比率と最後のフォルダーを往復保存");File.WriteAllText(settings,"broken");check(UiSettingsStore.Load(settings)==null,"設定破損時は初期表示へ復帰");
    }
}
