using System;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using FXForge.Data;

namespace FXForge;

public partial class MainWindow
{
    private readonly RakufekutaDatabase _presetDatabase = new();

    private PresetListItem? _loadedPreset;
    private Button? _deletePresetButton;

    private bool _presetBusy;
    private bool _updatingPresetList;
    private bool _presetEventsAttached;
    private bool _presetWindowClosed;
    private bool _reopeningPresetList;

    private bool PresetOperationUnavailable =>
        _presetBusy ||
        _checkingClose ||
        _presetWindowClosed;

    private void PresetShell_Loaded(object sender, RoutedEventArgs e)
    {
        if (_presetEventsAttached)
            return;

        _presetEventsAttached = true;

        Closed += (_, _) => _presetWindowClosed = true;

        var menu = new ContextMenu();

        var saveAs = new MenuItem
        {
            Header = "別名で新規保存…"
        };

        saveAs.Click += async (_, _) =>
            await SavePresetAsync(true);

        menu.Items.Add(saveAs);
        SavePresetButton.ContextMenu = menu;

        // 削除 → 保存 → プリセット一覧の順に配置する。
        if (SavePresetButton.Parent is Panel panel)
        {
            _deletePresetButton = new Button
            {
                Content = "削除",
                MinWidth = 64,
                Margin = new Thickness(0, 0, 10, 0),
                VerticalAlignment = VerticalAlignment.Center
            };

            _deletePresetButton.Click += DeletePreset_Click;

            int index = panel.Children.IndexOf(SavePresetButton);

            panel.Children.Insert(index, _deletePresetButton);
        }

        SetPresetBusy(false);
        UpdatePresetHints();
    }

    private void SetPresetBusy(bool busy)
    {
        _presetBusy = busy;

        SavePresetButton.IsEnabled = !busy;
        PresetComboBox.IsEnabled = !busy;

        if (_deletePresetButton is not null)
        {
            _deletePresetButton.IsEnabled =
                !busy && _loadedPreset is not null;
        }
    }

    private void UpdatePresetHints()
    {
        SavePresetButton.Content = "保存";

        SavePresetButton.ToolTip = _loadedPreset is null
            ? "名前を付けて新規保存します。"
            : $"「{_loadedPreset.Name}」を更新します。\n" +
              "右クリックで別名の新規保存ができます。";

        PresetComboBox.ToolTip =
            (_loadedPreset is null
                ? "更新対象は未選択です。"
                : $"更新対象: {_loadedPreset.Name}" +
                  $"（ID: {_loadedPreset.Id}）")
            + "\n"
            + _presetDatabase.DatabasePath;

        if (_deletePresetButton is not null)
        {
            _deletePresetButton.IsEnabled =
                !_presetBusy && _loadedPreset is not null;

            _deletePresetButton.ToolTip = _loadedPreset is null
                ? "削除するプリセットを一覧から選択してください。"
                : $"「{_loadedPreset.Name}」を削除します。";
        }
    }

    private void PresetMessage(
        string message,
        string title,
        MessageBoxImage icon = MessageBoxImage.Information)
    {
        if (_presetWindowClosed)
            return;

        MessageBox.Show(
            this,
            message,
            title,
            MessageBoxButton.OK,
            icon);
    }

    private async void SavePreset_Click(
        object sender,
        RoutedEventArgs e)
    {
        await SavePresetAsync(false);
    }

    private async Task SavePresetAsync(bool forceNew)
    {
        if (PresetOperationUnavailable)
            return;

        SetPresetBusy(true);

        try
        {
            PresetListItem? target = forceNew ? null : _loadedPreset;

            bool updating = target is not null;
            string name;

            if (target is null)
            {
                string previousName = "";

                while (true)
                {
                    string? entered = AskPresetName(previousName);

                    if (entered is null)
                        return;

                    previousName = entered;

                    var items = await _presetDatabase.ListAsync();

                    if (_presetWindowClosed || _checkingClose)
                        return;

                    bool duplicate = items.Any(
                        x => string.Equals(
                            x.Name,
                            entered,
                            StringComparison.Ordinal));

                    if (duplicate)
                    {
                        PresetMessage(
                            $"「{entered}」は既に登録されています。\n" +
                            "別の名前を入力してください。\n" +
                            "既存の音色を更新する場合は、" +
                            "一覧で選択して「保存」を押してください。",
                            "同じ名前では新規保存できません",
                            MessageBoxImage.Warning);

                        continue;
                    }

                    name = entered;
                    break;
                }
            }
            else
            {
                name = target.Name;

                var items = await _presetDatabase.ListAsync();

                if (_presetWindowClosed || _checkingClose)
                    return;

                if (!items.Any(x => x.Id == target.Id))
                {
                    _loadedPreset = null;

                    await RefreshPresetListAsync();
                    UpdatePresetHints();

                    PresetMessage(
                        "更新対象が見つかりません。\n" +
                        "一覧から選び直すか、" +
                        "現在の音作りを新規保存してください。",
                        "更新できません",
                        MessageBoxImage.Warning);

                    return;
                }
            }

            if (_presetWindowClosed || _checkingClose)
                return;

            // UIスレッドで音作りと割り当てのスナップショットを取得する。
            var snapshot = _tone.CapturePreset() with
            {
                Footswitch = _foot.CapturePresetSettings()
            };

            if (target is null)
            {
                long id = await _presetDatabase.SaveNewAsync(
                    name,
                    snapshot);

                target = new PresetListItem(id, name);
            }
            else
            {
                await _presetDatabase.UpdateAsync(
                    target.Id,
                    snapshot);
            }

            if (_presetWindowClosed)
                return;

            // DB保存に成功してから更新対象を変更する。
            _loadedPreset = target;
            UpdatePresetHints();

            try
            {
                await RefreshPresetListAsync();
            }
            catch (Exception ex)
            {
                PresetMessage(
                    "保存は完了しましたが、一覧の更新に失敗しました。\n" +
                    "プルダウンを開いて再取得してください。\n\n" +
                    ex.Message,
                    "保存完了・一覧更新エラー",
                    MessageBoxImage.Warning);

                return;
            }

            PresetMessage(
                $"「{target.Name}」を" +
                $"{(updating ? "更新" : "新規保存")}しました。",
                "プリセット保存");
        }
        catch (Exception ex)
        {
            PresetMessage(
                "プリセットを保存できませんでした。\n\n" +
                ex.Message,
                "保存エラー",
                MessageBoxImage.Error);
        }
        finally
        {
            if (!_presetWindowClosed)
                SetPresetBusy(false);
        }
    }

    private async void DeletePreset_Click(
        object sender,
        RoutedEventArgs e)
    {
        if (PresetOperationUnavailable ||
            _loadedPreset is not { } target)
        {
            return;
        }

        SetPresetBusy(true);

        try
        {
            var answer = MessageBox.Show(
                this,
                $"「{target.Name}」を削除しますか？\n\n" +
                "保存済みの音色と関連設定を削除します。" +
                "元に戻すことはできません。\n" +
                "現在の音作りとフットスイッチ割り当てはそのまま残ります。",
                "プリセット削除の確認",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);

            if (answer != MessageBoxResult.Yes ||
                _presetWindowClosed ||
                _checkingClose)
            {
                return;
            }

            bool deleted = await _presetDatabase.DeletePresetAsync(
                target.Id,
                target.Name);

            if (_presetWindowClosed)
                return;

            // 現在の音作りと割り当てを維持し、保存先の選択だけ解除する。
            _loadedPreset = null;

            _updatingPresetList = true;

            try
            {
                PresetComboBox.SelectedItem = null;
                PresetComboBox.ItemsSource = null;
            }
            finally
            {
                _updatingPresetList = false;
            }

            UpdatePresetHints();

            try
            {
                await RefreshPresetListAsync();
            }
            catch (Exception ex)
            {
                PresetMessage(
                    (deleted
                        ? "削除は完了しました。"
                        : "対象は既に削除または変更されています。")
                    + "\n一覧の再取得に失敗しました。" +
                    "プルダウンを開いて再取得してください。\n\n"
                    + ex.Message,
                    "一覧更新エラー",
                    MessageBoxImage.Warning);

                return;
            }

            PresetMessage(
                deleted
                    ? $"「{target.Name}」を削除しました。\n" +
                      "現在の音作りは残っています。" +
                      "次の「保存」は新規保存になります。"
                    : "対象は既に削除または変更されていました。" +
                      "一覧を更新しました。",
                "プリセット削除");
        }
        catch (Exception ex)
        {
            PresetMessage(
                "プリセットを削除できませんでした。\n" +
                "関連データの削除は取り消されました。\n" +
                "他のプリセットから参照されている場合も削除できません。\n\n" +
                ex.Message,
                "削除エラー",
                MessageBoxImage.Error);
        }
        finally
        {
            if (!_presetWindowClosed)
                SetPresetBusy(false);
        }
    }

    private async void PresetComboBox_DropDownOpened(
        object? sender,
        EventArgs e)
    {
        if (_reopeningPresetList || PresetOperationUnavailable)
            return;

        PresetComboBox.IsDropDownOpen = false;

        SetPresetBusy(true);

        try
        {
            await RefreshPresetListAsync(true);

            if (_presetWindowClosed || _checkingClose)
                return;

            if (PresetComboBox.Items.Count == 0)
            {
                PresetMessage(
                    "保存済みのプリセットはありません。",
                    "プリセット一覧");

                return;
            }

            SetPresetBusy(false);

            _reopeningPresetList = true;

            try
            {
                PresetComboBox.IsDropDownOpen = true;
            }
            finally
            {
                _reopeningPresetList = false;
            }
        }
        catch (Exception ex)
        {
            PresetMessage(
                "プリセット一覧を取得できませんでした。\n\n" +
                ex.Message,
                "一覧取得エラー",
                MessageBoxImage.Error);
        }
        finally
        {
            if (!_presetWindowClosed)
                SetPresetBusy(false);
        }
    }

    private async Task RefreshPresetListAsync(
        bool clearSelection = false)
    {
        var items = await _presetDatabase.ListAsync();

        if (_presetWindowClosed)
            return;

        _updatingPresetList = true;

        try
        {
            PresetComboBox.ItemsSource = items;

            PresetComboBox.SelectedItem = clearSelection
                ? null
                : items.FirstOrDefault(
                    x => x.Id == _loadedPreset?.Id);
        }
        finally
        {
            _updatingPresetList = false;
        }
    }

    private async void PresetComboBox_SelectionChanged(
        object sender,
        SelectionChangedEventArgs e)
    {
        if (_updatingPresetList ||
            PresetOperationUnavailable ||
            PresetComboBox.SelectedItem is not PresetListItem item)
        {
            return;
        }

        PresetComboBox.IsDropDownOpen = false;

        SetPresetBusy(true);

        bool applied = false;

        try
        {
            var preset = await _presetDatabase.LoadAsync(item.Id);

            if (_presetWindowClosed || _checkingClose)
                return;

            // 前回追加したpartialファイルの処理を利用する。
            _foot.ApplyToneAndFootswitchPreset(
                preset,
                _tone.ApplySavedPreset);

            _loadedPreset = item;
            applied = true;

            UpdatePresetHints();
        }
        catch (Exception ex)
        {
            PresetMessage(
                "プリセットを読み込めませんでした。\n\n" +
                ex.Message,
                "読込エラー",
                MessageBoxImage.Error);
        }
        finally
        {
            if (!_presetWindowClosed)
            {
                if (!applied)
                {
                    _updatingPresetList = true;

                    try
                    {
                        PresetComboBox.SelectedItem =
                            PresetComboBox.Items
                                .OfType<PresetListItem>()
                                .FirstOrDefault(
                                    x => x.Id == _loadedPreset?.Id);
                    }
                    finally
                    {
                        _updatingPresetList = false;
                    }
                }

                SetPresetBusy(false);
            }
        }
    }

    private string? AskPresetName(string initialName = "")
    {
        var panel = new StackPanel
        {
            Margin = new Thickness(20)
        };

        panel.Children.Add(new TextBlock
        {
            Text = "プリセット名（1～80文字・同名は新規登録できません）",
            Margin = new Thickness(0, 0, 0, 12),
            TextWrapping = TextWrapping.Wrap
        });

        var nameBox = new TextBox
        {
            Text = initialName,
            MaxLength = 80,
            MinHeight = 30
        };

        panel.Children.Add(nameBox);

        var buttons = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            HorizontalAlignment = HorizontalAlignment.Right,
            Margin = new Thickness(0, 18, 0, 0)
        };

        var save = new Button
        {
            Content = "新規保存",
            IsDefault = true,
            MinWidth = 90,
            Margin = new Thickness(0, 0, 8, 0)
        };

        var cancel = new Button
        {
            Content = "キャンセル",
            IsCancel = true,
            MinWidth = 90
        };

        buttons.Children.Add(save);
        buttons.Children.Add(cancel);
        panel.Children.Add(buttons);

        var dialog = new Window
        {
            Owner = this,
            Title = "プリセットを新規保存",
            Width = 460,
            SizeToContent = SizeToContent.Height,
            ResizeMode = ResizeMode.NoResize,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            Content = panel,
            ShowInTaskbar = false
        };

        save.Click += (_, _) =>
        {
            string name = nameBox.Text.Trim();

            if (name.Length is < 1 or > 80)
            {
                MessageBox.Show(
                    dialog,
                    "空白だけの名前は使用できません。\n" +
                    "1～80文字で入力してください。",
                    "名前の確認",
                    MessageBoxButton.OK,
                    MessageBoxImage.Warning);

                nameBox.Focus();
                nameBox.SelectAll();
                return;
            }

            dialog.DialogResult = true;
        };

        dialog.Loaded += (_, _) =>
        {
            Keyboard.Focus(nameBox);
            nameBox.SelectAll();
        };

        return dialog.ShowDialog() == true
            ? nameBox.Text.Trim()
            : null;
    }
}