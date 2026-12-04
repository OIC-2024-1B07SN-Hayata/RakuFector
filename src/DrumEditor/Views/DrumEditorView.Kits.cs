using DrumEditor.Audio;

using DrumEditor.Domain;

namespace DrumEditor.Views;

public partial class DrumEditorView
{
    readonly string kitRoot = System.IO.Path.Combine(AppContext.BaseDirectory, "Assets", "Drums");
    string? preparedSelection;
    readonly Dictionary<string, SampleKit> loadedKits = new(StringComparer.Ordinal);

    static string SelectionKey(Pattern p) => p.KitId + ":" + string.Join(",", p.Tracks.Select(t => t.KitId));

    SampleKit ResolveKit(Pattern pattern, Dictionary<string, SampleKit> cache)
    {
        SampleKit Load(string id)
        {
            if (!DrumKits.ValidId(id) || !DrumKits.All.Any(k => k.Id == id))
                throw new InvalidDataException($"音源「{id}」がありません。配布フォルダー内のAssets/Drumsを確認してください。");
            if (cache.TryGetValue(id, out var existing)) return existing;
            try { return cache[id] = SampleKitLoader.Load(System.IO.Path.Combine(kitRoot, id)); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or System.Text.Json.JsonException)
            { throw new InvalidDataException($"音源「{id}」を読み込めません。{ex.Message}", ex); }
        }

        var basic = Load(pattern.KitId);
        var samples = pattern.Tracks.OrderBy(t => t.Instrument)
            .Select(t => (t.KitId == null ? basic : Load(t.KitId)).Samples[(int)t.Instrument]).ToArray();
        return new SampleKit(pattern.KitId, basic.SampleRate, samples);
    }

    void SyncSelectedKit()
    {
        string key = SelectionKey(P);
        if (key == preparedSelection || preparingAudio) return;
        if (audio == null && preparedSelection == null) return;
        preparedSelection = key;
        try
        {
            var kit = ResolveKit(P, loadedKits);
            if (audio?.Connected != true) { _ = PrepareAudio(); return; }
            audio.SetKit(kit);
            preparedKit = kit;
            audioError = "";
        }
        catch (InvalidDataException ex)
        {
            preparedKit = null;
            audioError = ex.Message;
            Hint.Text = ex.Message;
        }
    }
}
