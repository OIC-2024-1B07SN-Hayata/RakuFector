using System;
using System.IO;
using System.Linq;
using FXForge.Data;
using FXForge.Models;

namespace FXForge.Views;

public partial class FootswitchPage
{
    public PresetFootswitchSettings CapturePresetSettings()
    {
        Dispatcher.VerifyAccess();

        var value = new PresetFootswitchSettings(
            PhysicalCount,
            Switches.Select(
                x => new PresetFootswitchAssignment(
                    x.Number,
                    x.Assignment))
                .ToArray())
            .Snapshot();

        ValidateAssignments(value);

        return value;
    }

    private void ValidateAssignments(
        PresetFootswitchSettings value)
    {
        foreach (var item in value.Switches)
        {
            if (!Assignments.Contains(
                    item.Assignment,
                    StringComparer.Ordinal))
            {
                throw new InvalidDataException(
                    $"このバージョンでは使用できない割り当てです：{item.Assignment}");
            }
        }
    }

    public void ApplyToneAndFootswitchPreset(
        SavedTone preset,
        Action<SavedTone> applyTone)
    {
        Dispatcher.VerifyAccess();

        ArgumentNullException.ThrowIfNull(preset);
        ArgumentNullException.ThrowIfNull(applyTone);

        RakufekutaDatabase.Validate(preset);

        var value = preset.Footswitch?.Snapshot();

        if (value is null)
        {
            // 旧プリセットでは現在の割り当てを維持する。
            applyTone(preset);
            return;
        }

        ValidateAssignments(value);

        // 設定反映前に全項目を生成する。
        // 割り当て操作そのものは実行しない。
        var next = value.Switches.Select(
            x => new FootSwitchSetting
            {
                Number = x.Number,
                Assignment = x.Assignment,
                IsLit = false,
                Status = x.Assignment == "-- NONE --"
                    ? "UNASSIGNED"
                    : "READY"
            })
            .ToArray();

        var previous = Switches.ToArray();

        int previousCount = _physicalCount;
        string previousStatus = StatusText;

        try
        {
            _physicalCount = value.PhysicalCount;

            Switches.Clear();

            foreach (var item in next)
                Switches.Add(item);

            Notify(nameof(PhysicalCount));

            RefreshStatus(
                "音色プリセットのフットスイッチ設定を読み込みました。");

            // 音作り側は既存のApplySavedPresetで反映する。
            // 音作り側の適用失敗時には、既存のロールバックが働く。
            applyTone(preset);
        }
        catch
        {
            // フットスイッチ側も変更前の状態へ戻す。
            _physicalCount = previousCount;

            Switches.Clear();

            foreach (var item in previous)
                Switches.Add(item);

            Notify(nameof(PhysicalCount));
            RefreshStatus(previousStatus);

            throw;
        }
    }
}