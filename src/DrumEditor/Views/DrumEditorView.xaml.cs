using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using Microsoft.Win32;
using DrumEditor.Domain;
using DrumEditor.Files;
using DrumEditor.Audio;
using DrumEditor.Controls;
namespace DrumEditor.Views;

public partial class DrumEditorView : UserControl
{
    readonly Editor editor = new();
    Pattern P => editor.Pattern;
    DrumAudio? audio;
    int solo;
    string? path, suggestedSaveName, midiFolder;
    string baseline;
    string audioError = "";
    bool refreshing, busy, preparingAudio, requestedPlay, syncingScroll;
    readonly bool snapshot = false;
    readonly List<double> taps = [];
    double? lastTap;
    readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(33) };

    Brush Accent => (Brush)FindResource("Accent");
    static Brush Brush(string color) => new SolidColorBrush((Color)ColorConverter.ConvertFromString(color));
    bool countInEnabled = true;
    bool stopPending;
    bool IsPlaying => !stopPending && (requestedPlay || audio?.Playing == true);

    public DrumEditorView()
    {
        InitializeComponent(); Division.ItemsSource=GridTiming.Labels; Tracks.Columns = InstrumentCatalog.Count; baseline = P.EditFingerprint();
        for (int meter = 3; meter <= 6; meter++)
        {
            int value = meter; var button = new Button { Content = $"{meter}/4", Tag = meter, Width = 39, Height = 40, Padding = new Thickness(0), FontSize = 13, Margin = new Thickness(2, 0, 2, 0) };
            button.Click += (_, _) => ChangeMeter(value); Meters.Children.Add(button);
        }
        BuildNavigation();
        DrumGrid.Add += (instrument, tick) => Change(p =>
        {
            p.SelectedInstrument = instrument;
            var existing = p.Notes.FirstOrDefault(n => n.Instrument == instrument && n.Tick == tick);
            if (existing != null) { SelectNote(existing.Id); return; }
            var note = new Note(Guid.NewGuid(), instrument, tick, 100); p.Notes.Add(note); SetSelected(note.Id);
        });
        DrumGrid.DeleteNote += id => Change(p => p.Notes.RemoveAll(n => n.Id == id));
        DrumGrid.Select += SelectNote; VelocityGrid.Select += SelectNote;
        DrumGrid.Move += (id, tick) => Change(p =>
        {
            int index = p.Notes.FindIndex(n => n.Id == id);
            if (index >= 0 && !p.Notes.Any(n => n.Id != id && n.Instrument == p.Notes[index].Instrument && n.Tick == tick))
                p.Notes[index] = p.Notes[index] with { Tick = tick };
        });
        VelocityGrid.Velocity += (id, velocity) => Change(p =>
        {
            int index = p.Notes.FindIndex(n => n.Id == id);
            if (index >= 0) p.Notes[index] = p.Notes[index] with { Velocity = velocity };
        });
        InitializeAdvancedEditing(); InitializeTrackpad(); InitializePolish(); BuildContextMenu(); Refresh();
        timer.Tick += (_, _) =>
        {
            if (requestedPlay && (audio?.Playing == true || audio?.Connected != true)) requestedPlay = false;
            if(IsPlaying && !requestedPlay) playheadTick=(int)(audio?.Tick??playheadTick);
            TrackPlaybackPosition();
            foreach (var grid in Grids()) { grid.Playing = IsPlaying; grid.PlayTick = playheadTick; grid.InvalidateVisual(); }
            UpdateTransport();
        };
        timer.Start();
        IsVisibleChanged += (_, e) =>
        {
            if (e.NewValue is true) QueueEditorFocus();
        };
        Loaded += async (_, _) =>
        {
            QueueEditorFocus();
            if (audio is null && !preparingAudio) await PrepareAudio();
        };
    }
    void QueueEditorFocus()
    {
        // Navigation buttons can retain focus until the page switch has finished.
        _ = Dispatcher.InvokeAsync(() =>
        {
            if (!disposed && IsLoaded && IsVisible && !IsKeyboardFocusWithin &&
                Window.GetWindow(this) is { IsActive: true })
                Keyboard.Focus(this);
        }, DispatcherPriority.Input);
    }

    IEnumerable<DrumGrid> Grids() => [DrumGrid, BeatRuler, VelocityGrid];
    void BuildNavigation()
    {
        string[] labels = ["エフェクト", "チューナー", "コード検出", "ドラム編集", "フットスイッチ\n設定"];
        for (int i = 0; i < labels.Length; i++)
        {
            int index = i;
            var panel = new StackPanel { HorizontalAlignment = HorizontalAlignment.Center };
            panel.Children.Add(new NavigationIcon { Kind = i, Width = 40, Height = 38, Stroke = i == 3 ? Accent : Brush("#7D8692"), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 12, 0, 20) });
            panel.Children.Add(new TextBlock { Text = labels[i], TextAlignment = TextAlignment.Center, FontSize = 14, Foreground = i == 3 ? Brush("#CDD2DA") : Brush("#7D8692") });
            var button = new Button { Content = panel, Height = 134, Margin = new Thickness(0), Padding = new Thickness(0), Background = i == 3 ? Brush("#0D0F12") : Brushes.Transparent, BorderThickness = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Center };
            button.Click += (_, _) => NavigationRequested?.Invoke(new[] { "Tone", "Tuner", "Chord", "Drum", "Footswitch" }[index]);
            Navigation.Children.Add(button);
        }
    }
    void BuildContextMenu()
    {
        var menu = new ContextMenu();
        AddNoteRollMenu(menu);
        void Item(string label, Action action) { var item = new MenuItem { Header = label }; item.Click += (_, _) => Safe(action); menu.Items.Add(item); }
        Item("選択音符を削除   Delete", Delete); Item("元に戻す   Ctrl+Z", Undo); Item("やり直し   Ctrl+Y", Redo);
        menu.Items.Add(new Separator());
        Item("新規パターン", () => NewPattern(false)); Item("写真のデモパターンを開く", () => NewPattern(true));
        Item("保存   Ctrl+S", () => _ = Save(false)); Item("名前を付けて保存   Ctrl+Shift+S", () => _ = Save(true));
        Item("開く   Ctrl+O", () => Open(false));
        Item("自動復旧データを開く…", OpenRecovery);
        Item("MIDIフォルダーから読み込み", () => OpenMidiFolder()); Item("書き出し（MIDI / WAV）", ChooseExport);
        menu.Items.Add(new Separator()); Item("音源を再読み込み", () => _ = PrepareAudio());
        AddAdvancedMenu(menu); AddPolishMenu(menu);
        Item("操作ヘルプ   F1", ShowShortcutHelp);
        DrumGrid.ContextMenu = menu; VelocityGrid.ContextMenu = menu; RollArea.ContextMenu = menu;
    }
    async Task PrepareAudio()
    {
        if (preparingAudio || busy) return;
        if (IsPlaying) { MessageBox.Show(Window.GetWindow(this), "音源を再読み込みする前に停止してください。"); return; }
        preparingAudio = true; audioError = ""; UpdateTransport();
        try
        {
            var selection = P.Copy();
            var reloaded = new Dictionary<string, SampleKit>(StringComparer.Ordinal);
            var kit = await Task.Run(() => ResolveKit(selection, reloaded));
            loadedKits.Clear();
            foreach (var entry in reloaded) loadedKits.Add(entry.Key, entry.Value);
            preparedSelection = SelectionKey(selection);
            if (audio?.Connected == true)
            {
                audio.SetKit(kit);
                preparedKit = kit;
                Hint.Text = "音源を再読み込みしました。";
                return;
            }
            var replacement = await Task.Run(() => new DrumAudio(kit));
            preparedKit=kit;var previous = audio; audio = replacement;
            audio.Volume = (float)(OutputVolume.Value / 100); audio.DrumGain = (float)drumVolume; audio.MetronomeGain = (float)metronomeVolume; ApplyLoopToAudio(); audio.Publish(P); audio.Solo(solo);
            if (previous != null) await Task.Run(previous.Dispose);
            Hint.Text = $"{InstrumentCatalog.Count}音色のWAVを準備しました · 楽器名をクリックして試聴できます。";
        }
        catch (Exception ex)
        {
            preparedSelection ??= SelectionKey(P);
            audioError = ex.Message; Hint.Text = "音源準備に失敗: " + ex.Message;
            if (!snapshot) MessageBox.Show(Window.GetWindow(this), ex.Message + "\n配置と保存は続けられます。修正後に右クリックから音源を再読み込みしてください。", "音源・音声の準備", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        finally { preparingAudio = false; UpdateTransport(); }
    }
    void Safe(Action action)
    {
        if (busy) return;
        try { action(); } catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "操作できません", MessageBoxButton.OK, MessageBoxImage.Warning); }
    }
    void Change(Action<Pattern> action) => Safe(() => { int meter=P.BeatsPerBar,bars=P.Bars;editor.Change(p=>{action(p);if(rangeLoop&&meter==p.BeatsPerBar&&bars==p.Bars)Timing.ValidateRange(p,(loopFirst-1)*p.BeatsPerBar*960,loopLast*p.BeatsPerBar*960);});if(meter!=P.BeatsPerBar||bars!=P.Bars)ResetRange();selectedNotes.RemoveWhere(id=>!P.Notes.Any(n=>n.Id==id));Refresh(); });
    void SetSelected(Guid? id) { selectedNotes.Clear();if(id is {} value)selectedNotes.Add(value);DrumGrid.Selected = VelocityGrid.Selected = id; }
    void SelectNote(Guid id)
    {
        var note = P.Notes.FirstOrDefault(n => n.Id == id);
        if (note == null) return;
        SetSelected(id); Change(p => p.SelectedInstrument = note.Instrument);
    }
    void Refresh()
    {
        polishDirty=P.EditFingerprint()!=baseline;
        refreshing = true;
        try
        {
            BpmBox.Text = P.Bpm.ToString(); BarsBox.Text = P.Bars.ToString();
            Division.SelectedIndex = Array.IndexOf(GridTiming.Divisions,P.GridDivision);
            Tracks.Children.Clear(); Labels.Children.Clear();
            foreach (var d in InstrumentCatalog.All)
            {
                var instrument = d.Id;
                bool enabled = P.Tracks.First(t => t.Instrument == instrument).Enabled;
                var panel = new StackPanel { Margin = new Thickness(8, 2, 8, 4) };
                var title = new Button { Content = $"{(int)instrument + 1} {d.Name}", HorizontalContentAlignment = HorizontalAlignment.Left, FontSize = 17, Padding = new Thickness(3, 3, 3, 3), Height = 36, Margin = new Thickness(0, 0, 0, 8), BorderThickness = new Thickness(0), Background = Brushes.Transparent, ToolTip = $"{d.Name}を選択・試聴" };
                title.Height=24;title.Margin=new Thickness(0,0,0,2);
                title.Click += (_, _) => SelectTrack(instrument); panel.Children.Add(CreateTrackKitHeader(title, instrument));
                var buttons = new UniformGrid { Columns = 2 };
                var toggle = new Button { Content = ((int)instrument + 1).ToString(), Height = 48, Margin = new Thickness(3, 0, 3, 0), Background = enabled ? Accent : Brush("#191D23"), Foreground = enabled ? Brush("#09251C") : Brush("#7D8692"), FontWeight = FontWeights.Bold, ToolTip = "有効／無効" };
                toggle.Click += (_, _) => Change(p => { int index = p.Tracks.FindIndex(t => t.Instrument == instrument); p.Tracks[index] = p.Tracks[index] with { Enabled = !p.Tracks[index].Enabled }; });
                bool isSolo = (solo & (1 << (int)instrument)) != 0;
                var soloButton = new Button { Content = "S", Height = 48, Margin = new Thickness(3, 0, 3, 0), Background = isSolo ? Accent : Brush("#191D23"), Foreground = isSolo ? Brush("#09251C") : Brush("#CDD2DA"), ToolTip = "Solo（複数選択可）" };
                soloButton.Click += (_, _) => { solo ^= 1 << (int)instrument; audio?.Solo(solo); Refresh(); };
                toggle.Height=soloButton.Height=30;
                buttons.Children.Add(toggle); buttons.Children.Add(soloButton); panel.Children.Add(buttons);
                panel.Children.Add(CreateTrackVolumeSlider(instrument));
                Tracks.Children.Add(new Border { BorderBrush = Accent, BorderThickness = new Thickness(0, 4, 1, 0), Background = Brush("#191D23"), Child = panel });
            }
            foreach (var grid in Grids()) { grid.Pattern = P; grid.Refresh(); }
            foreach (var instrument in DrumGrid.Rows)
            {
                var label = new Button { Content = InstrumentCatalog.Get(instrument).Name, Height = DrumGrid.RowHeight, FontSize = 18, Margin = new Thickness(0), HorizontalContentAlignment = HorizontalAlignment.Left, Padding = new Thickness(47, 0, 0, 0), BorderBrush = Brush("#2A2F37"), BorderThickness = new Thickness(0, 0, 0, 1), Foreground = instrument == P.SelectedInstrument ? Accent : Brush("#CDD2DA"), Background = Brush(instrument == P.SelectedInstrument ? "#32383F" : "#1B1F25") };
                label.Click += (_, _) => SelectTrack(instrument); Labels.Children.Add(label);
            }
            ApplyLoopToAudio();SyncSelectedKit(); audio?.Publish(P); audio?.Solo(solo);
            EditorTitle = $"{P.Name}{(polishDirty ? " *" : "")} — ドラム編集 {InstrumentCatalog.Count} TRACKS";
            EditorTitleChanged?.Invoke(EditorTitle);
            UpdateLayoutWidths();
        }
        finally { refreshing = false; }
        UpdateTransport();
        NotifyTempo();
    }
    void UpdateTransport()
    {
        if (BpmBox == null || BeatLights == null) return;
        bool stopped = !IsPlaying && !busy;
        TapButton.IsEnabled = BpmBox.IsEnabled = BarsBox.IsEnabled = CountInButton.IsEnabled = stopped;
        MinusBpm.IsEnabled = stopped && P.Bpm > 1; PlusBpm.IsEnabled = stopped && P.Bpm < 300;
        MinusBars.IsEnabled = stopped && P.Bars > 1; PlusBars.IsEnabled = stopped && P.Bars < Pattern.MaxBars;
        CountInButton.Background = countInEnabled ? Accent : Brush("#191D23");
        CountInButton.Foreground = countInEnabled ? Brush("#09251C") : Brush("#CDD2DA");
        CountInButton.ToolTip = countInEnabled ? "カウントイン：オン" : "カウントイン：オフ";
        System.Windows.Automation.AutomationProperties.SetName(CountInButton, (string)CountInButton.ToolTip);
        bool playing = IsPlaying;
        PlayButton.IsEnabled = playing || (stopped && !preparingAudio && preparedKit != null && audio?.Connected == true);
        PlayGlyph.Visibility = playing ? Visibility.Collapsed : Visibility.Visible;
        StopGlyph.Visibility = playing ? Visibility.Visible : Visibility.Collapsed;
        PlayButton.ToolTip = playing ? "停止 (Space)" : "再生 (Space)";
        System.Windows.Automation.AutomationProperties.SetName(PlayButton, playing ? "停止" : "再生");
        foreach (Button button in Meters.Children) { button.IsEnabled = stopped; bool active = (int)button.Tag == P.BeatsPerBar; button.Background = active ? Accent : Brush("#191D23"); button.Foreground = active ? Brush("#09251C") : Brush("#CDD2DA"); }
        int count = audio?.CountInBeat ?? 0;
        int beat = count > 0 ? count - 1 : (int)((audio?.Tick ?? 0) / 960) % P.BeatsPerBar;
        if (BeatLights.Children.Count != P.BeatsPerBar) { BeatLights.Children.Clear(); for (int i = 0; i < P.BeatsPerBar; i++) BeatLights.Children.Add(new Ellipse { Width = 7, Height = 7, Margin = new Thickness(2), Fill = Brush("#2B3139") }); }
        for (int i = 0; i < BeatLights.Children.Count; i++) ((Ellipse)BeatLights.Children[i]).Fill = IsPlaying && i == beat ? Accent : Brush("#2B3139");
        MetroText.Foreground = P.MetronomeEnabled ? Accent : Brush("#7D8692");
        UpdateAdvancedTransport(stopped); UpdatePolishStatus();
        UpdateEditToolbar();
        Status.Text = preparingAudio ? "● WAV音源を準備中…" : $"● {audio?.Status ?? "音声：未接続"}    ● {(preparedKit != null ? $"WAV · {InstrumentCatalog.Count}音色 · 44.1kHz" : "音源：未準備")}    {(count > 0 ? $"カウントイン {count}/{P.BeatsPerBar}" : IsPlaying ? "再生中" : "停止")}    {P.Notes.Count}音 · 選択{selectedNotes.Count}音{(audio?.UnderrunCount > 0 ? $"    バッファ不足: {audio.UnderrunCount}回" : "")}{(audioError.Length > 0 ? "    音源エラー: " + audioError : "")}";
        PublishFootswitchState();
    }
    void LayoutChanged(object sender, SizeChangedEventArgs e) { if (DrumGrid != null && !refreshing) UpdateLayoutWidths(); }
    void UpdateLayoutWidths()
    {
        if (Scroller == null || CardScroller == null || DrumGrid == null) return;
        Tracks.Width = Math.Max(180 * InstrumentCatalog.Count, CardScroller.ActualWidth);
        double velocityHeight = Math.Max(80, VelocityScroller.ActualHeight);
        if(Math.Abs(VelocityGrid.VelocityDisplayHeight-velocityHeight)>.05){VelocityGrid.VelocityDisplayHeight=velocityHeight;VelocityGrid.Refresh();}
        double verticalBar=Scroller.ComputedVerticalScrollBarVisibility==Visibility.Visible?SystemParameters.VerticalScrollBarWidth:0;
        RulerScroller.Margin = VelocityScroller.Margin = new Thickness(0, 0, verticalBar, 0);
        double horizontalBar=Scroller.ComputedHorizontalScrollBarVisibility==Visibility.Visible?SystemParameters.HorizontalScrollBarHeight:0;
        // Match the note viewport so the last label has the same scroll limit.
        LabelScroller.Margin=new Thickness(0,0,0,horizontalBar);
        double step = fittedStep ?? (zoomPercent==0 ? GetFullZoomStep(verticalBar) : 30*zoomPercent/100d);
        double autoRowHeight = Math.Clamp(Math.Max(0, Scroller.ActualHeight - horizontalBar - 1) / DrumGrid.Rows.Length, 32, 48);
        double rowHeight = expandedNotes ? expandedNoteRowHeight ?? autoRowHeight : autoRowHeight;
        if(expandedNotes)
        {
            SmallerRowsButton.IsEnabled = rowHeight > 32;
            LargerRowsButton.IsEnabled = rowHeight < 96;
        }
        if(Math.Abs(DrumGrid.RowHeight-rowHeight)>.05){DrumGrid.RowHeight=rowHeight;DrumGrid.Refresh();foreach(Button label in Labels.Children)label.Height=rowHeight;}
        foreach (var grid in Grids()) if (Math.Abs(grid.Step - step) > .01) { grid.Step = step; grid.Refresh(); }
    }
    void RollScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (syncingScroll || LabelScroller == null || RulerScroller == null) return;
        syncingScroll = true;
        try { LabelScroller.ScrollToVerticalOffset(Scroller.VerticalOffset); RulerScroller.ScrollToHorizontalOffset(Scroller.HorizontalOffset); VelocityScroller.ScrollToHorizontalOffset(Scroller.HorizontalOffset); foreach (var grid in Grids()) grid.InvalidateVisual(); UpdateLayoutWidths(); }
        finally { syncingScroll = false; }
    }
    void LabelScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (syncingScroll || Scroller == null || e.VerticalChange == 0) return;
        syncingScroll = true; try { Scroller.ScrollToVerticalOffset(LabelScroller.VerticalOffset); } finally { syncingScroll = false; }
    }
    void VolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (VolumeText != null) VolumeText.Text = $"{e.NewValue:0}%";
        if (audio != null) audio.Volume = (float)(e.NewValue / 100);
    }
    void SelectTrack(Instrument instrument) { SetSelected(null); Change(p => p.SelectedInstrument = instrument); if (preparedKit != null) audio?.Preview(instrument); }
    void CommitBpm(object sender, RoutedEventArgs e)
    {
        if (refreshing || IsPlaying) return;
        if (int.TryParse(BpmBox.Text, out int bpm) && bpm is >= 1 and <= 300) Change(p => p.Bpm = bpm);
        else { BpmBox.Text = P.Bpm.ToString(); MessageBox.Show(Window.GetWindow(this), "BPMは1～300の整数で入力してください。"); }
    }
    void BpmKey(object sender, KeyEventArgs e) { if (e.Key == Key.Enter) { CommitBpm(sender, e); Keyboard.ClearFocus(); e.Handled = true; } }
    void BpmMinus(object sender, RoutedEventArgs e) => Change(p => p.Bpm = Math.Max(1, p.Bpm - 1));
    void BpmPlus(object sender, RoutedEventArgs e) => Change(p => p.Bpm = Math.Min(300, p.Bpm + 1));
    void Tap(object sender, RoutedEventArgs e)
    {
        double now = Stopwatch.GetTimestamp() / (double)Stopwatch.Frequency;
        if (lastTap is { } last)
        {
            double interval = now - last;
            if (interval >= .2 && interval <= 60) { taps.Add(interval); if (taps.Count > 5) taps.RemoveAt(0); var sorted = taps.Order().ToArray(); double median = sorted.Length % 2 == 1 ? sorted[sorted.Length / 2] : (sorted[sorted.Length / 2 - 1] + sorted[sorted.Length / 2]) / 2; Change(p => p.Bpm = Math.Clamp((int)Math.Round(60 / median, MidpointRounding.AwayFromZero), 1, 300)); }
            else taps.Clear();
        }
        lastTap = now;
    }
    bool Confirm(string message) => MessageBox.Show(Window.GetWindow(this), message, "ドラム編集", MessageBoxButton.OKCancel, MessageBoxImage.Question) == MessageBoxResult.OK;
    void ChangeMeter(int meter)
    {
        if (IsPlaying || meter == P.BeatsPerBar) return;
        int old = P.BeatsPerBar;
        Change(p => { p.Notes = p.Notes.Where(n => n.Tick % (old * 960) < meter * 960).Select(n => n with { Tick = Editor.RemapTick(n.Tick, old, meter) }).ToList(); p.BeatsPerBar = meter; });
    }
    void BarsMinus(object sender, RoutedEventArgs e) => ChangeBars(-1);
    void BarsPlus(object sender, RoutedEventArgs e) => ChangeBars(1);
    void ChangeBars(int delta) => SetBars(Math.Clamp(P.Bars + delta, 1, Pattern.MaxBars));
    void BarsKey(object sender, KeyEventArgs e)
    {
        if(e.Key != Key.Enter) return;
        CommitBars(sender,e);
        e.Handled=true;
    }
    void CommitBars(object sender, RoutedEventArgs e)
    {
        if(refreshing || IsPlaying || busy) return;
        if(int.TryParse(BarsBox.Text, out int bars) && bars is >= 1 and <= Pattern.MaxBars)
            SetBars(bars);
        else
            Hint.Text = $"小節数は1～{Pattern.MaxBars}の整数を指定してください。";
        BarsBox.Text = P.Bars.ToString();
    }
    void SetBars(int bars)
    {
        if (IsPlaying || bars == P.Bars) return;
        int length = bars * P.BeatsPerBar * 960;
        Change(p => { p.Bars = bars; p.Notes.RemoveAll(n => n.Tick >= length); });
    }
    void Metronome(object sender, RoutedEventArgs e) => Change(p => p.MetronomeEnabled = !p.MetronomeEnabled);
    void Fold(object sender, RoutedEventArgs e) => Change(p => p.Fold = !p.Fold);
    void ToggleCountIn(object sender, RoutedEventArgs e)
    {
        countInEnabled = !countInEnabled;
        UpdateTransport();
    }

    void TogglePlayback(object sender, RoutedEventArgs e)
    {
        if (IsPlaying) Stop();
        else Play(e);
    }

    void Play(RoutedEventArgs e)
    {
        if (IsPlaying || preparingAudio || preparedKit == null || audio?.Connected != true) return;
        Safe(()=>{CommitBpm(BpmBox, e); audio.Publish(P); playheadTick=ClampPlayhead(playheadTick);stopPending=false;ResumePlaybackFollow();audio.Play(countInEnabled,playheadTick); requestedPlay = true; UpdateTransport();});
    }
    void Stop() { if(IsPlaying&&!requestedPlay)playheadTick=ClampPlayhead((int)(audio?.Tick??playheadTick));requestedPlay = false; stopPending=true;audio?.Stop(); foreach (var grid in Grids()) { grid.PlayTick = playheadTick; grid.Playing = false; grid.InvalidateVisual(); } UpdateTransport(); }
    void DivisionChanged(object sender, SelectionChangedEventArgs e) { if (!refreshing && Division.SelectedIndex >= 0) Change(p => p.GridDivision = GridTiming.Divisions[Division.SelectedIndex]); }
    void Clear(object sender, RoutedEventArgs e) => Safe(()=>TargetedEdit(false));
    void Randomize(object sender, RoutedEventArgs e)
    {
        Safe(()=>TargetedEdit(true));
    }
    void ChooseInputTool(object sender, RoutedEventArgs e) => SetEditTool(Controls.DrumGrid.EditTool.Input);
    void ChooseSelectTool(object sender, RoutedEventArgs e) => SetEditTool(Controls.DrumGrid.EditTool.RangeSelection);
    void ChooseDeleteTool(object sender, RoutedEventArgs e)
    {
        if (busy) return;
        if (DrumGrid.Tool == Controls.DrumGrid.EditTool.RangeSelection)
        {
            Safe(Delete);
            DrumGrid.Focus();
            return;
        }
        SetEditTool(Controls.DrumGrid.EditTool.Delete);
    }

    void SetEditTool(Controls.DrumGrid.EditTool tool)
    {
        DrumGrid.Cancel();
        DrumGrid.Tool = tool;
        UpdateEditToolbar();
        DrumGrid.Focus();
    }

    void UpdateEditToolbar()
    {
        void StyleTool(Button button, Controls.DrumGrid.EditTool tool)
        {
            bool active = DrumGrid.Tool == tool;
            button.Background = active ? Accent : Brush("#202329");
            button.Foreground = active ? Brush("#09251C") : Brush("#CDD2DA");
            button.IsEnabled = !busy;
        }
        StyleTool(InputTool, Controls.DrumGrid.EditTool.Input);
        StyleTool(SelectTool, Controls.DrumGrid.EditTool.RangeSelection);
        StyleTool(DeleteTool, Controls.DrumGrid.EditTool.Delete);
        bool rangeSelection = DrumGrid.Tool == Controls.DrumGrid.EditTool.RangeSelection;
        DeleteTool.Content = rangeSelection ? "範囲削除" : "削除";
        DeleteTool.ToolTip = rangeSelection ? "選択した音符をまとめて削除 (Delete)" : "グリッドでクリックした音符を削除 (D)";
        DeleteTool.IsEnabled = !busy && (!rangeSelection || selectedNotes.Count > 0);
        EditToolHint.Text = DrumGrid.Tool switch
        {
            Controls.DrumGrid.EditTool.RangeSelection => selectedNotes.Count == 0
                ? "ドラッグで範囲選択"
                : $"{selectedNotes.Count}音を選択中 · 範囲削除で一括削除",
            Controls.DrumGrid.EditTool.Delete => "クリックした音符を削除",
            _ => "クリックで入力"
        };
    }
    void Delete() { if(selectedNotes.Count>0){var ids=selectedNotes.ToHashSet();Change(p=>p.Notes.RemoveAll(n=>ids.Contains(n.Id)));SetSelected(null);Refresh();} }
    void Undo() { if (IsPlaying && (editor.UndoChangesTiming || editor.UndoChangesKit)) { Hint.Text = "テンポ・拍子・小節・音源のUndoは停止後に操作してください。"; return; } bool timing=editor.UndoChangesTiming;editor.Undo();if(timing)ResetRange();PruneSelection();Refresh(); }
    void Redo() { if (IsPlaying && (editor.RedoChangesTiming || editor.RedoChangesKit)) { Hint.Text = "テンポ・拍子・小節・音源のRedoは停止後に操作してください。"; return; } bool timing=editor.RedoChangesTiming;editor.Redo();if(timing)ResetRange();PruneSelection();Refresh(); }
    async Task<bool> Save(bool asNew)
    {
        if (busy) return false;
        string? target = path;
        if (asNew || target == null) { var dialog = new SaveFileDialog { Title = "JSON version 14で保存（旧版アプリでは開けません）", Filter = "ドラムパターン|*.drum.json", FileName = suggestedSaveName ?? P.Name + ".drum.json" }; if (dialog.ShowDialog(Window.GetWindow(this)) != true) return false; target = dialog.FileName; }
        var data = P.Copy(); busy = true; UpdateTransport();
        try { await Task.Run(() => PatternStore.Save(target, data)); path = target; suggestedSaveName = null; baseline = data.EditFingerprint(); Refresh(); return true; }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "保存失敗"); return false; }
        finally { busy = false; UpdateTransport(); }
    }
    bool ConfirmDiscard() => P.EditFingerprint() == baseline ||
        Confirm("未保存の変更を破棄して続けますか？");
    void NewPattern(bool demo)
    {
        if (busy || preparingAudio || IsPlaying) { MessageBox.Show(Window.GetWindow(this), "新規・デモを開く前に停止してください。"); return; }
        if (!ConfirmDiscard()) return;
        ResetRange();editor.Load(demo ? InstrumentCatalog.CreateDemo() : new Pattern()); solo = 0; path = suggestedSaveName = null; SetSelected(null); baseline = demo ? "" : P.EditFingerprint(); Refresh();
    }
    async void Open(bool midi)
    {
        if (busy) return;
        if (IsPlaying) { MessageBox.Show(Window.GetWindow(this), "読み込み前に再生を停止してください。"); return; }
        if (!ConfirmDiscard()) return;
        var dialog = new OpenFileDialog { Filter = midi ? "MIDI|*.mid;*.midi" : "ドラムパターン|*.drum.json;*.json" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        await LoadFile(dialog.FileName, midi);
    }

    async void OpenRecovery()
    {
        if (busy || preparingAudio || IsPlaying) return;
        if (!ConfirmDiscard()) return;

        var dialog = new OpenFileDialog
        {
            Title = "自動復旧データを開く",
            Filter = "ドラム編集の復旧データ|*.json",
            InitialDirectory = Directory.Exists(RecoveryStore.DefaultDirectory) ? RecoveryStore.DefaultDirectory : ""
        };
        if (dialog.ShowDialog(Window.GetWindow(this)) == true)
            await LoadFile(dialog.FileName, false, recovery: true);
    }
    async Task LoadFile(string fileName, bool midi, bool recovery = false)
    {
        busy = true; IsEnabled = false; UpdateTransport();
        try
        {
            Pattern loaded; bool migrated = false;
            if (recovery)
            {
                var record = await Task.Run(() => RecoveryStore.Load(fileName));
                if (record.RemovedSwing && !Confirm("復旧データのSwingを解除して読み込みます。音符ごとの微調整は保持します。続けますか？")) return;
                loaded = record.Pattern;
            }
            else if (midi) { var result = await Task.Run(() => MidiCodec.Load(fileName)); loaded = result.Pattern; if (!Confirm(result.Report)) return; }
            else { var result = await Task.Run(() => PatternStore.LoadWithMetadata(fileName)); loaded = result.Pattern; migrated = result.Migrated; if(result.RemovedSwing && !Confirm("旧版のSwingを解除し、均等な刻みで読み込みます。音符ごとの微調整は保持します。続けますか？")) return; }
            ResetRange();editor.Load(loaded); solo = 0; path = midi || migrated || recovery ? null : fileName; baseline = midi || migrated || recovery ? "" : P.EditFingerprint(); SetSelected(null);
            if (recovery)
            {
                suggestedSaveName = MidiFolder.SuggestedName(loaded.Name).Replace(".mid", ".drum.json", StringComparison.Ordinal);
                Hint.Text = "自動復旧データを読み込みました。通常の保存で新しいパターンファイルを作成できます。";
            }
            else if (migrated) { suggestedSaveName = System.IO.Path.GetFileNameWithoutExtension(System.IO.Path.GetFileNameWithoutExtension(fileName)) + "-v14.drum.json"; Hint.Text = "旧版をversion 14へ移行しました。旧アプリでは開けないため、新しい名前で保存してください。"; }
            else suggestedSaveName = null;
            Refresh();
        }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "読込失敗"); }
        finally { busy = false; IsEnabled = true; UpdateTransport(); }
    }
    async void Export()
    {
        if (busy) return;
        var dialog = new SaveFileDialog { Filter = "MIDI|*.mid", FileName = P.Name + ".mid" };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return;
        await ExportMidiTo(dialog.FileName);
    }
    async Task ExportMidiTo(string fileName)
    {
        var data = P.Copy(); busy = true; UpdateTransport();
        try { await Task.Run(() => MidiCodec.Save(fileName, data)); Hint.Text = "MIDIを出力しました。楽器音量はJSON保存で保持します。"; }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "MIDI出力失敗"); }
        finally { busy = false; UpdateTransport(); }
    }
    void MidiImportClick(object sender, RoutedEventArgs e) => OpenMidiFolder();
    void ExportClick(object sender, RoutedEventArgs e) => ChooseExport();
    string? SelectMidiFolder()
    {
        var dialog = new OpenFolderDialog { Title = "MIDIフォルダーを選択", InitialDirectory = midiFolder ?? "", Multiselect = false };
        if (dialog.ShowDialog(Window.GetWindow(this)) != true) return null;
        return midiFolder = dialog.FolderName;
    }
    async void OpenMidiFolder()
    {
        if (busy) return;
        if (IsPlaying) { MessageBox.Show(Window.GetWindow(this), "読み込み前に再生を停止してください。"); return; }
        if (!ConfirmDiscard()) return;
        string? directory = SelectMidiFolder(); if (directory == null) return;
        MidiFolderEntry[] entries;
        busy = true; IsEnabled = false; UpdateTransport();
        try { entries = await Task.Run(() => MidiFolder.List(directory)); }
        catch (Exception ex) { MessageBox.Show(Window.GetWindow(this), ex.Message, "MIDIフォルダー読込失敗"); return; }
        finally { busy = false; IsEnabled = true; UpdateTransport(); }
        if (entries.Length == 0) { MessageBox.Show(Window.GetWindow(this), "このフォルダーには.mid / .midiファイルがありません。", "MIDIフォルダー"); return; }
        var dialog = new MidiFolderDialog(directory, entries, false) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true) await LoadFile(dialog.SelectedPath!, true);
    }
    async void ExportMidiFolder()
    {
        if (busy) return;
        string? directory = SelectMidiFolder(); if (directory == null) return;
        var dialog = new MidiFolderDialog(directory, [], true, P.Name) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() != true) return;
        if (System.IO.File.Exists(dialog.SelectedPath) && !Confirm("同じ名前のMIDIがあります。上書きしますか？")) return;
        await ExportMidiTo(dialog.SelectedPath!);
    }
    void ShowShortcutHelp()
    {
        MessageBox.Show(Window.GetWindow(this), """
            編集
            I：入力　S：範囲選択　D：クリック削除モード
            Delete：選択した音符を削除　矢印：選択した音符を移動
            Ctrl＋A/C/X/V：全選択／コピー／切り取り／貼り付け
            Ctrl＋Z/Y：元に戻す／やり直し
            拍見出し：クリックで編集位置、ダブルクリックで小節選択
            Shift＋クリック：範囲選択　Ctrl＋クリック：小節の個別選択
            音符を右クリック：強さ・発音タイミング、マス内連打
            Ctrl＋D：選択音符を複製　Ctrl＋Shift＋A：選択を解除
            Ctrl＋Shift＋C/V：小節コピー／貼り付け

            再生
            Space：再生・停止　C：カウントイン　L：範囲ループ
            A：再生位置を追従　J：現在の再生位置を表示
            R：曲の先頭　B/N：前／次の小節　Home/End：先頭／最後の小節

            表示・設定
            Z：音符画面の拡大・復元　＋/−：横ズーム　0：全体表示
            Shift＋Z：選択範囲を表示幅に合わせる　Shift＋B/N：編集カーソルを小節移動
            P：プリセット　K：キット　F：フレーズ　F1：このヘルプ
            Esc：拡大表示を解除、またはドラッグ・選択を取り消す

            ファイル
            Ctrl＋N/O：新規／開く　Ctrl＋I/E：MIDI読み込み／書き出し
            Ctrl＋S：保存　Ctrl＋Shift＋S：名前を付けて保存
            """, "ドラム編集のショートカット");
    }

    bool TryEditorShortcut(KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        Action? command = (modifiers, e.Key) switch
        {
            (ModifierKeys.Shift, Key.Z) => ZoomToSelection,
            (ModifierKeys.Shift, Key.B) => () => MoveEditCursorByBar(-1),
            (ModifierKeys.Shift, Key.N) => () => MoveEditCursorByBar(1),
            (ModifierKeys.Control, Key.D) => DuplicateSelectedNotes,
            (ModifierKeys.Control | ModifierKeys.Shift, Key.C) => CopyBars,
            (ModifierKeys.Control | ModifierKeys.Shift, Key.V) => () => PasteBars(false),
            (ModifierKeys.Control | ModifierKeys.Shift, Key.A) => ClearEditSelection,
            _ => null
        };
        if (command != null)
        {
            if (!e.IsRepeat) Safe(command);
            return true;
        }
        bool shiftedPlus = modifiers == ModifierKeys.Shift && e.Key == Key.OemPlus;
        if((modifiers != ModifierKeys.None && !shiftedPlus) || Keyboard.FocusedElement is ComboBox)
            return false;

        Action? action = e.Key switch
        {
            Key.A => TogglePlaybackFollow,
            Key.J => RevealPlayhead,
            Key.I => () => SetEditTool(Controls.DrumGrid.EditTool.Input),
            Key.S => () => SetEditTool(Controls.DrumGrid.EditTool.RangeSelection),
            Key.D => () => SetEditTool(Controls.DrumGrid.EditTool.Delete),
            Key.C => () => ToggleCountIn(this, e),
            Key.R => ReturnToSongStart,
            Key.L => () => { if(RangeLoopButton.IsEnabled) RangeLoopClick(this, e); },
            Key.Z => () => SetExpandedNotes(!expandedNotes),
            Key.OemPlus or Key.Add => () => ZoomAt(1),
            Key.OemMinus or Key.Subtract => () => ZoomAt(-1),
            Key.D0 or Key.NumPad0 => () => SetZoom(0),
            Key.P => Presets,
            Key.K => EditGenreKit,
            Key.F => EditPhrases,
            _ => null
        };
        if(action == null) return false;
        if(!e.IsRepeat || e.Key is Key.OemPlus or Key.Add or Key.OemMinus or Key.Subtract)
            Safe(action);
        return true;
    }

    void Keys(object sender, KeyEventArgs e)
    {
        if (busy || Keyboard.FocusedElement is TextBox or ComboBox ||
            e.OriginalSource is TextBox || e.Key == Key.ImeProcessed) return;
        if (e.Key == Key.Escape && expandedNotes) { SetExpandedNotes(false); e.Handled = true; return; }
        if (e.Key == Key.Escape) { DrumGrid.Cancel(); VelocityGrid.Cancel(); SetSelected(null); if(!IsPlaying)ResetRange();Refresh();return; }
        if(e.Key == Key.F1 && Keyboard.Modifiers == ModifierKeys.None)
        {
            if(!e.IsRepeat) ShowShortcutHelp();
            e.Handled = true;
            return;
        }
        if(TryEditorShortcut(e)) { e.Handled = true; return; }
        if(e.Key is Key.Left or Key.Right or Key.Up or Key.Down && Keyboard.FocusedElement is Slider or ComboBox)return;
        if(Keyboard.Modifiers == ModifierKeys.None && e.Key is Key.B or Key.N or Key.Home or Key.End)
        {
            switch(e.Key)
            {
                case Key.B: MovePlayheadByBar(-1); break;
                case Key.N: MovePlayheadByBar(1); break;
                case Key.Home: SeekPlayheadAndReveal(rangeLoop ? (loopFirst - 1) * P.BeatsPerBar * 960 : 0); break;
                case Key.End: SeekPlayheadAndReveal(((rangeLoop ? loopLast : P.Bars) - 1) * P.BeatsPerBar * 960); break;
            }
            e.Handled = true;
            return;
        }
        bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
        Safe(() => { if (ctrl) { switch (e.Key) { case Key.A: SelectAllNotes(); break; case Key.C: CopySelectedNotes(); break; case Key.X: CopySelectedNotes(true); break; case Key.V: PasteSelectedNotes(); break; case Key.Z: Undo(); break; case Key.Y: Redo(); break; case Key.S: _ = Save((Keyboard.Modifiers & ModifierKeys.Shift) != 0); break; case Key.N: if(!e.IsRepeat) NewPattern(false); break; case Key.O: Open(false); break; case Key.I: OpenMidiFolder(); break; case Key.E: ChooseExport(); break; default: return; } e.Handled = true; } else if (e.Key == Key.Space) { TogglePlayback(this, e); e.Handled = true; } else if(e.Key is Key.Left or Key.Right or Key.Up or Key.Down){MoveSelectedNotes(e.Key==Key.Left? -GridTiming.Step(P.GridDivision):e.Key==Key.Right?GridTiming.Step(P.GridDivision):0,e.Key==Key.Up?-1:e.Key==Key.Down?1:0);e.Handled=true;} else if (e.Key == Key.Delete) { Delete(); e.Handled = true; } });
    }
    public string EditorTitle { get; private set; } = "ドラム編集";
    public event Action<string>? NavigationRequested;
    public event Action<string>? EditorTitleChanged;

    // ---------- tempo shared with other pages (chord detection records bar by bar) ----------

    /// <summary>Tempo of the current pattern.</summary>
    public int Bpm => P.Bpm;

    /// <summary>Quarter-note beats per bar of the current pattern (3–6).</summary>
    public int BeatsPerBar => P.BeatsPerBar;

    /// <summary>Grid of the editor in notes per whole note (4, 8 or 16): 16 shows sixteenth-note lines.</summary>
    public int GridDivision => P.GridDivision;

    /// <summary>Metronome click of the pattern (the editor's メトロノーム button).</summary>
    public bool MetronomeEnabled
    {
        get => P.MetronomeEnabled;
        set { if (P.MetronomeEnabled != value) Change(p => p.MetronomeEnabled = value); }
    }

    double drumVolume = 1, metronomeVolume = 1;

    /// <summary>Level of the drum tracks (0–1), on top of 全体音量. Kept while the app runs.</summary>
    public double DrumVolume
    {
        get => drumVolume;
        set { drumVolume = Math.Clamp(value, 0, 1); if (audio != null) audio.DrumGain = (float)drumVolume; }
    }

    /// <summary>Level of the metronome click (0–1), on top of 全体音量. Kept while the app runs.</summary>
    public double MetronomeVolume
    {
        get => metronomeVolume;
        set { metronomeVolume = Math.Clamp(value, 0, 1); if (audio != null) audio.MetronomeGain = (float)metronomeVolume; }
    }

    /// <summary>
    /// Raised on the UI thread when <see cref="Bpm"/>, <see cref="BeatsPerBar"/>, <see cref="GridDivision"/> or
    /// <see cref="MetronomeEnabled"/> changes.
    /// </summary>
    public event Action? TempoChanged;

    /// <summary>
    /// Time from the start of rendering until the sound leaves the speaker (the waveOut buffers queued in front).
    /// The device latency itself is unknown and not included.
    /// </summary>
    public static double OutputLatencySeconds => DrumAudio.BufferCount * DrumAudio.BufferMilliseconds / 1000.0;

    (int Bpm, int BeatsPerBar, int GridDivision, bool Metronome) publishedTempo;
    void NotifyTempo()
    {
        var tempo = (P.Bpm, P.BeatsPerBar, P.GridDivision, P.MetronomeEnabled);
        if (tempo == publishedTempo) return;
        publishedTempo = tempo;
        TempoChanged?.Invoke();
    }

    /// <summary>
    /// Plays the pattern (drums / metronome as set in the editor) from the start of its loop, restarting it
    /// when it is already playing. Prepares the drum sounds first if this page was never opened.
    /// </summary>
    /// <returns><see cref="Stopwatch"/> timestamp at which rendering of bar 1 began; null when playback could not start.</returns>
    public async Task<long?> StartTransportAsync()
    {
        if (!await WaitUntil(() => !preparingAudio, 10000) || busy) return null;
        if (audio?.Connected != true) await PrepareAudio();
        if (audio?.Connected != true) return null;
        if (IsPlaying)
        {
            Stop();
            if (!await WaitUntil(() => audio.Playing == false, 1000)) return null;
        }
        if (preparedKit == null) return null;
        audio.Publish(P);
        playheadTick = ClampPlayhead(rangeLoop ? (loopFirst - 1) * P.BeatsPerBar * 960 : 0);
        stopPending = false;
        ResumePlaybackFollow();
        audio.Play(false, playheadTick);
        requestedPlay = true;
        UpdateTransport();
        if (!await WaitUntil(() => audio.Playing, 2000)) return null;
        return Stopwatch.GetTimestamp();
    }

    /// <summary>Stops playback started by <see cref="StartTransportAsync"/> (or by the editor).</summary>
    public void StopTransport() { if (IsPlaying) Stop(); }

   
    // FOOTSWITCH - SHARED DRUM CONTROLS
  

    // Current playback state
    public bool FootswitchIsPlaying => IsPlaying;

    // Current count-in state
    public bool FootswitchCountInEnabled => countInEnabled;

    // Allow tempo editing only when stopped
    public bool FootswitchCanEdit =>
        !IsPlaying && !busy && !preparingAudio;

    // Allow playback when the editor is ready
    public bool FootswitchCanTogglePlayback =>
        IsPlaying || (!busy && !preparingAudio);

    // Notify the Footswitch when something changes
    public event Action? FootswitchStateChanged;

    private (
        int Bpm,
        int Meter,
        bool Playing,
        bool Metronome,
        bool CountIn,
        bool Busy,
        bool Preparing
    ) _lastFootswitchState;

    private void PublishFootswitchState()
    {
        var state = (
            P.Bpm,
            P.BeatsPerBar,
            IsPlaying,
            P.MetronomeEnabled,
            countInEnabled,
            busy,
            preparingAudio
        );

        if (state == _lastFootswitchState)
            return;

        _lastFootswitchState = state;

        FootswitchStateChanged?.Invoke();
    }


    // BPM + / -
    public void ChangeBpmFromFootswitch(int delta)
    {
        if (!FootswitchCanEdit)
            return;

        Change(p =>
            p.Bpm = Math.Clamp(p.Bpm + delta, 1, 300));
    }


    // TAP BPM
    public void TapBpmFromFootswitch()
    {
        if (!FootswitchCanEdit)
            return;

        Tap(this, new RoutedEventArgs());
    }


    // TIME SIGNATURE
    public void SetMeterFromFootswitch(int meter)
    {
        if (!FootswitchCanEdit)
            return;

        if (meter < 3 || meter > 6)
            return;

        ChangeMeter(meter);
    }


    // METRONOME
    public void ToggleMetronomeFromFootswitch()
    {
        if (busy)
            return;

        Metronome(this, new RoutedEventArgs());
    }


    // COUNT IN
    public void ToggleCountInFromFootswitch()
    {
        if (!FootswitchCanEdit)
            return;

        ToggleCountIn(this, new RoutedEventArgs());
    }


    // PLAY / STOP
    public async Task TogglePlaybackFromFootswitchAsync()
    {
        if (IsPlaying)
        {
            Stop();
            return;
        }

        if (busy || preparingAudio)
            return;

        // Prepare existing Drum Editor audio
        if (audio?.Connected != true)
        {
            await PrepareAudio();
        }

        if (busy || preparingAudio)
            return;

        if (audio?.Connected != true)
            return;

        // Use original playback functionality
        TogglePlayback(this, new RoutedEventArgs());
    }



   
    // END SHARED DRUM CONTROLS
   
    static async Task<bool> WaitUntil(Func<bool> condition, int timeoutMilliseconds)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > timeoutMilliseconds) return false;
            await Task.Delay(2);
        }
        return true;
    }

    public Task<bool> CanCloseAsync() => Task.FromResult(!busy && !preparingAudio);

    private bool disposed;
    public void Dispose()
    {
        if (disposed) return;
        disposed = true;
        SaveUiPreferences();
        timer.Stop();
        audio?.Dispose();
        DisposeTrackpad();
    }
}
