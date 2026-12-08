using System.Text.Json;

namespace ChordDetection.Evaluation.Suite;

/// <summary>One registered dataset. Kind: guitarset / spliced / own. Split: tune (調整用) / test (最終評価用) / all.</summary>
public sealed record DatasetEntry
{
    public string Name { get; init; } = "";
    public string Kind { get; init; } = "";
    public string Split { get; init; } = "test";
    /// <summary>spliced: beat1 / beat2 / bar.</summary>
    public string? Pattern { get; init; }
    /// <summary>own: the folder (default datasets/own).</summary>
    public string? Path { get; init; }
    /// <summary>speed (slow / fast), brushing (few / many / unknown), genre, …</summary>
    public Dictionary<string, string> Tags { get; init; } = [];
}

/// <summary>
/// One candidate setting of the beat-wise method on top of the recommended values. Stay: fixed / fromChanges / estimated.
/// A list in Choose ("value", "gain" or "prior") is chosen on the experiment's tuning data.
/// </summary>
public sealed record CandidateEntry
{
    public string Name { get; init; } = "";
    public string Stay { get; init; } = "fixed";
    public double Value { get; init; } = 0.97;
    public double Gain { get; init; } = 1.0;
    public double Prior { get; init; } = 8;
    public bool StartHigh { get; init; } = true;
    public string? ChooseParameter { get; init; }
    public double[] Choose { get; init; } = [];
    /// <summary>Shown and judged, but only for reference (never "adopted").</summary>
    public bool Reference { get; init; }
}

public sealed record ExperimentEntry
{
    public string Name { get; init; } = "";
    public string Baseline { get; init; } = "";
    public string[] Targets { get; init; } = [];
    public string[] Guards { get; init; } = [];
    /// <summary>Datasets on which a Choose list is decided (tuning split only).</summary>
    public string[] TuneOn { get; init; } = [];
    /// <summary>"all": every judged target must pass; "any": one is enough.</summary>
    public string TargetRule { get; init; } = "all";
    public CandidateEntry[] Candidates { get; init; } = [];
}

public sealed record SuiteConfig
{
    public string GuitarSetRoot { get; init; } = "datasets/guitarset";
    public string SplicedRoot { get; init; } = "datasets/spliced";
    public string Out { get; init; } = "eval_results/suite";
    public string GoldenDir { get; init; } = "eval_results/suite/golden";
    /// <summary>"own/&lt;name&gt;" entries whose chord sequence is kept for the regression check.</summary>
    public string[] Golden { get; init; } = [];
    public Thresholds Thresholds { get; init; } = new();
    public MetricOptions Metrics { get; init; } = new();
    public SpliceSettings Spliced { get; init; } = new();
    public DatasetEntry[] Datasets { get; init; } = [];
    public ExperimentEntry[] Experiments { get; init; } = [];

    public static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true, ReadCommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true, WriteIndented = true,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    public static SuiteConfig Load(string path) =>
        JsonSerializer.Deserialize<SuiteConfig>(File.ReadAllText(path), Json) ?? throw new InvalidDataException($"{path} を読めません");
}
