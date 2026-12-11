using System.Text.Json;
using DrumEditor.Domain;
namespace DrumEditor.Files;
public sealed record RecoveryRecord(int FormatVersion,string Session,DateTime SavedUtc,string? OriginalPath,Pattern Pattern, bool RemovedSwing = false);
public static class RecoveryStore
{
    public static string DefaultDirectory=>Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),"DrumEditor","Recovery");
    public static void Save(string directory,string session,string? path,Pattern pattern)
    {
        if(!Guid.TryParseExact(session,"N",out _))throw new InvalidDataException("セッションが不正です。");
        pattern.Validate();Directory.CreateDirectory(directory);string name=Path.Combine(directory,session+"-"+Guid.NewGuid().ToString("N")+".json");string temp=name+".tmp";
        try{File.WriteAllText(temp,JsonSerializer.Serialize(new RecoveryRecord(1,session,DateTime.UtcNow,path,pattern),Pattern.JsonOptions));File.Move(temp,name);foreach(var old in Directory.GetFiles(directory,session+"-*.json").OrderByDescending(File.GetLastWriteTimeUtc).Skip(3))File.Delete(old);}finally{if(File.Exists(temp))File.Delete(temp);}
    }

    public static RecoveryRecord Load(string path)
    {
        if (new FileInfo(path).Length > PatternStore.MaxBytes)
            throw new InvalidDataException("復旧ファイルが大きすぎます。");
        using var document = JsonDocument.Parse(File.ReadAllText(path));
        var record = document.RootElement.Deserialize<RecoveryRecord>(Pattern.JsonOptions);
        if (record is null || record.Pattern is null || record.FormatVersion != 1 ||
            !Guid.TryParseExact(record.Session, "N", out _))
            throw new InvalidDataException("復旧ファイルの形式が不正です。");
        var migrated = PatternStore.Parse(document.RootElement.GetProperty("pattern").GetRawText());
        return record with { Pattern = migrated.Pattern, RemovedSwing = migrated.RemovedSwing };
    }

    public static RecoveryRecord[] List(string directory)
    {
        if (!Directory.Exists(directory)) return [];
        var records = new List<RecoveryRecord>();
        foreach (string path in Directory.GetFiles(directory, "*.json"))
        {
            try
            {
                var record = Load(path);
                string active = Path.Combine(directory, record.Session + ".active");
                if (File.Exists(active))
                {
                    using var probe = new FileStream(active, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                }
                records.Add(record);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException or ArgumentException or KeyNotFoundException or InvalidOperationException)
            {
                // An unreadable or active session should not hide the other recovery files.
            }
        }
        return records.OrderByDescending(r => r.SavedUtc).ToArray();
    }
    public static void Clear(string directory,string session)
    {
        if(!Guid.TryParseExact(session,"N",out _))throw new InvalidDataException("セッションが不正です。");if(Directory.Exists(directory))foreach(string file in Directory.GetFiles(directory,session+"-*.json"))File.Delete(file);
    }
}
