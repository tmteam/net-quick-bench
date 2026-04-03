using System;
using System.Collections.Generic;
using System.Linq;

namespace QuickBench;

// ═══════════════════════════════════════════════════════════
// Input model
// ═══════════════════════════════════════════════════════════

public interface IBenchOperation {
    /// <summary>Tags for grouping. 1 tag = flat, 2 tags = row×column, 3+ = section×row×column.</summary>
    string[] Tags { get; }
    void Perform();
}

public static class BenchOp {
    public static IBenchOperation Create(string tag, Action perform) =>
        new LambdaOp(new[] { tag }, perform);
    public static IBenchOperation Create(string tag1, string tag2, Action perform) =>
        new LambdaOp(new[] { tag1, tag2 }, perform);
    internal static IBenchOperation Create(string[] tags, Action perform) =>
        new LambdaOp(tags, perform);
}

internal sealed class LambdaOp : IBenchOperation {
    private readonly Action _perform;
    public string[] Tags { get; }
    public LambdaOp(string[] tags, Action perform) { Tags = tags; _perform = perform; }
    public void Perform() => _perform();
}


internal record BenchSuite(string Name, IBenchOperation[] Ops);

// ═══════════════════════════════════════════════════════════
// Output model (JSON-serializable)
// ═══════════════════════════════════════════════════════════

public record BenchEnvironment {
    public string MachineName { get; init; }
    public string OS { get; init; }
    public string Runtime { get; init; }
    public int CpuCores { get; init; }
    public string BuildConfig { get; init; }
    public string GitBranch { get; init; }
    public string GitCommit { get; init; }
    public bool GitDirty { get; init; }
    public DateTime Timestamp { get; init; }
}

public record BaselineResult {
    public double MeanUs { get; init; }
    public double CI95Us { get; init; }
    public double PracticalCIUs { get; init; }
    public bool IsStable { get; init; }
}

/// <summary>Results for one measurement slot (unique tag combination).</summary>
public record SlotResult {
    public string[] Tags { get; init; }
    /// <summary>Slot key: tags joined by "|".</summary>
    public string Key { get; init; }
    public int OpCount { get; init; }
    public double MeanUs { get; init; }
    public double CI95Us { get; init; }
    public double PracticalCIUs { get; init; }
    public double AllocKb { get; init; }
    public int BatchSize { get; init; }
}

