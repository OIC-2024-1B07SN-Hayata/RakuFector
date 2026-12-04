using System.Text.Json;
using System.Text.Json.Nodes;
using DrumEditor.Domain;
namespace DrumEditor.Files;
public static class PatternStore
{
 public const long MaxBytes = 96L * 1024 * 1024;
 public sealed record LoadResult(Pattern Pattern, bool Migrated, bool RemovedSwing = false);
 public static Pattern Load(string path)=>LoadWithMetadata(path).Pattern;
 public static LoadResult LoadWithMetadata(string path)
 {
  if(new FileInfo(path).Length>MaxBytes)throw new InvalidDataException("96MiBを超えるファイルです。");
  return Parse(File.ReadAllText(path));
 }
 internal static LoadResult Parse(string json)
 {
  using var document=JsonDocument.Parse(json);
  string[] required=["schemaVersion","name","bpm","ppq","beatsPerBar","bars","gridDivision","metronomeEnabled","selectedInstrument","fold","tracks","notes"];
  if(document.RootElement.ValueKind!=JsonValueKind.Object||required.Any(key=>!document.RootElement.TryGetProperty(key,out _)))throw new InvalidDataException("パターンに必要な項目がありません。");
  int version=document.RootElement.GetProperty("schemaVersion").GetInt32();
  bool migrated=version is >= 1 and < Pattern.CurrentVersion;
  if(version is 1 or 2)
  {
   var root=JsonNode.Parse(json)!.AsObject();
   void Rename(JsonObject item,string key){if(item[key]?.GetValue<string>()=="Tom")item[key]="HighMiddleTom";else if(item[key]?.GetValue<string>() is "LowTom" or "LowMiddleTom" or "HighMiddleTom" or "HighTom")throw new InvalidDataException("旧版に新しいTom名は使用できません。");}
   Rename(root,"selectedInstrument");
   foreach(string key in new[]{"tracks","notes"})foreach(var item in root[key]!.AsArray())Rename(item!.AsObject(),"instrument");
   json=root.ToJsonString();
  }
  if(version>=4 && (document.RootElement.GetProperty("tracks").ValueKind!=JsonValueKind.Array || document.RootElement.GetProperty("tracks").EnumerateArray().Any(t=>t.ValueKind!=JsonValueKind.Object || !t.TryGetProperty("volumePercent",out var v) || v.ValueKind!=JsonValueKind.Number || !v.TryGetInt32(out int value) || value is <0 or >100)))throw new InvalidDataException("各楽器の音量0～100が必要です。");
  bool removedSwing = false;
  if (version == 5)
  {
   if (!document.RootElement.TryGetProperty("swingPercent", out var swing) ||
       swing.ValueKind != JsonValueKind.Number || !swing.TryGetInt32(out int percent) || percent is < 50 or > 75)
    throw new InvalidDataException("旧版のSwing値が不正です。");
   removedSwing = percent > 50;
  }
  if (version >= 5 && document.RootElement.GetProperty("notes").EnumerateArray().Any(n =>
      !n.TryGetProperty("timingOffsetTick", out var value) || value.ValueKind != JsonValueKind.Number || !value.TryGetInt32(out _)))
   throw new InvalidDataException("音符ごとの微調整値が必要です。");
  if (version >= 6 && !document.RootElement.TryGetProperty("kitId", out _))
   throw new InvalidDataException("基本キットの指定が必要です。");
  var p = JsonSerializer.Deserialize<Pattern>(json, Pattern.JsonOptions) ?? throw new InvalidDataException("空のファイルです。");
  if (p.Notes == null) throw new InvalidDataException("音符一覧がありません。");
  if (removedSwing)
  {
   var invalid = p.Notes.FirstOrDefault(n => n is not null && (Timing.EffectiveTick(p,n) < 0 || Timing.EffectiveTick(p,n) >= p.Length));
   if (invalid != null)
    throw new InvalidDataException($"Swing廃止後の発音位置が範囲外です。楽器: {invalid.Instrument} / 基準位置: {invalid.Tick} tick");
  }
  p.Validate(migrated);
  if (migrated)
  {
   p.Tracks.AddRange(InstrumentCatalog.All.Where(d => !p.Tracks.Any(t => t.Instrument == d.Id)).Select(d => new Track(d.Id, true)));
   p.Tracks = p.Tracks.Select(t => t with { VolumePercent = version < 4 ? 100 : t.VolumePercent, KitId = version < 6 ? null : t.KitId }).ToList();
   if (version < 5) p.Notes = p.Notes.Select(n => n with { TimingOffsetTick = 0 }).ToList();
   if (version < 6) p.KitId = DrumKits.Standard;
   p.SchemaVersion = Pattern.CurrentVersion;
   if(version==9)PhraseArrangement.MigrateExpanded(p);
   if(version==10){int bar=1;foreach(var phrase in p.Phrases){phrase.StartBar=bar;bar+=phrase.Bars;}}
  }
  p.Tracks = p.Tracks.OrderBy(t => t.Instrument).ToList();
  p.Validate();
  p.Phrases = PhraseArrangement.Reconcile(p);
  return new(p, migrated, removedSwing);
 }
  public static void Save(string path,Pattern p) { p.Validate(); string temp=path+"."+Guid.NewGuid()+".tmp"; try { File.WriteAllText(temp,p.Fingerprint(),new System.Text.UTF8Encoding(false)); File.Move(temp,path,true); } finally { if(File.Exists(temp))File.Delete(temp); } }
}
