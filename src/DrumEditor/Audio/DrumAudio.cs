using DrumEditor.Domain;
namespace DrumEditor.Audio;
// RenderAdd is independent of waveOut; a shared host can supply its own continuous frame clock.
public sealed class DrumRenderSource
{
 public const int SampleRate=44100;
 sealed class Voice { public float[] Samples=[]; public int Position; public float Gain; public Instrument Instrument; public int Fade,FadeTotal; public float[] Tail=[]; public int TailPosition,TailFrames;public float TailGain; public Instrument TailInstrument; }
 readonly Voice[] voices=Enumerable.Range(0,64).Select(_=>new Voice()).ToArray();
 SampleKit kit;
 public void SetKit(SampleKit replacement) => kit = replacement;
 public int Rate=>kit.SampleRate;
 readonly int shortFade,longFade;
 readonly float[] click;
 public DrumRenderSource(SampleKit kit)
 {
  if(kit.Samples.Length!=InstrumentCatalog.Count||kit.Samples.Any(s=>s is null||s.Stereo.Length==0||s.Stereo.Length%2!=0))throw new InvalidDataException($"{InstrumentCatalog.Count}音色の準備済みPCMが必要です。");
  this.kit=kit;shortFade=Math.Max(1,(int)Math.Round(Rate*.002));longFade=Math.Max(1,(int)Math.Round(Rate*.005));
  click=new float[(int)(Rate*.05)*2];for(int i=0;i<click.Length/2;i++){float v=(float)(Math.Sin(i*2*Math.PI*1500/Rate)*Math.Exp(-i/(Rate*.0068))*0.3);click[i*2]=click[i*2+1]=v;}
 }
 sealed record RenderSegment(PlaybackSegment Range,int First,int Last,string Status);
 sealed record Snapshot(Pattern Pattern,Note[] Notes,int Start,int End,long Revision,RenderSegment[] Segments,int Length);
 static Snapshot CreateSnapshot(Pattern pattern,int start,int end,long version)
 {
  var notes=pattern.Notes.Where(n=>n.Tick>=start&&n.Tick<end)
      .Select(n=>n with {Tick=Timing.EffectiveTick(pattern,n),TimingOffsetTick=0})
      .OrderBy(n=>n.Tick).ThenBy(n=>n.Instrument).ToArray();
  int Index(int tick)
  {
   int low=0,high=notes.Length;
   while(low<high){int middle=(low+high)/2;if(notes[middle].Tick<tick)low=middle+1;else high=middle;}
   return low;
  }
  var plan=new PlaybackPlan(pattern,start,end);
  var segments=plan.Segments.Select(range=>new RenderSegment(range,Index(range.Start),Index(range.End),
      range.Name.Length==0?"":$"{range.Name} · {range.Repetition}/{range.Repeats}回")).ToArray();
  return new(pattern,notes,start,end,version,segments,plan.Length);
 }
 Pattern active=new();
 Snapshot pending=CreateSnapshot(new Pattern(),0,11520,0);
 double origin;
 int noteIndex,beatIndex,segmentIndex;
 Note[] events=[];
 RenderSegment[] segments=[];
 int rangeStart,rangeEnd=11520;
 double positionTick;
 public double PositionTick=>Volatile.Read(ref positionTick);
 public string PhraseStatus { get; private set; } = "";
 void Adopt(Snapshot snapshot)
 {
  active=snapshot.Pattern;events=snapshot.Notes;segments=snapshot.Segments;
  rangeStart=snapshot.Start;rangeEnd=snapshot.End;
  Volatile.Write(ref AppliedRevision,snapshot.Revision);
 }
 void SelectSegment(int index,int? tick=null)
 {
  segmentIndex=index;
  var segment=segments[index];
  int start=tick??segment.Range.Start;
  noteIndex=segment.First;
  while(noteIndex<segment.Last&&events[noteIndex].Tick<start)noteIndex++;
  beatIndex=(start+959)/960;
  PhraseStatus=segment.Status;
 }
 long countOrigin;
 double countFramesPerBeat;
 int countLength, nextCountBeat, countInBeat;
 public int CountInBeat => Volatile.Read(ref countInBeat);
 readonly float[] trackGains=Enumerable.Repeat(1f,InstrumentCatalog.Count).ToArray();
 float[] volumeTargets=Enumerable.Repeat(1f,InstrumentCatalog.Count).ToArray();
 public void SetTrackVolumes(Pattern p){var targets=new float[InstrumentCatalog.Count];foreach(var t in p.Tracks)targets[(int)t.Instrument]=t.VolumePercent/100f;Volatile.Write(ref volumeTargets,targets);}
 public int EnabledMask=InstrumentCatalog.EnabledMask,SoloMask;public volatile bool Metronome;
 // Mix levels of the drum tracks and the metronome click (0–1); changes are ramped over 20 ms like the track volumes.
 float drumGainTarget=1,metronomeGainTarget=1,drumGain=1,metronomeGain=1;
 public float DrumGain{get=>Volatile.Read(ref drumGainTarget);set=>Volatile.Write(ref drumGainTarget,CheckGain(value));}
 public float MetronomeGain{get=>Volatile.Read(ref metronomeGainTarget);set=>Volatile.Write(ref metronomeGainTarget,CheckGain(value));}
 static float CheckGain(float value)=>float.IsFinite(value)&&value>=0&&value<=1?value:throw new ArgumentOutOfRangeException(nameof(value));
 float Ramp(float current,float target)=>current+Math.Clamp(target-current,-1f/(Rate*.02f),1f/(Rate*.02f));
 public long PositionFrames;
 long revision; public long AppliedRevision;
 public long Publish(Pattern p,int startTick=0,int? endTick=null)
 {
  var copy=p.Copy();int end=endTick??p.Length;
  if(startTick<0||end>p.Length||startTick>=end||startTick%(p.BeatsPerBar*960)!=0||end%(p.BeatsPerBar*960)!=0)
   throw new InvalidDataException("ループ範囲が不正です。");
  SetTrackVolumes(p);
  long version=Interlocked.Increment(ref revision);
  Volatile.Write(ref pending,CreateSnapshot(copy,startTick,end,version));
  return version;
 }
 long musicStart;
 int initialTick;
 public void Start(long frame, bool countIn = false, int? startTick = null)
 {
  var snapshot=Volatile.Read(ref pending);
  Adopt(snapshot);
  initialTick=Math.Clamp(startTick??rangeStart,rangeStart,rangeEnd-1);
  countLength=countIn?active.BeatsPerBar:0;countOrigin=frame;
  countFramesPerBeat=60d*Rate/active.Bpm;nextCountBeat=0;
  Volatile.Write(ref countInBeat,countIn?1:0);
  musicStart=CountFrame(countLength);
  int selected=Array.FindIndex(segments,s=>initialTick>=s.Range.Start&&initialTick<s.Range.End);
  SelectSegment(Math.Max(0,selected),initialTick);
  var segment=segments[segmentIndex].Range;
  origin=musicStart-(segment.Offset+initialTick-segment.Start)*60d*Rate/(active.Bpm*960d);
  PositionFrames=0;
  Volatile.Write(ref positionTick,(double)initialTick);
  var targets=Volatile.Read(ref volumeTargets);
  for(int i=0;i<trackGains.Length;i++)trackGains[i]=targets[i];
  drumGain=DrumGain;metronomeGain=MetronomeGain;
  foreach(var v in voices){v.Position=v.Samples.Length;v.TailFrames=0;}
 }
 long CountFrame(int beat) => countOrigin + (long)Math.Round(beat * countFramesPerBeat, MidpointRounding.AwayFromZero);
 void TriggerClick(bool accent)
 {
  foreach (var voice in voices)
  {
   if (voice.Position < voice.Samples.Length / 2) continue;
   voice.Samples=click;voice.Position=0;voice.Gain=accent?1:.55f;
   voice.Instrument=(Instrument)InstrumentCatalog.Count;voice.Fade=0;
   break;
  }
 }
 long EventFrame(int tick)
 {
  var segment=segments[segmentIndex].Range;
  return (long)Math.Round(origin+(segment.Offset+(double)tick-segment.Start)*60*Rate/(active.Bpm*960d),MidpointRounding.AwayFromZero);
 }
 public void Preview(Instrument instrument, SampleKit? previewKit = null)=>Trigger(instrument,100,previewKit);
 void Trigger(Instrument inst,int velocity, SampleKit? previewKit = null)
 {
  if(inst==Instrument.HiHat)foreach(var v in voices)if(v.Instrument==Instrument.OpenHH&&v.Position<v.Samples.Length/2)v.Fade=v.FadeTotal=shortFade;
  Voice voice=voices[0];double lowest=double.MaxValue;foreach(var candidate in voices){if(candidate.Position>=candidate.Samples.Length/2){voice=candidate;break;}int index=candidate.Position*2;double level=candidate.Gain*Math.Max(Math.Abs(candidate.Samples[index]),Math.Abs(candidate.Samples[index+1]));if(level<lowest){lowest=level;voice=candidate;}}
  if(voice.Position<voice.Samples.Length/2){voice.Tail=voice.Samples;voice.TailPosition=voice.Position;voice.TailGain=voice.Gain;voice.TailInstrument=voice.Instrument;voice.TailFrames=shortFade;}
  var sample=(previewKit ?? kit).Samples[(int)inst];voice.Samples=sample.Stereo;voice.Position=0;voice.Gain=velocity/127f*0.5f*sample.Gain;voice.Instrument=inst;voice.Fade=0;
 }
 public void RenderAdd(float[] output,int frames,long start,bool playing)
 {
  for(int f=0;f<frames;f++)
  {
   long frame=start+f;
   var targets=Volatile.Read(ref volumeTargets);for(int i=0;i<trackGains.Length;i++){float difference=targets[i]-trackGains[i];trackGains[i]+=Math.Clamp(difference,-1f/(Rate*.02f),1f/(Rate*.02f));}
   drumGain=Ramp(drumGain,Volatile.Read(ref drumGainTarget));
   metronomeGain=Ramp(metronomeGain,Volatile.Read(ref metronomeGainTarget));
   if (playing && frame < musicStart && nextCountBeat < countLength && frame >= CountFrame(nextCountBeat))
   {
    TriggerClick(nextCountBeat == 0);
    Volatile.Write(ref countInBeat, ++nextCountBeat);
   }
   if(playing && frame >= musicStart)
   {
    if(countInBeat!=0)Volatile.Write(ref countInBeat,0);
    while(frame>=EventFrame(segments[segmentIndex].Range.End))
    {
     if(segmentIndex+1<segments.Length)SelectSegment(segmentIndex+1);
     else
     {
      var last=segments[segmentIndex].Range;
      double boundary=origin+(last.Offset+(double)last.Length)*60*Rate/(active.Bpm*960d);
      Adopt(Volatile.Read(ref pending));
      origin=boundary;
      SelectSegment(0);
     }
    }
    int mask=Volatile.Read(ref EnabledMask),solo=Volatile.Read(ref SoloMask);if(solo!=0)mask&=solo;
    while(noteIndex<segments[segmentIndex].Last&&EventFrame(events[noteIndex].Tick)<=frame){var n=events[noteIndex++];bool closed=false;if(n.Instrument==Instrument.OpenHH&&(mask&4)!=0){for(int j=noteIndex-2;j>=0&&events[j].Tick==n.Tick;j--)if(events[j].Instrument==Instrument.HiHat){closed=true;break;}}if(!closed&&(mask&(1<<(int)n.Instrument))!=0)Trigger(n.Instrument,n.Velocity);}
    while(beatIndex<segments[segmentIndex].Range.End/960&&EventFrame(beatIndex*960)<=frame){if(Metronome)TriggerClick(beatIndex%active.BeatsPerBar==0);beatIndex++;}
    PositionFrames=frame-EventFrame(segments[segmentIndex].Range.Start);
    Volatile.Write(ref positionTick,segments[segmentIndex].Range.Start+PositionFrames*active.Bpm*960d/(60*Rate));
    foreach(var v in voices)if((int)v.Instrument<InstrumentCatalog.Count&&(mask&(1<<(int)v.Instrument))==0&&v.Position<v.Samples.Length/2&&v.Fade==0)v.Fade=v.FadeTotal=longFade;
   }
   float left=0,right=0;foreach(var v in voices){if(v.TailFrames>0&&v.TailPosition<v.Tail.Length/2){float tailGain=v.TailGain*v.TailFrames/(float)shortFade*((int)v.TailInstrument<InstrumentCatalog.Count?trackGains[(int)v.TailInstrument]*drumGain:metronomeGain);left+=v.Tail[v.TailPosition*2]*tailGain;right+=v.Tail[v.TailPosition*2+1]*tailGain;v.TailPosition++;v.TailFrames--;}if(v.Position>=v.Samples.Length/2)continue;float gain=v.Gain*((int)v.Instrument<InstrumentCatalog.Count?trackGains[(int)v.Instrument]*drumGain:metronomeGain);if(v.Fade>0){gain*=v.Fade/(float)v.FadeTotal;if(--v.Fade==0){v.Position=v.Samples.Length;continue;}}left+=v.Samples[v.Position*2]*gain;right+=v.Samples[v.Position*2+1]*gain;v.Position++;}output[f*2]+=left;output[f*2+1]+=right;
  }
 }
 public void FadeStop(){Volatile.Write(ref countInBeat,0);foreach(var v in voices){if(v.Position<v.Samples.Length/2)v.Fade=v.FadeTotal=longFade;v.TailFrames=0;}PositionFrames=0;Volatile.Write(ref positionTick,0);PhraseStatus="";}
}
