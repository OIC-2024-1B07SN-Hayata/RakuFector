namespace DrumEditor.Domain;

public static class DrumKits
{
    public const string Standard = "standard";
    public static IReadOnlyList<(string Id, string Name)> All { get; } =
        [(Standard, "標準"), ("acoustic", "バンド向けアコースティック"), ("electronic", "電子"), ("rock", "ロック"), ("jazz", "ジャズ"), ("pop", "ポップス")];

    public static bool ValidId(string? id) => id is { Length: > 0 and <= 48 }
        && id.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_');
}

