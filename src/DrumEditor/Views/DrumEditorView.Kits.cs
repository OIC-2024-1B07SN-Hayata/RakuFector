using DrumEditor.Controls;
using System.Windows.Controls;
using System.Windows;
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

    DockPanel CreateTrackKitHeader(Button title, Instrument instrument)
    {
        var track = P.Tracks.First(t => t.Instrument == instrument);
        var kit = new Button
        {
            Content = "キット", Height = 24, Padding = new Thickness(4, 0, 4, 0),
            ToolTip = track.KitId is null
                ? "トラックのキット：基本キットに従う"
                : $"トラックのキット：{DrumKits.All.FirstOrDefault(k => k.Id == track.KitId).Name ?? track.KitId}"
        };
        kit.Click += (_, _) => Safe(() => EditTrackKit(instrument));
        var header = new DockPanel { Margin = new Thickness(0, 0, 0, 2) };
        title.Margin = new Thickness(0);
        DockPanel.SetDock(kit, Dock.Right);
        header.Children.Add(kit);
        header.Children.Add(title);
        return header;
    }

    void EditTrackKit(Instrument instrument)
    {
        if (IsPlaying || busy || preparingAudio)
        {
            Hint.Text = "停止してからトラックのキットを変更してください。";
            return;
        }

        string?[] ids = [null, .. DrumKits.All.Select(k => k.Id)];
        string[] names = ["基本キットに従う", .. DrumKits.All.Select(k => k.Name)];
        int index = P.Tracks.FindIndex(t => t.Instrument == instrument);
        string? previous = P.Tracks[index].KitId;
        string name = InstrumentCatalog.Get(instrument).Name;
        var dialog = new OptionsDialog($"トラックのキット · {name}") { Owner = Window.GetWindow(this) };
        dialog.Choice("kit", "使用するキット", names, Math.Max(0, Array.IndexOf(ids, previous)));
        if (dialog.ShowDialog() != true) return;

        string? selected = ids[dialog.Choice("kit")];
        if (selected == previous) return;
        var candidate = P.Copy();
        candidate.Tracks[index] = candidate.Tracks[index] with { KitId = selected };
        ResolveKit(candidate, loadedKits);
        Change(p => p.Tracks[index] = candidate.Tracks[index]);
        Hint.Text = $"{name}のキット：{names[dialog.Choice("kit")]}";
    }
}

