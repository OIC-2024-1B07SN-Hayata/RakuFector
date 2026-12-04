using System.Windows;
using DrumEditor.Controls;
using DrumEditor.Domain;

namespace DrumEditor.Views;

public partial class DrumEditorView
{
    void OpenPhrases(object sender, RoutedEventArgs e) => Safe(EditPhrases);

    void EditPhrases()
    {
        if (IsPlaying || busy || preparingAudio) { Hint.Text = "停止してからフレーズを編集してください。"; return; }
        int first = firstBar > 0 ? firstBar : 1;
        int last = hasContinuousBars ? lastBar : firstBar > 0 ? firstBar : P.Bars;
        var source = P.Copy();
        source.Phrases=PhraseArrangement.Reconcile(source);
        var dialog = new PhraseDialog(source, (start, end, name) => PhraseArrangement.Capture(source, start, end, name),
            "現在のグリッドから小節範囲を指定して登録できます。", first, last) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        var compiled = PhraseArrangement.Compile(P, dialog.Phrases);

        Change(p => p.Phrases = compiled.Phrases);
        ResetRange();
        SetSelected(null);
        Refresh();
        Hint.Text = "反復回数を設定しました。再生バーがフレーズ先頭へ戻って繰り返します。";
    }

    void ChooseGenreKit(object sender, RoutedEventArgs e) => Safe(EditGenreKit);

    void EditGenreKit()
    {
        if (IsPlaying || busy || preparingAudio) { Hint.Text = "停止してからキットを変更してください。"; return; }
        var kits = DrumKits.All.ToArray();
        int selected = Array.FindIndex(kits, k => k.Id == P.KitId);
        var dialog = new OptionsDialog("ドラムキット") { Owner = Window.GetWindow(this) };
        dialog.Text("ロック・ジャズ・ポップスは、それぞれ別の生ドラム録音を使用します。");
        dialog.Choice("kit", "キット", kits.Select(k => k.Name).ToArray(), Math.Max(0,selected));
        var sample = new Pattern { KitId = kits[Math.Max(0,selected)].Id };
        dialog.Choice("instrument", "試聴する楽器", InstrumentCatalog.All.Select(d => d.Name).ToArray(), (int)P.SelectedInstrument);
        dialog.Action("試聴", () =>
        {
            if (audio?.Connected != true) throw new InvalidDataException("音声デバイスが準備できていません。");
            sample.KitId = kits[dialog.Choice("kit")].Id;
            audio.Preview((Instrument)dialog.Choice("instrument"), ResolveKit(sample,loadedKits));
        });
        if (dialog.ShowDialog() != true) return;
        sample.KitId = kits[dialog.Choice("kit")].Id;
        ResolveKit(sample, loadedKits);
        Change(p => { p.KitId = sample.KitId; p.Tracks = p.Tracks.Select(t => t with { KitId = null }).ToList(); });
        Hint.Text = $"キット：{kits[dialog.Choice("kit")].Name}";
    }
}
