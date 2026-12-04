using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using DrumEditor.Audio;
using DrumEditor.Controls;
using DrumEditor.Domain;
using DrumEditor.Files;
namespace DrumEditor.Views;
public partial class DrumEditorView
{
    static readonly int[] ZoomValues=[0,10,15,20,25,50,75,100,150,200,300,400];
    int zoomPercent=100;
    SampleKit? preparedKit;
    TextBlock? polishState,zoomLabel;
    bool polishDirty;
    void InitializePolish()
    {
        var toolbar=(Panel)RangeText.Parent;
        void Button(string text,Action action){var b=new Button{Content=text,FontSize=12,Padding=new Thickness(6,2,6,2),Margin=new Thickness(2)};b.Click+=(_,_)=>Safe(action);toolbar.Children.Add(b);}
        // Put the explanatory selection text in the persistent status line to free toolbar space.
        RangeText.Visibility=Visibility.Collapsed;
        Button("−",()=>ZoomAt(-1));zoomLabel=new TextBlock{Text="100%",VerticalAlignment=VerticalAlignment.Center,Width=40};toolbar.Children.Add(zoomLabel);Button("＋",()=>ZoomAt(1));Button("全体",()=>SetZoom(0));
        Button("プリセット",Presets);
        InitializePlaybackFollow(toolbar);
        polishState=new TextBlock{FontSize=11,Margin=new Thickness(12,0,12,0),TextTrimming=TextTrimming.CharacterEllipsis};
        var row=(Grid)Hint.Parent;var line=new DockPanel{LastChildFill=true};Grid.SetRow(line,5);row.Children.Remove(Hint);Hint.Margin=new Thickness(12,2,12,0);DockPanel.SetDock(Hint,Dock.Top);line.Children.Add(Hint);line.Children.Add(polishState);row.Children.Add(line);
        row.RowDefinitions[5].Height=new GridLength(48);
    }
    void AddPolishMenu(ContextMenu menu)
    {
        var dynamics = new MenuItem { Header = "強さ・発音タイミングを調整…" };
        dynamics.Click += (_, _) => Safe(EditNoteDynamics);
        menu.Items.Insert(1, dynamics);
        menu.Opened += (_, _) => dynamics.Visibility =
            ReferenceEquals(menu.PlacementTarget, DrumGrid) && contextNoteId.HasValue
                ? Visibility.Visible : Visibility.Collapsed;

        var presets = new MenuItem { Header = "リズムプリセット" };
        presets.Click += (_, _) => Safe(Presets);
        menu.Items.Add(presets);
    }
    void UpdatePolishStatus()
    {
        if(polishState==null)return;
        if (zoomLabel != null) zoomLabel.Text = fittedStep.HasValue ? "選択" : zoomPercent == 0 ? "全体" : zoomPercent + "%";
        polishState.Text=$"{InstrumentCatalog.Get(P.SelectedInstrument).Name} · 選択{selectedNotes.Count}音 · {RangeText.Text} · {(polishDirty?"未保存":"保存済み")} · {(audio?.WaitingForLoop==true?"次のループで反映":"反映済み")} · {audio?.PhraseStatus}";
    }
    void SetZoom(int value,double? anchor=null)
    {
        double x=anchor??Scroller.ViewportWidth/2,tick=(Scroller.HorizontalOffset+x)/DrumGrid.Step*240;
        PausePlaybackFollow();
        fittedStep = null;
        zoomPercent=value;UpdateLayoutWidths();Scroller.UpdateLayout();Scroller.ScrollToHorizontalOffset(Math.Max(0,tick/240*DrumGrid.Step-x));UpdatePolishStatus();
    }
    double GetFullZoomStep(double verticalBar) =>
        Math.Max(.01, Math.Max(0, Scroller.ActualWidth - verticalBar - 1) / (P.Length / 240d));

    void ZoomAt(int direction, double? anchor = null)
    {
        if (direction < 0 && zoomPercent == 0 && !fittedStep.HasValue) return;

        double step = DrumGrid.Step;
        const double tolerance = .01;
        if (direction > 0)
        {
            int larger = ZoomValues.FirstOrDefault(value => 30 * value / 100d > step + tolerance);
            if (larger > 0) SetZoom(larger, anchor);
            return;
        }

        int smaller = ZoomValues.LastOrDefault(value => value > 0 && 30 * value / 100d < step - tolerance);
        if (smaller > 0) SetZoom(smaller, anchor);
    }
    void EditNoteDynamics()
    {
        var note = P.Notes.FirstOrDefault(n => n.Id == contextNoteId);
        if(note == null) return;
        var form = new OptionsDialog("強さ・発音タイミング") { Owner = Window.GetWindow(this), Height = 360 };
        form.Text(InstrumentCatalog.Get(note.Instrument).Name);
        form.Number("velocity", "強さ（1～127）", note.Velocity, 1, 127);
        form.Number("offset", "発音の微調整tick（−120～120）", note.TimingOffsetTick, -120, 120);
        form.Text("0でグリッドどおり。マイナスで早く、プラスで遅く鳴ります。");
        if(form.ShowDialog() != true) return;

        int bar = note.Tick / (P.BeatsPerBar * 960) + 1;
        int beat = note.Tick / 960 % P.BeatsPerBar + 1;
        Change(p => PolishOperations.EditNote(p, note.Id, bar, beat, note.Tick % 960,
            form.Number("velocity"), form.Number("offset")));
    }
    void TargetedEdit(bool random)
    {
        var form=new OptionsDialog(random?"対象を指定してRandom":"対象を指定してClear"){Owner = Window.GetWindow(this)};
        form.Choice("instrument","対象楽器",["全楽器","選択中の楽器","チェックした楽器","未チェックの楽器"]);form.Choice("range","対象範囲",firstBar>0?["全体","選択小節"]:["全体"]);
        form.Text($"「未チェックの楽器」では、下でチェックした楽器を保護し、チェックしていない楽器だけを{(random?"Random":"Clear")}します。");
        foreach(var d in InstrumentCatalog.All)form.Check(d.Name,d.Name,d.Id==P.SelectedInstrument);
        if(random)form.Number("seed","乱数シード",Random.Shared.Next(),0,int.MaxValue);
        if(form.ShowDialog()!=true)return;
        var instruments=PolishOperations.ResolveInstruments(form.Choice("instrument"),P.SelectedInstrument,InstrumentCatalog.All.Where(d=>form.Check(d.Name)).Select(d=>d.Id).ToHashSet());
        if(instruments.Count==0)throw new InvalidDataException(form.Choice("instrument")==3?"未チェックの楽器がありません。対象にする楽器のチェックを外してください。":"楽器を選択してください。");
        int seed = random ? form.Number("seed") : 0;
        bool selectedOnly = form.Choice("range") == 1;
        Change(p =>
        {
            if(!selectedOnly) PolishOperations.Target(p,instruments,1,p.Bars,random,seed);
            else if(hasContinuousBars) PolishOperations.Target(p,instruments,firstBar,lastBar,random,seed);
            else foreach(int bar in selectedBars)
                PolishOperations.Target(p,instruments,bar,bar,random,(seed ^ bar) & int.MaxValue);
        });
        if(random) Hint.Text = $"Random seed: {seed}";
    }
    void Presets()
    {
        var form = new OptionsDialog("リズムプリセット") { Owner = Window.GetWindow(this) };
        var presets = RhythmPresets.All;
        var presetChoice = form.Choice("preset", "リズムを選択",
            presets.Select(preset => $"{preset.Name} / {preset.Pattern.Bars}小節 / {preset.Bpm} BPM").ToArray());
        var description = form.Text(presets[0].Description);
        bool hasSelection = hasContinuousBars;
        var scope = form.Choice("scope", "適用先",
            [$"全置換（1～{P.Bars}小節）", "範囲指定"], hasSelection ? 1 : 0);
        var from = form.Number("first", "開始小節", hasSelection ? firstBar : 1, 1, P.Bars);
        var to = form.Number("last", "終了小節", hasSelection ? lastBar : Math.Min(5, P.Bars), 1, P.Bars);
        void UpdateRange() => from.IsEnabled = to.IsEnabled = scope.SelectedIndex == 1;
        scope.SelectionChanged += (_, _) => UpdateRange();
        UpdateRange();
        var tempo = form.Check("tempo", "プリセットの推奨BPMも適用");
        void UpdatePreset()
        {
            if(presetChoice.SelectedItem == null) return;
            var selected = presets[presetChoice.SelectedIndex];
            description.Text = selected.Description;
            tempo.Content = $"推奨BPM（{selected.Bpm}）も適用";
        }
        presetChoice.SelectionChanged += (_, _) => UpdatePreset();
        UpdatePreset();

        DrumAudio? preview = null;
        form.Action("試聴", () =>
        {
            if(IsPlaying) throw new InvalidDataException("停止してから試聴してください。");
            if(preparedKit == null) throw new InvalidDataException("音源を準備してください。");
            preview?.Dispose();
            var selected = presets[presetChoice.SelectedIndex];
            var data = new Pattern { Bars = selected.Pattern.Bars, BeatsPerBar = P.BeatsPerBar, Bpm = P.Bpm, Tracks = [..P.Tracks] };
            RhythmPresets.Apply(data, selected, null, null, tempo.IsChecked == true);
            preview = new DrumAudio(preparedKit) { Volume = (float)(OutputVolume.Value / 100) };
            preview.Publish(data);
            preview.Play();
        });
        form.Action("試聴停止", () => { preview?.Dispose(); preview = null; });

        bool accepted;
        try { accepted = form.ShowDialog() == true; }
        finally { preview?.Dispose(); }
        if(!accepted) return;
        if(IsPlaying) throw new InvalidDataException("停止してから適用してください。");

        var preset = presets[presetChoice.SelectedIndex];
        bool partial = scope.SelectedIndex == 1;
        int first = partial ? form.Number("first") : 1;
        int last = partial ? form.Number("last") : P.Bars;
        if(last < first) throw new InvalidDataException("終了小節は開始小節以降を指定してください。");
        Change(p => RhythmPresets.Apply(p, preset, first, last, tempo.IsChecked == true));
    }
    void ChooseExport()
    {
        if(busy)return;var form=new ExportFormatDialog{Owner = Window.GetWindow(this)};if(form.ShowDialog()!=true)return;if(form.SelectedFormat==ExportFormat.Midi)ExportMidiFolder();else if(form.SelectedFormat==ExportFormat.Wav)ExportWav();
    }
    async void ExportWav()
    {
        if(busy)return;if(IsPlaying){Hint.Text="停止してからWAVを書き出してください。";return;}if(preparedKit==null){Hint.Text="音源を準備してください。";return;}
        var form=new OptionsDialog("WAV書き出し"){Owner = Window.GetWindow(this)};form.Text("44.1kHz / 16bit / stereo　Mute・Solo・楽器音量・全体音量を反映します。");form.Choice("range","出力範囲",hasContinuousBars?["全体","選択小節"]:["全体"]);form.Number("repeat","繰り返し回数",1,1,16);form.Check("tail","末尾の残音を含める",true);form.Check("metro","メトロノームを含める");if(form.ShowDialog()!=true)return;
        var dialog=new SaveFileDialog{Filter="WAV音声|*.wav",FileName=Files.MidiFolder.SuggestedName(P.Name).Replace(".mid",".wav")};if(dialog.ShowDialog(Window.GetWindow(this))!=true)return;
        var data=P.Copy();var options=new WavOptions(form.Choice("range")==1?firstBar:1,form.Choice("range")==1?lastBar:P.Bars,form.Number("repeat"),form.Check("tail"),form.Check("metro"),solo,(float)(OutputVolume.Value/100));
        try{WavExporter.Frames(data,preparedKit,options);}catch(Exception ex){MessageBox.Show(Window.GetWindow(this),ex.Message,"WAV出力設定");return;}
        using var cancel=new CancellationTokenSource();var panel=new StackPanel{Margin=new Thickness(20)};var progress=new ProgressBar{Minimum=0,Maximum=1,Height=24};panel.Children.Add(progress);var stop=new Button{Content="キャンセル"};stop.Click+=(_,_)=>cancel.Cancel();panel.Children.Add(stop);var status=new Window{Title="WAV書き出し中",Width=400,Height=160,Owner = Window.GetWindow(this),Content=panel,WindowStartupLocation=WindowStartupLocation.CenterOwner};DialogTheme.Apply(status);status.Closing+=(_,_)=>cancel.Cancel();
        busy=true;IsEnabled=false;UpdateTransport();status.Show();try{await Task.Run(()=>WavExporter.Save(dialog.FileName,data,preparedKit,options,cancel.Token,new Progress<double>(v=>Dispatcher.InvokeAsync(()=>progress.Value=v))));Hint.Text="WAVを書き出しました。";}catch(OperationCanceledException){Hint.Text="WAV書き出しを取り消しました。";}catch(Exception ex){MessageBox.Show(status,ex.Message,"WAV出力失敗");}finally{status.Close();busy=false;IsEnabled=true;UpdateTransport();}
    }
}
