using System;
using System.Collections.Generic;  
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;        
using FXForge.Models;
using Microsoft.Win32;
using DrumEditor.Views;
namespace FXForge.Views;

public partial class FootswitchPage : UserControl, INotifyPropertyChanged
{
    public static readonly string[] LoopAssignments =
    [
        "LOOP1",
        "LOOP2",
        "LOOP3"
    ];

   public ObservableCollection<string> Assignments { get; } =
        new()
        {
            "-- NONE --"
        };

    public void LoadEffectAssignments(
        ObservableCollection<EffectItem> effects)
    {
        Assignments.Clear();
        Assignments.Add("-- NONE --");

        foreach (var effect in effects)
        {
            if(effect.SlotName is "INPUT" or "OUTPUT")
                continue;

            if (effect.AvailablePresets.Count > 0)
            {
                foreach (var preset in effect.AvailablePresets)
                {
                    string name = effect.SlotName == "DELAY"
                        ?$"{preset.ShortName} Delay"
                        : preset.ShortName;

                    if (!Assignments.Contains(name))
                        Assignments.Add(name);
                }
            }
            else
            {
               if (!Assignments.Contains(effect.ShortName))
                    Assignments.Add(effect.ShortName);
            }
        }

        Assignments.Add("Next Preset");
        Assignments.Add("Previous Preset");

        for (int i = 1; i <= 5; i++)
         Assignments.Add($"Preset{i}");
        Assignments.Add("Tuner");

        foreach (var loop in LoopAssignments)
            Assignments.Add(loop);
        
    }

    public int[] PhysicalCounts { get; } =
        Enumerable.Range(1, 10).ToArray();

    public ObservableCollection<FootSwitchSetting> Switches { get; } =
        new();

    private ObservableCollection<EffectItem>? _signalEffects;

    public ObservableCollection<EffectItem>? SignalEffects
    {
        get => _signalEffects;
        set
        {
            if (ReferenceEquals(_signalEffects, value))
                return;

            _signalEffects = value;
            Notify();
        }
    }

    // 実際の音声操作と画面遷移はMainWindowに委譲する。
    public Func<string, int, FootswitchActionResult>? ExecuteAction
    {
        get;
        set;
    }

    private int _physicalCount = 3;

    public int PhysicalCount
    {
        get => _physicalCount;
        set
        {
            int count = Math.Clamp(value, 1, 10);

            if (_physicalCount == count)
                return;

            _physicalCount = count;

            while (Switches.Count > count)
                Switches.RemoveAt(Switches.Count - 1);

            if (Switches.Count == 0)
                Switches.Add(new FootSwitchSetting { Number = 1 });

            Notify();
            RefreshStatus();
        }
    }

    private int _currentPreset = 2;

    public int CurrentPreset
    {
        get => _currentPreset;
        private set
        {
            if (_currentPreset == value)
                return;

            _currentPreset = value;
            Notify();
        }
    }

    private string _statusText = "";

    public string StatusText
    {
        get => _statusText;
        private set
        {
            _statusText = value;
            Notify();
        }
    }

    public bool CanAdd => Switches.Count < PhysicalCount;

    public bool CanRemove => Switches.Count > 1;
   
    // CONNECTION TO ORIGINAL DRUM EDITOR
    

    private DrumEditorView? _drumEditor;

    public void ConnectDrumEditor(DrumEditorView drum)
    {
        if (_drumEditor != null)
        {
            _drumEditor.FootswitchStateChanged -= SyncDrumBpm;
        }

        _drumEditor = drum;

        _drumEditor.FootswitchStateChanged += SyncDrumBpm;

        SyncDrumBpm();
    }
  
    // SYNCHRONIZE BPM WITH DRUM EDITOR
    

    private void SyncDrumBpm()
    {
        if (_drumEditor == null)
            return;

        
        FsDrumBpmText.Text = _drumEditor.Bpm.ToString();

        
        FsDrumBpmUp.IsEnabled =
            _drumEditor.FootswitchCanEdit &&
            _drumEditor.Bpm < 300;

        FsDrumBpmDown.IsEnabled =
            _drumEditor.FootswitchCanEdit &&
            _drumEditor.Bpm > 1;

        Button[] meterButtons =
{
    FsDrumThreeFour,
    FsDrumFourFour,
    FsDrumFiveFour,
    FsDrumSixFour
};

        int[] meters = { 3, 4, 5, 6 };

        for (int i = 0; i < meterButtons.Length; i++)
        {
            bool selected = meters[i] == _drumEditor.BeatsPerBar;

            meterButtons[i].Background =
                new System.Windows.Media.SolidColorBrush(
                    selected
                        ? System.Windows.Media.Color.FromRgb(39, 214, 155)
                        : System.Windows.Media.Color.FromRgb(23, 58, 48));

            meterButtons[i].Foreground =
                new System.Windows.Media.SolidColorBrush(
                    selected
                        ? System.Windows.Media.Color.FromRgb(16, 24, 32)
                        : System.Windows.Media.Color.FromRgb(215, 250, 232));

            meterButtons[i].IsEnabled =
                _drumEditor.FootswitchCanEdit;
        }
            bool metroOn = _drumEditor.MetronomeEnabled;

            FsDrumMetronome.Background =
                new System.Windows.Media.SolidColorBrush(
                    metroOn
                        ? System.Windows.Media.Color.FromRgb(39, 214, 155)
                        : System.Windows.Media.Color.FromRgb(23, 58, 48));

            FsDrumMetronome.Foreground =
                new System.Windows.Media.SolidColorBrush(
                    metroOn
                        ? System.Windows.Media.Color.FromRgb(16, 24, 32)
                        : System.Windows.Media.Color.FromRgb(215, 250, 232));

            FsDrumMetronome.ToolTip =
                metroOn ? "Metronome ON" : "Metronome OFF";

            bool drumPlaying = _drumEditor.FootswitchIsPlaying;

           
            FsDrumPlay.Content = drumPlaying ? "■" : "▶";

           
            FsDrumPlay.Background =
                new System.Windows.Media.SolidColorBrush(
                    drumPlaying
                        ? System.Windows.Media.Color.FromRgb(39, 214, 155)
                        : System.Windows.Media.Color.FromRgb(23, 58, 48));

            
            FsDrumPlay.Foreground =
                new System.Windows.Media.SolidColorBrush(
                    drumPlaying
                        ? System.Windows.Media.Color.FromRgb(16, 24, 32)
                        : System.Windows.Media.Color.FromRgb(215, 250, 232));

            FsDrumPlay.IsEnabled =
                _drumEditor.FootswitchCanTogglePlayback;




        FsDrumPlay.ToolTip = drumPlaying ? "Stop" : "Play";



        // COUNT-IN SYNCHRONIZATION

        bool countIn = _drumEditor.FootswitchCountInEnabled;

        FsDrumCl.Content = "CI";

       
        FsDrumCl.ToolTip =
            countIn ? "Count-In ON" : "Count-In OFF";

      
        FsDrumCl.IsEnabled =
            _drumEditor.FootswitchCanEdit;

     
        FsDrumCl.Background =
            new System.Windows.Media.SolidColorBrush(
                countIn
                    ? System.Windows.Media.Color.FromRgb(39, 214, 155)
                    : System.Windows.Media.Color.FromRgb(23, 58, 48));

        FsDrumCl.Foreground =
            new System.Windows.Media.SolidColorBrush(
                countIn
                    ? System.Windows.Media.Color.FromRgb(16, 24, 32)
                    : System.Windows.Media.Color.FromRgb(215, 250, 232));
    }
    public FootswitchPage()
    {
        InitializeComponent();

        FsDrumBpmUp.Click += (_, _) =>
    _drumEditor?.ChangeBpmFromFootswitch(1);

        FsDrumBpmDown.Click += (_, _) =>
            _drumEditor?.ChangeBpmFromFootswitch(-1);

        // TAP BPM - Original Drum Editor
        FsDrumTap.Click += (_, _) =>
            _drumEditor?.TapBpmFromFootswitch();

       
        // TIME SIGNATURE - ORIGINAL DRUM EDITOR
       

        FsDrumThreeFour.Click += (_, _) =>
            _drumEditor?.SetMeterFromFootswitch(3);

        FsDrumFourFour.Click += (_, _) =>
            _drumEditor?.SetMeterFromFootswitch(4);

        FsDrumFiveFour.Click += (_, _) =>
            _drumEditor?.SetMeterFromFootswitch(5);

        FsDrumSixFour.Click += (_, _) =>
            _drumEditor?.SetMeterFromFootswitch(6);

        FsDrumMetronome.Click += (_, _) =>
            _drumEditor?.ToggleMetronomeFromFootswitch();

        FsDrumPlay.Click += async (_, _) =>
        {
            if (_drumEditor != null)
            {
                await _drumEditor.TogglePlaybackFromFootswitchAsync();
            }
        };

        // COUNT-IN - ORIGINAL DRUM EDITOR
        FsDrumCl.Click += (_, _) =>
            _drumEditor?.ToggleCountInFromFootswitch();

        Switches.Add(new FootSwitchSetting { Number = 1 });
        Switches.Add(new FootSwitchSetting { Number = 2 });
        Switches.Add(new FootSwitchSetting { Number = 3 });

        DataContext = this;

        RefreshStatus();
    }

    public void SetEmbeddedMode(bool embedded)
    {
        HeaderRow.Height = embedded
            ? new GridLength(0)
            : new GridLength(112);

        FooterRow.Height = embedded
            ? new GridLength(0)
            : new GridLength(118);
    }

    private static string? GetEffectAssignment(EffectItem effect)
    {
        return effect.SlotName switch
        {
            "DRIVE A" => effect.ShortName,
            "DRIVE B" => effect.ShortName,
            "AMP" => effect.ShortName,
            "DELAY" => $"{effect.ShortName} Delay",
            _ => null
        };
    }

    private void SwitchCard_DragOver(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;

        if (sender is Border { DataContext: FootSwitchSetting } &&
            (e.AllowedEffects & DragDropEffects.Copy) != 0 &&
            e.Data.GetData(typeof(EffectItem)) is EffectItem effect &&
            GetEffectAssignment(effect) is not null)
        {
            e.Effects = DragDropEffects.Copy;
        }

        e.Handled = true;
    }

    private void SwitchCard_Drop(object sender, DragEventArgs e)
    {
        e.Effects = DragDropEffects.None;

        if (sender is Border { DataContext: FootSwitchSetting setting } &&
            (e.AllowedEffects & DragDropEffects.Copy) != 0 &&
            e.Data.GetData(typeof(EffectItem)) is EffectItem effect &&
            GetEffectAssignment(effect) is string assignment)
        {
            setting.Assignment = assignment;
            setting.IsLit = false;
            setting.Status = $"{effect.ShortName} READY";

            RefreshStatus(
                $"SW-{setting.Number}: {effect.ShortName} ASSIGNED");

            e.Effects = DragDropEffects.Copy;
        }

        e.Handled = true;
    }

    private void RefreshStatus(string? message = null)
    {
        Notify(nameof(CanAdd));
        Notify(nameof(CanRemove));

        StatusText = message ??
            $"{Switches.Count}/{PhysicalCount} switches" +
            $"  |  Keyboard: F1–F3  |  Preset: {CurrentPreset}";
    }

    private void Add_Click(object sender, RoutedEventArgs e)
    {
        if (!CanAdd)
            return;

        Switches.Add(new FootSwitchSetting
        {
            Number = Switches.Count + 1
        });

        RefreshStatus();
    }

    private void Remove_Click(object sender, RoutedEventArgs e)
    {
        if (!CanRemove)
            return;

        Switches.RemoveAt(Switches.Count - 1);
        RefreshStatus();
    }

    private void Switch_Click(object sender, RoutedEventArgs e)
    {
        if (sender is Button { Tag: FootSwitchSetting setting })
            PressSwitch(setting);
    }

    private void PressSwitch(FootSwitchSetting setting)
    {
        if (setting.Assignment == "-- NONE --")
        {
            setting.IsLit = false;
            setting.Status = "UNASSIGNED";

            RefreshStatus($"SW-{setting.Number}: UNASSIGNED");
            return;
        }

        try
        {
            var result =
                ExecuteAction?.Invoke(setting.Assignment, CurrentPreset)
                ?? new FootswitchActionResult("操作先が未接続です");

            setting.Status = result.Status;
            setting.IsLit = result.IsLit;

            if (result.PresetNumber is >= 1 and <= 5)
                CurrentPreset = result.PresetNumber.Value;

            RefreshStatus(
                $"SW-{setting.Number}: {result.Status}" +
                $"  |  Preset: {CurrentPreset}" +
                $"  |  {Switches.Count}/{PhysicalCount} switches");
        }
        catch (Exception ex)
        {
            setting.IsLit = false;
            setting.Status = "ERROR: " + ex.Message;

            RefreshStatus($"SW-{setting.Number}: {setting.Status}");
        }
    }

    public bool TryHandleKey(KeyEventArgs e)
    {
        if (Keyboard.Modifiers != ModifierKeys.None)
            return false;

        Key key = e.Key == Key.System ? e.SystemKey : e.Key;

        int number = key switch
        {
            Key.F1 => 1,
            Key.F2 => 2,
            Key.F3 => 3,
            _ => 0
        };

        if (number < 1 || number > Switches.Count)
            return false;

        var setting = Switches[number - 1];

        // キー長押しによる録音・停止の連続実行を防ぐ。
        if (!e.IsRepeat || !LoopAssignments.Contains(setting.Assignment))
            PressSwitch(setting);

        return true;
    }

    private void Save_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new SaveFileDialog
        {
            Filter = "Footswitch settings (*.json)|*.json",
            FileName = "footswitch_settings.json"
        };

        var owner = Window.GetWindow(this);

        bool? accepted = owner is null
            ? dialog.ShowDialog()
            : dialog.ShowDialog(owner);

        if (accepted != true)
            return;

        try
        {
            var configuration = new FootSwitchSettingsFile
            {
                PhysicalCount = PhysicalCount,
                Switches = Switches.ToList()
            };

            string json = JsonSerializer.Serialize(
                configuration,
                new JsonSerializerOptions
                {
                    WriteIndented = true
                });

            File.WriteAllText(dialog.FileName, json);

            RefreshStatus("フットスイッチの設定を保存しました。");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                "保存に失敗しました",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void Load_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFileDialog
        {
            Filter = "Footswitch settings (*.json)|*.json"
        };

        var owner = Window.GetWindow(this);

        bool? accepted = owner is null
            ? dialog.ShowDialog()
            : dialog.ShowDialog(owner);

        if (accepted != true)
            return;

        try
        {
            var configuration =
                JsonSerializer.Deserialize<FootSwitchSettingsFile>(
                    File.ReadAllText(dialog.FileName),
                    new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });

            if (configuration is null)
                throw new InvalidDataException("設定ファイルが空です。");

            // 添付版と同じく、JSON読込時は3スイッチで復元する。
            PhysicalCount = 3;
            Switches.Clear();

            foreach (var loaded in
                     (configuration.Switches ?? new()).Take(PhysicalCount))
            {
                if (loaded is null)
                    continue;

                var item = new FootSwitchSetting
                {
                    Number = Switches.Count + 1
                };

                item.Assignment = Assignments.Contains(loaded.Assignment)
                    ? loaded.Assignment
                    : "-- NONE --";

                Switches.Add(item);
            }

            while (Switches.Count < 3)
            {
                Switches.Add(new FootSwitchSetting
                {
                    Number = Switches.Count + 1
                });
            }

            RefreshStatus(
                "設定を読み込みました（音作りのON/OFF状態は変更しません）。");
        }
        catch (Exception ex)
        {
            MessageBox.Show(
                ex.Message,
                "読込に失敗しました",
                MessageBoxButton.OK,
                MessageBoxImage.Error);
        }
    }

    private void Help_Click(object sender, RoutedEventArgs e)
    {
        MessageBox.Show(
            "割り当て一覧から機能を選択してください。\n" +
            "音作りのカードをスイッチのカードへドロップしても割り当てできます。\n\n" +
            "丸いボタン、またはF1～F3でSW-1～SW-3を操作します。\n" +
            "DRIVE A／DRIVE Bは各スロットのON/OFFに対応します。\n\n" +
            "LOOP1～3は、空なら録音開始、録音中なら停止・保存、" +
            "保存済みなら再生／停止を切り替えます。\n" +
            "カウントインと録り直しは上部のチェックで指定します。\n\n" +
            "この画面のSAVE／LOADはJSON保存・読込です。\n" +
            "上部のプリセット保存は音作りと割り当てを一緒に保存します。\n" +
            "Reverb／Chorusは既存の実装状況に従います。",
            "フットスイッチ",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Notify([CallerMemberName] string? name = null)
    {
        PropertyChanged?.Invoke(
            this,
            new PropertyChangedEventArgs(name));
    }
}