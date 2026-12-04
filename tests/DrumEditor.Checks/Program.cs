using System.Text.Json;
using DrumEditor.Domain;
using DrumEditor.Files;
using DrumEditor.Audio;

int passed = 0;
void Check(bool condition, string label) { if (!condition) throw new Exception(label); passed++; Console.WriteLine("PASS " + label); }
void Reject(Action action, string label, string? message = null)
{
    try { action(); }
    catch (Exception ex) when (ex is InvalidDataException or JsonException or IOException) { Check(message == null || ex.Message.Contains(message), label); return; }
    throw new Exception(label + ": rejected input was accepted");
}
SampleKit ImpulseKit(int rate = 44100, int duration = 2000)
{
    var samples = new DrumSample[InstrumentCatalog.Count];
    for (int i = 0; i < InstrumentCatalog.Count; i++) { var pcm = new float[duration * 2]; pcm[0] = pcm[1] = 1; samples[i] = new(pcm, 1); }
    return new("test-impulses", rate, samples);
}
SampleKit ConstantKit(int frames)
{
    var samples = new DrumSample[InstrumentCatalog.Count];
    for (int i = 0; i < InstrumentCatalog.Count; i++) samples[i] = new(Enumerable.Repeat(.25f, frames * 2).ToArray(), 1);
    return new("test-decay", 44100, samples);
}
float[] Render(Pattern pattern, int frames, SampleKit kit, int mask = InstrumentCatalog.EnabledMask, int solo = 0)
{
    var source = new DrumRenderSource(kit) { EnabledMask = mask, SoloMask = solo };
    source.Publish(pattern); source.Start(0); var buffer = new float[frames * 2]; source.RenderAdd(buffer, frames, 0, true); return buffer;
}
Check(Environment.Version.Major==8,".NET 8ランタイムで検証を実行");
var editor = new Editor();
Check(editor.Pattern.SchemaVersion == Pattern.CurrentVersion && editor.Pattern.Tracks.Count == InstrumentCatalog.Count && editor.Pattern.Bpm == 40 && editor.Pattern.Notes.Count == 0, "初期値・31音色");
Check(InstrumentCatalog.All.Select(d => d.Name).Take(InstrumentCatalog.LegacyCount).SequenceEqual(new[] { "Kick", "Snare", "HiHat", "OpenHH", "Clap", "Perc", "LowTom", "LowMiddleTom", "HighMiddleTom", "HighTom", "FloorTom", "Crash", "Ride" }), "写真の英語名とカード順");
Check((int)Instrument.Perc == 5 && (int)Instrument.HighMiddleTom == 8 && InstrumentCatalog.EnabledMask == int.MaxValue, "旧IDと31bitマスク");
editor.Change(p => p.Notes.Add(new(Guid.NewGuid(), Instrument.Ride, 0, 100))); editor.Undo(); Check(editor.Pattern.Notes.Count == 0, "追加音色Undo"); editor.Redo(); Check(editor.Pattern.Notes[0].Instrument == Instrument.Ride, "追加音色Redo");
var p = editor.Pattern.Copy(); p.Notes.Add(p.Notes[0]); Reject(()=>p.Validate(), "重複拒否");
Check(Editor.RemapTick(4800, 4, 3) == 3840, "拍子変更で小節内位置保持");
string beforeFailedEdit=editor.Pattern.Fingerprint();try{editor.Change(pattern=>{pattern.Bpm=999;throw new InvalidOperationException("test cancellation");});}catch(InvalidOperationException){}Check(editor.Pattern.Fingerprint()==beforeFailedEdit,"途中で失敗した編集を一括取り消し");
string workspace = Path.GetFullPath(Directory.GetCurrentDirectory());
string testRoot = Path.GetFullPath(Path.GetTempPath());
string dir = Path.Combine(testRoot, "DrumEditorTests-" + Guid.NewGuid()); Directory.CreateDirectory(dir);
try
{
    string json = Path.Combine(dir, "test.drum.json"), midi = Path.Combine(dir, "test.mid");
    p = new Pattern { Bpm = 120, Bars = 3 };
    foreach (var d in InstrumentCatalog.All) p.Notes.Add(new(Guid.NewGuid(), d.Id, (int)d.Id * 240, 80 + (int)d.Id));
    p.Tracks[8] = p.Tracks[8] with { Enabled = false }; p.SelectedInstrument = Instrument.Ride;
    PatternStore.Save(json, p); Check(PatternStore.Load(json).Fingerprint() == p.Fingerprint(), "version 8 JSON・全31音色往復");
    var priorJson=System.Text.Json.Nodes.JsonNode.Parse(File.ReadAllText(json))!;
    foreach(var note in priorJson["notes"]!.AsArray())note!["durationTick"]=1920;
    string compatibleJson=Path.Combine(dir,"previous-extension.json");File.WriteAllText(compatibleJson,priorJson.ToJsonString());
    Check(PatternStore.Load(compatibleJson).Fingerprint()==p.Fingerprint(),"旧追加項目がある保存データも通常の音符として読み込める");
    var clearUnchecked=InstrumentCatalog.CreateDemo();var protectedNotes=clearUnchecked.Notes.Where(n=>n.Instrument is Instrument.Kick or Instrument.Ride).ToArray();
    var clearTargets=PolishOperations.ResolveInstruments(3,Instrument.Kick,new HashSet<Instrument>{Instrument.Kick,Instrument.Ride});
    PolishOperations.Target(clearUnchecked,clearTargets,1,3,false,0);
    Check(clearUnchecked.Notes.SequenceEqual(protectedNotes),"未チェックClearはチェック済みKickとRideを保持して他の楽器だけ削除");
    var editNotes=new Pattern{Notes=[new(Guid.NewGuid(),Instrument.Snare,240,90),new(Guid.NewGuid(),Instrument.Snare,1920,100)]};
    var noteIds=editNotes.Notes.Select(n=>n.Id).ToHashSet();
    EditingOperations.MoveSelection(editNotes,noteIds,240,1);
    Check(editNotes.Notes.All(n=>n.Instrument==Instrument.HiHat)&&editNotes.Notes[0].Tick==480,"複数音符を位置関係を保って別の楽器へ移動");
    string editBefore=editNotes.Fingerprint();Reject(()=>EditingOperations.MoveSelection(editNotes,noteIds,0,-3),"楽器の先頭を越える移動を拒否");Check(editNotes.Fingerprint()==editBefore,"範囲外移動で音符を変更しない");
    var noteClip=EditingOperations.CopyNotes(editNotes,noteIds);var pastedIds=EditingOperations.PasteNotes(editNotes,noteClip,3840);
    Check(pastedIds.Length==2&&editNotes.Notes.Single(n=>n.Id==pastedIds[0]).Tick==3840,"選択音符のコピー貼り付けで間隔と強さを保持");
    Reject(()=>EditingOperations.PasteNotes(editNotes,noteClip,3840),"重なる貼り付けを拒否して既存音符を保護");
    Reject(()=>EditingOperations.PasteNotes(editNotes,noteClip,editNotes.Length-240),"末尾を越える貼り付けを拒否");
    MidiCodec.Save(midi, p); var restored = MidiCodec.Load(midi).Pattern;
    Check(restored.Bars == 3 && restored.Bpm == 120 && restored.Notes.Select(n => (n.Instrument, n.Tick, n.Velocity)).OrderBy(x => x.Tick).SequenceEqual(p.Notes.Select(n => (n.Instrument, n.Tick, n.Velocity)).OrderBy(x => x.Tick)), "31音色MIDI往復・Muteに関係なく全音符出力");
    Check(InstrumentCatalog.All.Select(d => d.MidiNote).SequenceEqual(new[] { 36, 38, 42, 46, 39, 75, 45, 47, 48, 50, 41, 49, 51, 56, 54, 82, 37, 53, 60, 61, 63, 81, 58, 69, 70, 73, 76, 67, 66, 62, 55 }), "GM番号対応");
    p.Bpm = 1; Reject(() => MidiCodec.Save(midi, p), "BPM1 MIDI出力拒否");
    File.WriteAllBytes(midi, [1, 2, 3]); Reject(() => MidiCodec.Load(midi), "破損MIDI拒否");
    string library = Path.Combine(dir, "MIDI Library"); Directory.CreateDirectory(library);
    MidiCodec.Save(MidiFolder.ExportPath(library, "Beat A"), InstrumentCatalog.CreateDemo());
    MidiCodec.Save(MidiFolder.ExportPath(library, "beat B.MIDI"), new Pattern());
    File.WriteAllText(Path.Combine(library, "ignore.txt"), "not MIDI");
    Directory.CreateDirectory(Path.Combine(library, "child"));
    MidiCodec.Save(Path.Combine(library, "child", "nested.mid"), new Pattern());
    var entries = MidiFolder.List(library);
    Check(entries.Select(e=>e.Name).SequenceEqual(new[]{"Beat A.mid", "beat B.MIDI"}) && entries.All(e=>Path.IsPathFullyQualified(e.FullPath)), "MIDIフォルダー一覧は拡張子の大小文字を問わず直下のMIDIだけを名前順に表示");
    Check(MidiCodec.Load(entries[0].FullPath).Pattern.Notes.Count == InstrumentCatalog.CreateDemo().Notes.Count, "フォルダー書き出し後に一覧のMIDIを読み込める");
    Check(MidiFolder.ExportPath(library, "日本語 パターン") == Path.Combine(library, "日本語 パターン.mid"), "フォルダー出力は日本語名とmid拡張子補完に対応");
    Reject(()=>MidiFolder.ExportPath(library, "../outside.mid"), "フォルダー外への出力名を拒否");
    Reject(()=>MidiFolder.ExportPath(library, "CON.mid"), "Windows予約名を拒否");
    Reject(()=>MidiFolder.ExportPath(library, "pattern.txt"), "非MIDI拡張子への出力を拒否");
    Check(MidiFolder.SuggestedName("demo/name") == "demo_name.mid" && MidiFolder.SuggestedName("CON") == "Pattern.mid", "パターン名から有効な出力名を提案");
    p = new Pattern { SchemaVersion = 1, Bpm = 91, GridDivision = 8, SelectedInstrument = Instrument.Perc, Fold = true };
    p.Tracks = p.Tracks.Take(6).ToList(); p.Tracks[1] = p.Tracks[1] with { Enabled = false }; p.Notes.Add(new(Guid.NewGuid(), Instrument.OpenHH, 4560, 83));
    string original = p.Fingerprint(); File.WriteAllText(json, original);
    var migrated = PatternStore.LoadWithMetadata(json);
    Check(migrated.Migrated && migrated.Pattern.SchemaVersion == Pattern.CurrentVersion && migrated.Pattern.Tracks.Count == InstrumentCatalog.Count, "旧version 1を31音色へ移行");
    Check(migrated.Pattern.Notes.SequenceEqual(p.Notes) && !migrated.Pattern.Tracks[1].Enabled && migrated.Pattern.SelectedInstrument == Instrument.Perc && migrated.Pattern.GridDivision == 8 && migrated.Pattern.Fold, "移行で旧音符・選択・Mute・刻み保持");
    Check(migrated.Pattern.Tracks.Skip(6).All(t => t.Enabled) && File.ReadAllText(json) == original, "新7音色有効・旧ファイルは変更しない");
    File.WriteAllText(json, original.Replace("\"schemaVersion\": 1", "\"schemaVersion\": 99")); Reject(() => PatternStore.Load(json), "未知版拒否");
    File.WriteAllText(json, original.Replace("\"OpenHH\"", "\"Unknown\"")); Reject(() => PatternStore.Load(json), "未知音色ID拒否");
    File.WriteAllText(json, "{}"); Reject(() => PatternStore.Load(json), "必要項目欠落拒否");
    p = new Pattern { SchemaVersion = 2, SelectedInstrument = Instrument.HighMiddleTom };
    p.Tracks = p.Tracks.Take(InstrumentCatalog.LegacyCount).Where(t=>t.Instrument is not (Instrument.LowTom or Instrument.LowMiddleTom or Instrument.HighTom)).ToList();
    p.Tracks[6] = p.Tracks[6] with { Enabled = false };
    p.Notes.Add(new(Guid.NewGuid(), Instrument.HighMiddleTom, 240, 76));
    original = p.Fingerprint().Replace("\"HighMiddleTom\"", "\"Tom\""); File.WriteAllText(json, original);
    migrated = PatternStore.LoadWithMetadata(json);
    Check(migrated.Migrated && migrated.Pattern.Tracks.Count == InstrumentCatalog.Count && migrated.Pattern.SelectedInstrument == Instrument.HighMiddleTom && migrated.Pattern.Notes.SequenceEqual(p.Notes) && !migrated.Pattern.Tracks[(int)Instrument.HighMiddleTom].Enabled, "version 2 Tomの音符・選択・MuteをHighMiddleTomへ移行");
    Check(File.ReadAllText(json)==original && migrated.Pattern.Tracks.Where(t=>t.Instrument is Instrument.LowTom or Instrument.LowMiddleTom or Instrument.HighTom).All(t=>t.Enabled), "version 2の元ファイル保持と新Tom3行の追加");
    File.WriteAllText(json, original.Replace("\"Tom\"", "\"HighTom\"")); Reject(()=>PatternStore.Load(json), "旧版で新Tom名を拒否");
    p = new Pattern { Bars = Pattern.MaxBars, BeatsPerBar = 6 };
    for (int tick = 0; tick < p.Length; tick += 240) foreach (var d in InstrumentCatalog.All) p.Notes.Add(new(Guid.NewGuid(), d.Id, tick, 100));
    p.Validate(); Check(p.Notes.Count == InstrumentCatalog.MaxNotes, "最大186000音を検証"); PatternStore.Save(json, p); Check(PatternStore.Load(json).Notes.Count == InstrumentCatalog.MaxNotes, "最大音符JSON往復");
    MidiCodec.Save(midi,p);
    Check(MidiCodec.Load(midi).Pattern.Notes.Count == InstrumentCatalog.MaxNotes,"250小節・186000音のMIDI往復");
    var fullSession = Guid.NewGuid().ToString("N");
    RecoveryStore.Save(dir,fullSession,null,p);
    Check(RecoveryStore.List(dir).Single(r=>r.Session==fullSession).Pattern.Notes.Count==InstrumentCatalog.MaxNotes,"最大構成の復旧往復");
    RecoveryStore.Clear(dir,fullSession);
    Reject(()=>new Pattern { Bars=251 }.Validate(),"251小節を拒否");
    p.Notes.Add(new(Guid.NewGuid(), Instrument.Kick, 0, 100)); Reject(()=>p.Validate(), "音符上限超過拒否");

    var seekPattern=new Pattern { Bpm=120,Bars=3 };
    seekPattern.Notes=[new(Guid.NewGuid(),Instrument.Kick,0,127),new(Guid.NewGuid(),Instrument.Snare,3840,127),new(Guid.NewGuid(),Instrument.Ride,7680,127)];
    var seekSource=new DrumRenderSource(ImpulseKit());
    seekSource.Publish(seekPattern);
    seekSource.Start(0,false,3840);
    var seekAudio=new float[176402*2];
    seekSource.RenderAdd(seekAudio,176402,0,true);
    Check(seekAudio[0]==.5f && seekAudio[88200*2]==.5f && seekAudio[176400*2]==.5f,
          "第2小節から開始して末尾後は第1小節へループ");
    seekSource.Start(0,false,4000);
    var midAudio=new float[2000*2];
    seekSource.RenderAdd(midAudio,2000,0,true);
    Check(midAudio.All(v=>v==0),"シーク位置より前の音符をまとめて発音しない");
    seekSource.Start(0,true,3840);
    var ciAudio=new float[88202*2];
    seekSource.RenderAdd(ciAudio,88202,0,true);
    Check(ciAudio[88200*2]==.5f && seekSource.CountInBeat==0,"途中再生でもカウントインの後に指定位置で発音");
    seekSource.Publish(seekPattern,3840,7680);
    seekSource.Start(0,false,4000);
    var rangeSeek=new float[85000*2];
    seekSource.RenderAdd(rangeSeek,85000,0,true);
    Check(rangeSeek[84525*2]==.5f,"範囲ループの途中から再生し範囲先頭に戻る");
    var phraseSource = new Pattern { Bpm=120, Bars=2 };
    phraseSource.Notes.Add(new(Guid.NewGuid(),Instrument.Kick,0,110));
    phraseSource.Notes.Add(new(Guid.NewGuid(),Instrument.Snare,3840,90));
    var aPhrase=PhraseArrangement.Capture(phraseSource,1,1,"A");
    var bPhrase=PhraseArrangement.Capture(phraseSource,2,2,"B");
    aPhrase.Repeats=2; bPhrase.Repeats=3;
    var song=PhraseArrangement.Compile(phraseSource,[aPhrase,bPhrase]);
    Check(song.Bars==2 && song.Notes.Select(n=>n.Tick).SequenceEqual(new[]{0,3840}) &&
          song.Notes.Select(n=>n.Instrument).SequenceEqual(new[]{Instrument.Kick,Instrument.Snare}),
          "反復回数を増やしてもグリッドは2小節のまま");
    PatternStore.Save(json,song);
    var savedSong=PatternStore.Load(json);
    Check(PhraseArrangement.Same(song.Phrases,savedSong.Phrases),"フレーズと反復回数を保存・復元");
    var oldSong=System.Text.Json.Nodes.JsonNode.Parse(song.Fingerprint())!;
    oldSong["schemaVersion"]=8;
    oldSong.AsObject().Remove("phrases");
    File.WriteAllText(json,oldSong.ToJsonString());
    var v8Song=PatternStore.LoadWithMetadata(json);
    Check(v8Song.Migrated && v8Song.Pattern.Phrases.Count==0 &&
          v8Song.Pattern.Notes.SequenceEqual(song.Notes),"v8の31音色データを移行");
    var threeBars=new Pattern{Bars=3,Bpm=120};
    threeBars.Notes=[new(Guid.NewGuid(),Instrument.Kick,0,127),new(Guid.NewGuid(),Instrument.Snare,3840,100),new(Guid.NewGuid(),Instrument.Ride,7680,90)];
    var firstOnly=PhraseArrangement.Capture(threeBars,1,1,"1");firstOnly.Repeats=2;
    var keepTail=PhraseArrangement.Compile(threeBars,[firstOnly]);
    Check(keepTail.Bars==3 && keepTail.Notes.SequenceEqual(threeBars.Notes),"第1小節だけ反復設定しても第2・3小節とIDを保持");
    var tailPlan=new PlaybackPlan(keepTail,0,keepTail.Length);
    Check(tailPlan.Length==4*3840 && tailPlan.Notes(keepTail).Select(n=>n.Instrument)
          .SequenceEqual(new[]{Instrument.Kick,Instrument.Kick,Instrument.Snare,Instrument.Ride}),
          "第1小節反復後に未登録の第2・3小節も再生");
    var middle=PhraseArrangement.Capture(threeBars,2,2,"2");middle.Repeats=3;
    var keepSides=PhraseArrangement.Compile(threeBars,[middle]);
    Check(keepSides.Bars==3 && new PlaybackPlan(keepSides,0,keepSides.Length).Notes(keepSides)
        .Select(n=>n.Instrument).SequenceEqual(new[]{Instrument.Kick,Instrument.Snare,Instrument.Snare,Instrument.Snare,Instrument.Ride}),
        "第2小節だけの反復でも前後を保持");
    var plan=new PlaybackPlan(song,0,song.Length);
    Check(plan.Segments.Select(s=>s.Start).SequenceEqual(new[]{0,0,3840,3840,3840}) &&
          plan.Length==5*3840,"再生順はA・A・B・B・B");
    var repeatSource=new DrumRenderSource(ImpulseKit());
    repeatSource.Publish(song);repeatSource.Start(0);
    var firstPass=new float[88200*2];
    repeatSource.RenderAdd(firstPass,88200,0,true);
    var secondPass=new float[2];
    repeatSource.RenderAdd(secondPass,1,88200,true);
    Check(Math.Abs(repeatSource.PositionTick)<1 &&
          repeatSource.PhraseStatus.Contains("2/2") && Math.Abs(secondPass[0]-.5f*110/127)<.00001,
          "Aの終端で先頭へ戻り2回目を発音");
    var nextPhrase=new float[88200*2];
    repeatSource.RenderAdd(nextPhrase,88200,88201,true);
    Check(repeatSource.PositionTick>=3840 && repeatSource.PositionTick<3841 &&
          repeatSource.PhraseStatus.Contains("1/3"),"Aを2回再生した後Bへ進む");
    var oldExpanded=JsonSerializer.SerializeToNode(song,Pattern.JsonOptions)!;
    oldExpanded["schemaVersion"]=9;oldExpanded["bars"]=5;
    oldExpanded["notes"]=JsonSerializer.SerializeToNode(plan.Notes(song).Select(n=>n with { Id=Guid.NewGuid() }).ToList(),Pattern.JsonOptions);
    File.WriteAllText(json,oldExpanded.ToJsonString());
    var collapsed=PatternStore.LoadWithMetadata(json);
    Check(collapsed.Migrated && collapsed.Pattern.Bars==2 && collapsed.Pattern.Phrases[0].Repeats==2,
          "旧版の複製済みフレーズを小節数を増やさない形式へ移行");
    var songOptions=new WavOptions(1,2,1,false,false,0,.5f);
    Check(WavExporter.Frames(song,ImpulseKit(),songOptions)==441000,"WAV時間は反復を含む5小節分");
    var clone=song.Copy();clone.Phrases[0].Repeats=1;
    Check(song.Phrases[0].Repeats==2,"フレーズのコピーは履歴から独立");
    var songEditor=new Editor();songEditor.Load(phraseSource);
    songEditor.Change(p=>{p.Phrases=song.Phrases;p.Notes=song.Notes;p.Bars=song.Bars;});
    songEditor.Undo();
    Check(songEditor.Pattern.Phrases.Count==0 && songEditor.Pattern.Bars==2,"フレーズ適用をUndoで復元");
    var deletionEditor=new Editor();deletionEditor.Load(song);
    deletionEditor.Change(p=>p.Notes.Clear());
    Check(deletionEditor.Pattern.Phrases.Count==0,"グリッド全削除でフレーズも消える");
    deletionEditor.Undo();
    Check(deletionEditor.Pattern.Phrases.Count==2 && deletionEditor.Pattern.Notes.Count==2,"全削除をUndoで音符とフレーズを復元");
    deletionEditor.Change(p=>p.Notes.RemoveAll(n=>n.Instrument==Instrument.Kick));
    Check(deletionEditor.Pattern.Phrases.All(p=>p.Notes.All(n=>n.Instrument!=Instrument.Kick)),
          "部分削除した音符がフレーズ再適用で復活しない");
    var partial=PhraseArrangement.Compile(deletionEditor.Pattern,deletionEditor.Pattern.Phrases);
    Check(partial.Notes.All(n=>n.Instrument!=Instrument.Kick),"修正したフレーズだけを再展開");
    var emptyArrangement=PhraseArrangement.Compile(song,[]);
    Check(emptyArrangement.Notes.SequenceEqual(song.Notes) && emptyArrangement.Phrases.Count==0,"反復設定を全解除してもグリッドを保持");
    aPhrase.Repeats=250;
    Check(PhraseArrangement.Compile(phraseSource,[aPhrase,bPhrase]).Bars==2,
          "250回の反復でもグリッドの小節数を増やさない");
    aPhrase.Repeats=251;
    Reject(()=>PhraseArrangement.Compile(phraseSource,[aPhrase,bPhrase]),"反復回数251を拒否");
    var recordedKits = new[] { "acoustic", "rock", "jazz", "pop" }
        .Select(id => SampleKitLoader.Load(Path.Combine(workspace, "DrumEditor", "Assets", "Drums", id)))
        .ToArray();
    foreach(var kit in recordedKits)
        Check(kit.Samples.Length == InstrumentCatalog.Count, $"{kit.Id}キットの全楽器を読み込み");
    var coreVoices = new[]
    {
        Instrument.Kick, Instrument.Snare, Instrument.HiHat, Instrument.OpenHH,
        Instrument.FloorTom, Instrument.LowTom, Instrument.LowMiddleTom,
        Instrument.HighMiddleTom, Instrument.HighTom, Instrument.Crash, Instrument.Ride
    };
    foreach(var instrument in coreVoices)
    {
        var waves = recordedKits.Select(kit => kit.Samples[(int)instrument].Stereo).ToArray();
        Check(waves.SelectMany((wave, index) => waves.Skip(index + 1)
              .Select(other => !wave.AsSpan().SequenceEqual(other))).All(distinct => distinct),
              $"{instrument}の録音波形がアコースティック系4キットで異なる");
        Check(waves.Skip(1).All(wave => wave.Take(441).Any(value => Math.Abs(value) > .01f) &&
              wave.All(value => Math.Abs(value) < .85f)),
              $"{instrument}の発音が5ms以内でクリッピングなし");
    }
    var rollPattern=new Pattern{Bars=3,Bpm=120};
    var kickKeep=new Note(Guid.NewGuid(),Instrument.Kick,0,110);
    var tailKeep=new Note(Guid.NewGuid(),Instrument.Snare,3840,90);
    rollPattern.Notes=[kickKeep,tailKeep];
    var options32=new RollOptions(Instrument.Snare,0,960,32,RollStrength.Alternating,100,70);
    var ids32=RollOperations.Apply(rollPattern,options32);
    Check(ids32.Length==8 && rollPattern.Notes.Contains(kickKeep) && rollPattern.Notes.Contains(tailKeep) &&
          rollPattern.Notes.Where(n=>ids32.Contains(n.Id)).Select(n=>n.Tick)
          .SequenceEqual(Enumerable.Range(0,8).Select(i=>i*120)),
          "32分ロール8音と対象外の音符を保持");
    Check(rollPattern.Notes.Where(n=>ids32.Contains(n.Id)).Select(n=>n.Velocity)
          .SequenceEqual(new[]{100,70,100,70,100,70,100,70}),"ロールの強弱を交互に生成");
    var beforeRoll=rollPattern.Fingerprint();
    Reject(()=>RollOperations.Apply(rollPattern,options32 with {Start=rollPattern.Length-20}),"末尾を超えるロールを拒否");
    Check(rollPattern.Fingerprint()==beforeRoll,"ロール失敗時は元の状態を保持");
    foreach(int division in new[]{64,12,24,48,96})
    {
        var fine=new Pattern{Bars=1,Bpm=120,GridDivision=division};
        var fineIds=RollOperations.Apply(fine,new(Instrument.Snare,0,960,division,RollStrength.Constant,100,100));
        Check(fineIds.Length==960/GridTiming.Step(division),$"刻み{division}の1拍ロール音数");
        PatternStore.Save(json,fine);
        Check(PatternStore.Load(json).Fingerprint()==fine.Fingerprint(),"細かいロールをJSON往復");
        MidiCodec.Save(midi,fine);
        var imported=MidiCodec.Load(midi).Pattern;
        Check(imported.Notes.Select(n=>n.Tick).SequenceEqual(fine.Notes.Select(n=>n.Tick)),"64分・3連符をMIDI往復して位置保持");
    }
    var cellPattern=new Pattern{Bars=3,Bpm=120};
    var target=new Note(Guid.NewGuid(),Instrument.Snare,0,100);
    var outside=new Note(Guid.NewGuid(),Instrument.Snare,240,90);
    var nextBar=new Note(Guid.NewGuid(),Instrument.Kick,3840,110);
    cellPattern.Notes=[target,outside,nextBar];
    foreach(int parts in new[]{1,2,4,8,16})
    {
        var split=cellPattern.Copy();
        var splitIds=RollOperations.ApplyCell(split,target,parts);
        Check(splitIds.Length==parts && split.Notes.Where(n=>splitIds.Contains(n.Id))
            .Select(n=>n.Tick).SequenceEqual(Enumerable.Range(0,parts).Select(i=>i*(240/parts))) &&
            split.Notes.Contains(outside) && split.Notes.Contains(nextBar),
            $"1マスを{parts}分割し次のマスと小節を保持");
        PatternStore.Save(json,split);
        Check(PatternStore.Load(json).Notes.SequenceEqual(split.Notes),"マス内連打のJSON往復");
        MidiCodec.Save(midi,split);
        Check(MidiCodec.Load(midi).Pattern.Notes.Select(n=>(n.Instrument,n.Tick))
            .OrderBy(n=>n.Tick).SequenceEqual(split.Notes.Select(n=>(n.Instrument,n.Tick)).OrderBy(n=>n.Tick)),
            "マス内連打の15tick間隔もMIDI往復");
    }
    var crescendo=new Pattern{Bars=1,Bpm=120};
    RollOperations.Apply(crescendo,new(Instrument.Snare,0,960,32,RollStrength.Crescendo,40,110));
    Check(crescendo.Notes.First().Velocity==40 && crescendo.Notes.Last().Velocity==110 &&
          crescendo.Notes.Zip(crescendo.Notes.Skip(1)).All(p=>p.First.Velocity<=p.Second.Velocity),
          "クレッシェンドの開始・終了と単調な強弱");
    var fineSource=new DrumRenderSource(ImpulseKit());
    var finePattern=new Pattern{Bars=1,Bpm=120};
    RollOperations.Apply(finePattern,new(Instrument.Snare,0,960,96,RollStrength.Constant,127,127));
    fineSource.Publish(finePattern);fineSource.Start(0);
    var fineAudio=new float[22050*2];
    fineSource.RenderAdd(fineAudio,22050,0,true);
    Check(Enumerable.Range(0,22050).Where(i=>fineAudio[i*2]!=0).SequenceEqual(
        Enumerable.Range(0,24).Select(i=>(int)Math.Round(i*40*60d*44100/(120*960),MidpointRounding.AwayFromZero))),
        "64分3連をサンプル精度で24回発音");
    var rollEditor=new Editor();
    rollEditor.Change(p=>RollOperations.Apply(p,options32));
    rollEditor.Undo();Check(rollEditor.Pattern.Notes.Count==0,"ロール全体を一度のUndoで復元");
    rollEditor.Redo();Check(rollEditor.Pattern.Notes.Count==8,"ロール全体をRedo");
    AdditionalChecks.Run(dir,Check,(action,label)=>Reject(action,label));
    PolishChecks.Run(dir,Check,(action,label)=>Reject(action,label));
    string sourceKit = Path.Combine(workspace, "DrumEditor", "Assets", "Drums", "standard");
    var wavKit = SampleKitLoader.Load(sourceKit);
    foreach (string id in new[] { "acoustic", "electronic" })
    {
        var extra = SampleKitLoader.Load(Path.Combine(Path.GetDirectoryName(sourceKit)!,id));
        Check(extra.Samples.Length==InstrumentCatalog.Count && !extra.Samples[0].Stereo.SequenceEqual(wavKit.Samples[0].Stereo),$"{id}の31音色と固有のKick");
    }
    foreach (int meter in new[] {3,4,5,6})
    {
        var countPattern = new Pattern { Bpm=120, BeatsPerBar=meter };
        int start = meter*960;
        countPattern.Notes.Add(new(Guid.NewGuid(),Instrument.Kick,start,127));
        var countSource = new DrumRenderSource(ImpulseKit());
        countSource.Publish(countPattern,start,start*2);
        countSource.Start(0,true);
        int beatFrames = 22050;
        var countAudio = new float[(meter*beatFrames+2)*2];
        countSource.RenderAdd(countAudio,meter*beatFrames+2,0,true);
        Check(countAudio[2]!=0 && countAudio[(meter-1)*beatFrames*2+2]!=0 &&
              countAudio[meter*beatFrames*2-2]==0 && countAudio[meter*beatFrames*2]==.5f &&
              countSource.CountInBeat==0,$"{meter}/4のカウントと範囲先頭をサンプル精度で確認");
        countSource.Start(0,true);
        countSource.FadeStop();
        Array.Clear(countAudio);
        countSource.RenderAdd(countAudio,meter*beatFrames+2,0,false);
        Check(countAudio.All(s=>s==0),"カウント停止でパターン発音なし");
    }
    Check(wavKit.Samples.Length == InstrumentCatalog.Count && wavKit.Samples.All(s => s.Frames > 0), "同梱13 WAV準備");
    Check(wavKit.Samples.All(s => s.Stereo.Where((_, i) => i % 2 == 0).SequenceEqual(s.Stereo.Where((_, i) => i % 2 == 1))), "モノラルWAVを左右へ複製");
    var rate48 = SampleKitLoader.Load(sourceKit, 48000);
    Check(Math.Abs(rate48.Samples[8].Frames / 48000d - wavKit.Samples[8].Frames / 44100d) < 1d / 44100, "48kHzへ事前変換し長さ保持");
    string copiedKit = Path.Combine(dir, "kit"); Directory.CreateDirectory(copiedKit);
    foreach (string file in Directory.GetFiles(sourceKit)) File.Copy(file, Path.Combine(copiedKit, Path.GetFileName(file)));
    File.Delete(Path.Combine(copiedKit, "ride.wav")); Reject(() => SampleKitLoader.Load(copiedKit), "音源欠落に音色名を表示", "Ride");
    File.Copy(Path.Combine(sourceKit, "ride.wav"), Path.Combine(copiedKit, "ride.wav"));
    Check(SampleKitLoader.Load(copiedKit).Samples[9].Frames > 0, "音源修復後の再準備");
    string manifestPath = Path.Combine(copiedKit, "manifest.json"), manifest = File.ReadAllText(manifestPath);
    File.WriteAllText(manifestPath, manifest.Replace("\"ride.wav\"", "\"../ride.wav\"")); Reject(() => SampleKitLoader.Load(copiedKit), "フォルダー外パス拒否", "Ride");
    File.WriteAllText(manifestPath, manifest.Replace("\"gain\": 1.0", "\"gain\": 3.0")); Reject(() => SampleKitLoader.Load(copiedKit), "音源gain範囲検証");
    File.WriteAllText(manifestPath, manifest.Replace("\"id\": \"Ride\"", "\"id\": \"Crash\"")); Reject(() => SampleKitLoader.Load(copiedKit), "音源ID重複拒否");
    File.WriteAllText(manifestPath, manifest);
    var broken = File.ReadAllBytes(Path.Combine(copiedKit, "ride.wav")); broken[34] = 8; File.WriteAllBytes(Path.Combine(copiedKit, "ride.wav"), broken);
    Reject(() => SampleKitLoader.Load(copiedKit), "PCM8など非対応WAV拒否", "Ride");
    string stereoPath = Path.Combine(dir, "stereo.wav");
    using (var stream = File.Create(stereoPath)) using (var writer = new BinaryWriter(stream))
    {
        writer.Write("RIFF"u8.ToArray()); writer.Write(36 + 1000 * 4); writer.Write("WAVEfmt "u8.ToArray()); writer.Write(16); writer.Write((ushort)1); writer.Write((ushort)2); writer.Write(44100); writer.Write(176400); writer.Write((ushort)4); writer.Write((ushort)16); writer.Write("data"u8.ToArray()); writer.Write(1000 * 4);
        for (int i = 0; i < 1000; i++) { writer.Write((short)16000); writer.Write((short)-8000); }
    }
    var stereo = SampleKitLoader.ReadWav(stereoPath); Check(stereo[0] > 0 && stereo[1] < 0 && Math.Abs(stereo[0] / stereo[1] + 2) < .01, "ステレオ左右を保持");
    p = new Pattern { Bpm = 120, Bars = 1 }; p.Notes.Add(new(Guid.NewGuid(), Instrument.HighMiddleTom, 240, 127));
    var signal = Render(p, 12000, ImpulseKit()); Check(Array.FindIndex(signal, x => x != 0) / 2 == 5513, "新規音色のサンプル精度発音位置");
    var boundarySource=new DrumRenderSource(ImpulseKit());boundarySource.Publish(p);boundarySource.Start(0);var beforeBoundary=new float[5513*2];boundarySource.RenderAdd(beforeBoundary,5513,0,true);var afterBoundary=new float[4];boundarySource.RenderAdd(afterBoundary,2,5513,true);Check(beforeBoundary.All(x=>x==0)&&afterBoundary[0]>.49f&&afterBoundary[2]==0,"ブロック終端の発音を次ブロックで1回だけ処理");
    var velocities=new List<float>();foreach(int velocityValue in new[]{1,64,127}){var velocityPattern=new Pattern{Bpm=120};velocityPattern.Notes.Add(new(Guid.NewGuid(),Instrument.Ride,0,velocityValue));velocities.Add(Render(velocityPattern,1,ImpulseKit())[0]);}
    Check(velocities[0]<velocities[1]&&velocities[1]<velocities[2]&&Math.Abs(velocities[1]/velocities[2]-64/127f)<.00001f,"強さ1・64・127の線形ゲイン");
    for (int bpm = 1; bpm <= 300; bpm += 299)
    {
        p.Bpm = bpm; var source = new DrumRenderSource(ImpulseKit()); source.Publish(p); source.Start(0);
        long expected = (long)Math.Round(240 * 60 * 44100 / (bpm * 960d), MidpointRounding.AwayFromZero);
        var block = new float[6]; source.RenderAdd(block, 3, expected - 1, true);
        Check(block[0] == 0 && block[2] > 0 && block[4] == 0, $"BPM{bpm}のブロック内オフセット");
    }
    p.Bpm = 120; var a = new DrumRenderSource(ImpulseKit()); var b = new DrumRenderSource(ImpulseKit()); a.Publish(p); b.Publish(p); a.Start(0); b.Start(0);
    var all = new float[200000 * 2]; a.RenderAdd(all, 200000, 0, true); var pieces = new float[all.Length];
    for (int frame = 0; frame < 200000; frame += 441) { int frames = Math.Min(441, 200000 - frame); var block = new float[frames * 2]; b.RenderAdd(block, frames, frame, true); Array.Copy(block, 0, pieces, frame * 2, block.Length); }
    Check(all.SequenceEqual(pieces), "ブロック境界・複数ループ一致");
    p = new Pattern { Bpm = 120, Bars = 1 }; p.Notes.Add(new(Guid.NewGuid(), Instrument.HiHat, 0, 127)); p.Notes.Add(new(Guid.NewGuid(), Instrument.OpenHH, 0, 127));
    var both = Render(p, 1000, ImpulseKit()); p.Notes.RemoveAll(n => n.Instrument == Instrument.OpenHH); Check(both.SequenceEqual(Render(p, 1000, ImpulseKit())), "同時ハイハットはClosed優先");
    p.Notes = [new(Guid.NewGuid(), Instrument.OpenHH, 0, 127), new(Guid.NewGuid(), Instrument.HiHat, 240, 127)];
    var choked = Render(p, 6000, ConstantKit(12000)); Check(choked[5605 * 2] == .125f, "OpenHHの2msチョーク完了");
    p.Notes = [new(Guid.NewGuid(), Instrument.Crash, 0, 127)]; var longSound = Render(p, 89000, ConstantKit(100000)); Check(longSound[88201 * 2] > .125f, "Crash残音がループ境界を越えて重なる");
    p.Notes = [new(Guid.NewGuid(), Instrument.Ride, 0, 127)]; Check(Render(p, 10, ImpulseKit(), solo: 1 << (int)Instrument.Kick).All(x => x == 0), "新規音色Solo除外");
    Check(Render(p, 10, ImpulseKit(), mask: InstrumentCatalog.EnabledMask ^ (1 << (int)Instrument.Ride)).All(x => x == 0), "新規音色Mute");
    var fadeSource = new DrumRenderSource(ConstantKit(12000)); fadeSource.Publish(p); fadeSource.Start(0); var warm = new float[2]; fadeSource.RenderAdd(warm, 1, 0, true); fadeSource.FadeStop(); var fade = new float[600]; fadeSource.RenderAdd(fade, 300, 1, false); Check(fade[0] > 0 && fade[440] == 0 && fadeSource.PositionFrames == 0, "停止時5msフェードと位置0");
    var changing = new DrumRenderSource(ImpulseKit()); p.Notes = [new(Guid.NewGuid(), Instrument.Kick, 0, 127)]; changing.Publish(p); changing.Start(0); changing.RenderAdd(new float[2], 1, 0, true);
    var next = p.Copy(); next.Notes = [new(Guid.NewGuid(), Instrument.Ride, 240, 127)]; changing.Publish(next);
    var edited = new float[190000]; changing.RenderAdd(edited, 95000, 1, true);
    Check(edited[(88200 - 1) * 2] == 0 && edited[(88200 + 5513 - 1) * 2] > 0, "編集中の変更を次ループから適用");
    var allocationSource = new DrumRenderSource(ImpulseKit()); allocationSource.Publish(next); allocationSource.Start(0); var reuse = new float[882]; allocationSource.RenderAdd(reuse, 441, 0, true);
    long before = GC.GetAllocatedBytesForCurrentThread(); for (int frame = 441; frame < 200000; frame += 441) { Array.Clear(reuse); allocationSource.RenderAdd(reuse, 441, frame, true); }
    Check(GC.GetAllocatedBytesForCurrentThread() == before, "音声RenderAddでヒープ割当なし");
    var quiet = new float[] { .2f, -.1f, -.4f, .3f }; var quietBefore = quiet.ToArray();
    new StereoPeakLimiter(44100).Process(quiet, 2);
    Check(quiet.SequenceEqual(quietBefore), "リミッターは通常音量を変更しない");
    var overload = new float[] { 32, -16, -4, 2 }; var protect = new StereoPeakLimiter(44100); protect.Process(overload, 2);
    Check(overload.All(x => Math.Abs(x) <= StereoPeakLimiter.Ceiling) && Math.Abs(overload[0] / overload[1] + 2) < .00001, "大きなピークを抑え左右の比率を保持");
    var releaseSignal = Enumerable.Repeat(.2f, 44100 * 2).ToArray(); protect.Process(releaseSignal, 44100);
    Check(releaseSignal[0] < .02f && releaseSignal[^1] > .199f, "音割れ抑制の後に100msで滑らかに音量回復");
    p = new Pattern { Bpm = 300, Bars = 1, MetronomeEnabled = true };
    for (int tick = 0; tick < p.Length; tick += 240) foreach (var instrument in InstrumentCatalog.All) p.Notes.Add(new(Guid.NewGuid(), instrument.Id, tick, 127));
    var dense = Render(p, 44100 * 8, wavKit); float densePeak = dense.Max(x => Math.Abs(x));
    var wholeLimited = dense.ToArray(); new StereoPeakLimiter(44100).Process(wholeLimited, wholeLimited.Length / 2);
    var splitLimited = new float[dense.Length]; var splitLimiter = new StereoPeakLimiter(44100);
    for (int f = 0; f < dense.Length / 2; f += 441)
    {
        int count = Math.Min(441, dense.Length / 2 - f); var chunk = dense.AsSpan(f * 2, count * 2).ToArray();
        splitLimiter.Process(chunk, count); chunk.CopyTo(splitLimited, f * 2);
    }
    Check(wholeLimited.All(x => float.IsFinite(x) && Math.Abs(x) <= StereoPeakLimiter.Ceiling), "BPM300全31音色連打とメトロノームでも出力上限以内");
    Check(wholeLimited.SequenceEqual(splitLimited), "リミッターの効果は音声ブロック分割に依存しない");
    Console.WriteLine($"Dense mix raw peak {densePeak:F4}; protected peak {wholeLimited.Max(x => Math.Abs(x)):F4}");
    var limiterReuse = new float[882]; var allocationLimiter = new StereoPeakLimiter(44100); allocationLimiter.Process(limiterReuse, 441);
    before = GC.GetAllocatedBytesForCurrentThread(); for (int i = 0; i < 100; i++) allocationLimiter.Process(limiterReuse, 441);
    Check(GC.GetAllocatedBytesForCurrentThread() == before, "出力リミッターでヒープ割当なし");
    var atDefaultVolume = dense.ToArray(); new DeviceOutputStage(44100).Process(atDefaultVolume, atDefaultVolume.Length / 2, DeviceOutputStage.DefaultVolume);
    Check(atDefaultVolume.Zip(dense).All(pair => pair.First == pair.Second * .5f), "通常音量では高密度の実音源も波形を変えず50%へ線形減衰");
    Check(atDefaultVolume.Max(x => Math.Abs(x)) < StereoPeakLimiter.Ceiling, "最大強さ・BPM300連打にも出力の余裕を確保");
    var rockKit = recordedKits.Single(kit => kit.Id == "rock");
    var fastRock = new Pattern { Bpm = 190, Bars = 1 };
    foreach(int step in new[]{0,2,4,6,8,10,12,14})
        fastRock.Notes.Add(new(Guid.NewGuid(), Instrument.HiHat, step * 240, 90));
    foreach(int step in new[]{0,3,8,10,14})
        fastRock.Notes.Add(new(Guid.NewGuid(), Instrument.Kick, step * 240, 117));
    fastRock.Notes.Add(new(Guid.NewGuid(), Instrument.Snare, 960, 127));
    for(int tick = 2880; tick < 3840; tick += 60)
        fastRock.Notes.Add(new(Guid.NewGuid(), Instrument.Snare, tick, 127));
    var fastRockMix = Render(fastRock, 44100 * 3, rockKit);
    new DeviceOutputStage(44100).Process(fastRockMix, fastRockMix.Length / 2, DeviceOutputStage.DefaultVolume);
    Check(fastRockMix.All(x => float.IsFinite(x) && Math.Abs(x) <= StereoPeakLimiter.Ceiling),
          "ロックキットの強いスネアを高速で連打しても出力ピークを制限");
    var volumeStage = new DeviceOutputStage(44100); var constant = Enumerable.Repeat(.4f, 2000 * 2).ToArray(); volumeStage.Process(constant, 2000, 0);
    Check(constant[0] > .19f && constant[^1] == 0 && constant.Zip(constant.Skip(2)).All(pair => pair.First >= pair.Second), "音量を下げる時は滑らかに減衰してミュート");
    var raised = Enumerable.Repeat(.4f, 2000 * 2).ToArray(); volumeStage.Process(raised, 2000, 1);
    Check(raised[0] < .001 && Math.Abs(raised[^1] - .4f) < .00001, "音量を上げる時も滑らかに復帰");
    var volumeA = new DeviceOutputStage(44100); var volumeB = new DeviceOutputStage(44100);
    var rampWhole = Enumerable.Repeat(.3f, 4000).ToArray(); var rampParts = rampWhole.ToArray(); volumeA.Process(rampWhole, 2000, .2f);
    for (int startFrame = 0; startFrame < 2000; startFrame += 100) { var part = rampParts.AsSpan(startFrame * 2, 200).ToArray(); volumeB.Process(part, 100, .2f); part.CopyTo(rampParts, startFrame * 2); }
    Check(rampWhole.SequenceEqual(rampParts), "音量のフェードはバッファ境界で途切れない");
    before = GC.GetAllocatedBytesForCurrentThread(); for (int i = 0; i < 100; i++) volumeStage.Process(limiterReuse, 441, .5f);
    Check(GC.GetAllocatedBytesForCurrentThread() == before, "全体音量とピーク抑制の処理でヒープ割当なし");
    if (args.Contains("--device-check"))
    {
        using var deviceAudio = new DrumAudio(wavKit) { Volume = 0 };
        deviceAudio.Publish(p); Thread.Sleep(150); deviceAudio.Play();
        using var stopLoad = new CancellationTokenSource();
        var load = Enumerable.Range(0, Math.Min(2, Math.Max(1, Environment.ProcessorCount - 1))).Select(_ => Task.Run(() => { while (!stopLoad.IsCancellationRequested) Thread.SpinWait(10000); })).ToArray();
        Thread.Sleep(8000); stopLoad.Cancel(); Task.WaitAll(load);
        Check(deviceAudio.Connected && deviceAudio.Playing && deviceAudio.BuffersWritten > 300, "実デバイスへの8秒連続出力がCPU負荷中も継続（消音）");
        Console.WriteLine($"DEVICE: {deviceAudio.BuffersWritten} buffers; underruns {deviceAudio.UnderrunCount}; longest fill {deviceAudio.LongestFillMilliseconds:F3} ms");
        Check(deviceAudio.UnderrunCount == 0, "実デバイスで音声バッファ不足0回");
        deviceAudio.Stop(); Thread.Sleep(120); Check(!deviceAudio.Playing, "通知方式で再生停止が反映");
        deviceAudio.Dispose(); deviceAudio.Dispose(); Check(!deviceAudio.Connected, "通知待ちの音声スレッドとデバイスを終了・二重解放なし");
    }
    if (args.Contains("--render-preview"))
    {
        void WritePreview(string name, float[] audio)
        {
            using var writer = new BinaryWriter(File.Create(Path.Combine(workspace, name)));
            writer.Write("RIFF"u8.ToArray()); writer.Write(36 + audio.Length * 2); writer.Write("WAVEfmt "u8.ToArray());
            writer.Write(16); writer.Write((ushort)1); writer.Write((ushort)2); writer.Write(44100); writer.Write(176400); writer.Write((ushort)4); writer.Write((ushort)16);
            writer.Write("data"u8.ToArray()); writer.Write(audio.Length * 2);
            foreach (float value in audio) writer.Write((short)(Math.Clamp(value, -1, 1) * 32767));
        }
        var previewSource = new DrumRenderSource(wavKit); var previewAudio = new float[44100 * 3 * 5 * 2]; int cursor = 0;
        foreach (var instrument in new[] { Instrument.Clap, Instrument.LowTom, Instrument.LowMiddleTom, Instrument.HighMiddleTom, Instrument.HighTom })
        {
            previewSource.Preview(instrument); var chunk = new float[44100 * 3 * 2]; previewSource.RenderAdd(chunk, 44100 * 3, cursor, false);
            chunk.CopyTo(previewAudio, cursor * 2); cursor += 44100 * 3;
        }
        new DeviceOutputStage(44100).Process(previewAudio, previewAudio.Length / 2, DeviceOutputStage.DefaultVolume); WritePreview("preview-clap-toms.wav", previewAudio);
        var demoAudio = Render(InstrumentCatalog.CreateDemo(), 44100 * 12, wavKit); new DeviceOutputStage(44100).Process(demoAudio, demoAudio.Length / 2, DeviceOutputStage.DefaultVolume); WritePreview("preview-13tracks.wav", demoAudio);
    }
}
finally
{
    string resolved = Path.GetFullPath(dir);
    if (!resolved.StartsWith(testRoot.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) || !Path.GetFileName(resolved).StartsWith("DrumEditorTests-", StringComparison.Ordinal)) throw new Exception("Unsafe test cleanup target");
    Directory.Delete(resolved, true);
}
Console.WriteLine($"{passed} checks passed");

