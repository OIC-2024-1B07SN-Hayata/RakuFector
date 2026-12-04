using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace FXForge.Data;

public sealed record PresetFootswitchAssignment(
    int Number,
    string Assignment);

public sealed record PresetFootswitchSettings(
    int PhysicalCount,
    IReadOnlyList<PresetFootswitchAssignment> Switches)
{
    public PresetFootswitchSettings Snapshot()
    {
        if (PhysicalCount is < 1 or > 10 ||
            Switches is null ||
            Switches.Count < 1 ||
            Switches.Count > PhysicalCount)
        {
            throw new InvalidDataException(
                "フットスイッチの数は1～10、表示数は機器数以下にしてください。");
        }

        var copy = Switches.ToArray();

        for (int i = 0; i < copy.Length; i++)
        {
            if (copy[i] is null ||
                copy[i].Number != i + 1 ||
                string.IsNullOrWhiteSpace(copy[i].Assignment) ||
                copy[i].Assignment.Length > 80)
            {
                throw new InvalidDataException(
                    "フットスイッチの番号または割り当てが不正です。");
            }
        }

        return new PresetFootswitchSettings(
            PhysicalCount,
            copy);
    }
}