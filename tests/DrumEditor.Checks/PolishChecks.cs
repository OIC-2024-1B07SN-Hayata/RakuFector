using System.Text.Json.Nodes;
using DrumEditor.Domain;
using DrumEditor.Files;
using DrumEditor.Audio;
static class PolishChecks
{
    public static void Run(string dir,Action<bool,string> check,Action<Action,string> reject)
    {
        var repeated=new Pattern{Bars=3};repeated.Notes=[new(Guid.NewGuid(),Instrument.Kick,0,90,10),new(Guid.NewGuid(),Instrument.Snare,3840,80),new(Guid.NewGuid(),Instrument.Ride,7680,100)];
        var sourceIds=repeated.Notes.Take(2).Select(n=>n.Id).ToHashSet();var block=EditingOperations.CopyBars(repeated,1,2);
        EditingOperations.RepeatBars(repeated,block,3,7);repeated.Validate();
        check(repeated.Bars==7&&repeated.Notes.Count==7&&repeated.Notes.Single(n=>n.Tick==6*3840).Instrument==Instrument.Kick,"2小節のコピー元を第7小節まで繰り返し最後を途中で区切る");
        check(repeated.Notes.Where(n=>n.Tick>=7680).All(n=>!sourceIds.Contains(n.Id))&&repeated.Notes.Where(n=>n.Instrument==Instrument.Kick).All(n=>n.TimingOffsetTick==10),"繰り返し複製は新しいIDと微調整値を保持");
        reject(()=>EditingOperations.RepeatBars(repeated,block,8,251),"繰り返し複製の250小節上限を検証");
        reject(()=>EditingOperations.RepeatBars(repeated,block,8,7),"逆順の複製先を拒否");
        var repeatEditor=new Editor();repeatEditor.Change(p=>p.Notes.Add(new(Guid.NewGuid(),Instrument.Kick,0,100)));var one=EditingOperations.CopyBars(repeatEditor.Pattern,1,1);repeatEditor.Change(p=>EditingOperations.RepeatBars(p,one,2,16));repeatEditor.Undo();
        check(repeatEditor.Pattern.Bars==3&&repeatEditor.Pattern.Notes.Count==1,"第16小節までの複製全体をUndo1回で戻す");
        var protectedSet=new HashSet<Instrument>{Instrument.Kick,Instrument.Snare};var inverse=PolishOperations.ResolveInstruments(3,Instrument.Kick,protectedSet);
        check(inverse.Count==InstrumentCatalog.Count-protectedSet.Count&&!inverse.Overlaps(protectedSet),"未チェックの楽器はチェック済み楽器の補集合");
        var randomPattern=new Pattern();randomPattern.Notes=[new(Guid.NewGuid(),Instrument.Kick,0,100),new(Guid.NewGuid(),Instrument.Snare,960,90)];var protectedNotes=randomPattern.Notes.ToArray();PolishOperations.Target(randomPattern,inverse,1,3,true,12);
        check(protectedNotes.All(n=>randomPattern.Notes.Contains(n)),"未チェックRandomでチェック済みKickとSnareをそのまま保持");
        check(PolishOperations.ResolveInstruments(3,Instrument.Kick,InstrumentCatalog.All.Select(d=>d.Id).ToHashSet()).Count==0,"全楽器チェック時は未チェック対象なし");
        var p=new Pattern();var id=Guid.NewGuid();p.Notes.Add(new(id,Instrument.Kick,480,90));
        p.Notes[0]=p.Notes[0] with { TimingOffsetTick=-120 };
        check(Timing.EffectiveTick(p,p.Notes[0])==360,"均等な刻みで個別の微調整を適用");
        PolishOperations.EditNote(p,id,2,1,240,110,20);check(p.Notes[0].Tick==4080&&p.Notes[0].Velocity==110&&p.Notes[0].TimingOffsetTick==20,"音符の位置・強さ・微調整を数値指定");
        reject(()=>PolishOperations.EditNote(p,id,2,1,241,100,0),"240tick以外の基準位置を拒否");
        p=new Pattern();p.Notes=[new(Guid.NewGuid(),Instrument.Kick,0,100,-1)];reject(()=>p.Validate(),"パターン先頭より前の発音を拒否");
        p=new Pattern();p.Notes=[new(Guid.NewGuid(),Instrument.Kick,3840,100,-10)];reject(()=>Timing.ValidateRange(p,3840,7680),"範囲ループの外へ発音する微調整を拒否");
        var original=new Pattern();original.Notes=[new(Guid.NewGuid(),Instrument.Kick,0,100),new(Guid.NewGuid(),Instrument.HiHat,3840,80),new(Guid.NewGuid(),Instrument.OpenHH,4080,90)];
        var a=original.Copy();var b=original.Copy();var target=new HashSet<Instrument>{Instrument.HiHat};PolishOperations.Target(a,target,2,2,true,123);PolishOperations.Target(b,target,2,2,true,123);
        check(a.Notes.Select(n=>(n.Instrument,n.Tick,n.Velocity)).SequenceEqual(b.Notes.Select(n=>(n.Instrument,n.Tick,n.Velocity))),"指定範囲Randomは同じシードで再現");check(a.Notes.Contains(original.Notes[0])&&a.Notes.Contains(original.Notes[2])&&!a.Notes.Any(n=>n.Instrument==Instrument.HiHat&&n.Tick==4080),"対象外音符を保持し既存OpenHHとの重複を避ける");
        PolishOperations.Target(a,target,2,2,false,0);check(!a.Notes.Any(n=>n.Instrument==Instrument.HiHat)&&a.Notes.Contains(original.Notes[0]),"対象限定Clearは他の楽器を保持");
        check(RhythmPresets.All.Length==11&&RhythmPresets.All.All(r=>r.Pattern.Notes.Count>0),"リズム11種類を搭載");var presetTarget=original.Copy();presetTarget.Bpm=95;presetTarget.Tracks[0]=presetTarget.Tracks[0] with{VolumePercent=25};RhythmPresets.Apply(presetTarget,RhythmPresets.All[0],2,2,false);check(presetTarget.Notes.Contains(original.Notes[0])&&presetTarget.Bpm==95&&presetTarget.Tracks[0].VolumePercent==25,"プリセット部分適用は範囲外・BPM・楽器音量を保持");
        var fullTarget = new Pattern { Bars = Pattern.MaxBars, BeatsPerBar = 3, Bpm = 95, KitId = "jazz" };
        var preset = RhythmPresets.All[5];
        RhythmPresets.Apply(fullTarget, preset, null, null, false);
        fullTarget.Validate();
        check(fullTarget.Bars == Pattern.MaxBars && fullTarget.BeatsPerBar == 3 && fullTarget.Bpm == 95 &&
              fullTarget.KitId == "jazz" && fullTarget.Notes.Select(n => n.Tick / 2880).Distinct().Count() == Pattern.MaxBars,
              "プリセット全置換で250小節すべてに適用し長さ・拍子・BPM・キットを保持");
        var rangeTarget = new Pattern { Bars = 6, Notes = [new(Guid.NewGuid(), Instrument.Snare, 5 * 3840, 100)] };
        var sixthBar = rangeTarget.Notes[0];
        RhythmPresets.Apply(rangeTarget, preset, 1, 5, true);
        rangeTarget.Validate();
        check(rangeTarget.Notes.Where(n => n.Tick < 5 * 3840).Count() == 5 * preset.Pattern.Notes.Count &&
              rangeTarget.Notes.Last() == sixthBar && rangeTarget.Bpm == preset.Bpm,
              "プリセットは1～5小節だけを置換し、6小節目を保持");
        var funk = RhythmPresets.All.Single(p => p.Id == "builtin-8");
        var alternating = new Pattern { Bars = 6, Notes = [sixthBar] };
        RhythmPresets.Apply(alternating, funk, 1, 5, false);
        alternating.Validate();
        for (int bar = 0; bar < 5; bar++)
        {
            var actual = EditingOperations.CopyBars(alternating, bar + 1, bar + 1).Notes;
            var expected = EditingOperations.CopyBars(funk.Pattern, bar % 2 + 1, bar % 2 + 1).Notes;
            check(actual.OrderBy(n => n.Tick).ThenBy(n => n.Instrument).Select(n => (n.Tick,n.Instrument,n.Velocity))
                  .SequenceEqual(expected.OrderBy(n => n.Tick).ThenBy(n => n.Instrument).Select(n => (n.Tick,n.Instrument,n.Velocity))),
                  $"2小節プリセットの順番・強弱を{bar + 1}小節目に反映");
        }
        check(alternating.Notes.Last() == sixthBar && alternating.Bars == 6,
              "2小節プリセットを奇数の範囲に適用しても範囲外を保持");
        string json=Path.Combine(dir,"polish.json");
        p=new Pattern{KitId="acoustic"};
        p.Tracks[0]=p.Tracks[0] with { KitId="electronic" };
        p.Notes=[new(Guid.NewGuid(),Instrument.Snare,480,100,10)];
        PatternStore.Save(json,p);
        check(PatternStore.Load(json).Fingerprint()==p.Fingerprint(),"version 7でキット・個別音源・微調整を往復");
        var version7=JsonNode.Parse(p.Fingerprint())!;
        version7["schemaVersion"]=7;
        version7["bars"]=250;
        while(version7["tracks"]!.AsArray().Count>InstrumentCatalog.Version7Count)
            version7["tracks"]!.AsArray().RemoveAt(InstrumentCatalog.Version7Count);
        File.WriteAllText(json,version7.ToJsonString());
        var v7=PatternStore.LoadWithMetadata(json);
        check(v7.Migrated && v7.Pattern.Bars==250 && v7.Pattern.KitId=="acoustic" &&
              v7.Pattern.Tracks[0].KitId=="electronic" && v7.Pattern.Notes.SequenceEqual(p.Notes) &&
              v7.Pattern.Tracks.Skip(InstrumentCatalog.Version7Count).All(t=>t.Enabled && t.KitId==null),
              "23音色の旧パターンを小節数・音源設定・音符を保持して移行");
        var old=JsonNode.Parse(p.Fingerprint())!;
        while (old["tracks"]!.AsArray().Count > InstrumentCatalog.LegacyCount) old["tracks"]!.AsArray().RemoveAt(InstrumentCatalog.LegacyCount); old["schemaVersion"]=5;
        old["swingPercent"]=75;
        File.WriteAllText(json,old.ToJsonString());
        var v5=PatternStore.LoadWithMetadata(json);
        check(v5.RemovedSwing&&v5.Pattern.KitId=="standard"&&v5.Pattern.Notes[0].TimingOffsetTick==10,"v5のSwing廃止を通知し、微調整を保持");
        old["schemaVersion"]=4;
        old.AsObject().Remove("swingPercent");
        foreach(var n in old["notes"]!.AsArray())n!.AsObject().Remove("timingOffsetTick");
        File.WriteAllText(json,old.ToJsonString());
        var migrated=PatternStore.Load(json);
        check(migrated.SchemaVersion==Pattern.CurrentVersion&&migrated.Notes[0].TimingOffsetTick==0,"version 4は均等発音・微調整0へ移行");
        while (old["tracks"]!.AsArray().Count > InstrumentCatalog.LegacyCount) old["tracks"]!.AsArray().RemoveAt(InstrumentCatalog.LegacyCount); old["schemaVersion"]=5;
        File.WriteAllText(json,old.ToJsonString());
        reject(()=>PatternStore.Load(json),"version 5の項目欠落を拒否");
        string recovery=Path.Combine(dir,"Recovery");string session=Guid.NewGuid().ToString("N"),other=Guid.NewGuid().ToString("N");for(int i=0;i<5;i++){p.Name="Backup "+i;RecoveryStore.Save(recovery,session,null,p);}RecoveryStore.Save(recovery,other,null,p);check(RecoveryStore.List(recovery).Count(r=>r.Session==session)==3,"復旧データはセッションごとに3世代");File.WriteAllText(Path.Combine(recovery,"broken.json"),"broken");RecoveryStore.Clear(recovery,session);check(RecoveryStore.List(recovery).Length==1,"破損を除外し別セッションの復旧データを保持");using(var locked=new FileStream(Path.Combine(recovery,other+".active"),FileMode.Create,FileAccess.ReadWrite,FileShare.None))check(RecoveryStore.List(recovery).Length==0,"実行中の別セッションは復元対象から除外");
        var kit=new SampleKit("polish",44100,Enumerable.Range(0,InstrumentCatalog.Count).Select(_=>new DrumSample(new float[]{1,1,0,0},1)).ToArray());p=new Pattern{Bars=1,Bpm=120};p.Notes=[new(Guid.NewGuid(),Instrument.Kick,480,127,0)];var options=new WavOptions(1,1,2,false,false,0,.5f);string wav=Path.Combine(dir,"out.wav");WavExporter.Save(wav,p,kit,options,CancellationToken.None);var bytes=File.ReadAllBytes(wav);check(bytes.Length==44+88200*2*4&&BitConverter.ToInt32(bytes,24)==44100,"WAVは指定回数・44.1kHzステレオの長さ");int onset=Enumerable.Range(0,176400).First(i=>BitConverter.ToInt16(bytes,44+i*4)!=0);check(onset==11025,"WAVで均等な発音位置を使用");WavExporter.Save(wav,p,kit,options,CancellationToken.None);check(bytes.SequenceEqual(File.ReadAllBytes(wav)),"同条件のWAV出力は同じ波形");
        var muted=p.Copy();muted.Notes=[new(Guid.NewGuid(),Instrument.Kick,0,127)];string silent=Path.Combine(dir,"silent.wav");WavExporter.Save(silent,muted,kit,options with{Volume=0},CancellationToken.None);check(File.ReadAllBytes(silent).Skip(44).All(b=>b==0),"全体音量0のWAVは先頭から完全に無音");
        using(var cancel=new CancellationTokenSource()){cancel.Cancel();try{WavExporter.Save(wav,p,kit,options,cancel.Token);}catch(OperationCanceledException){}check(bytes.SequenceEqual(File.ReadAllBytes(wav))&&!Directory.GetFiles(dir,"*.tmp").Any(),"WAV取消は既存ファイルと一時ファイルを安全に扱う");}
        reject(()=>WavExporter.Frames(new Pattern{Bpm=1,Bars=64},kit,new WavOptions(1,64,1,true,false,0,.5f)),"30分を超えるWAVを開始前に拒否");
        var source=new DrumRenderSource(kit);long version=source.Publish(p);check(source.AppliedRevision<version,"公開した音符は採用まで反映待ち");source.Start(0);source.RenderAdd(new float[2],1,0,true);check(source.AppliedRevision==version,"音声側の採用番号で反映完了を確認");
    }
}
