using System;
using System.Collections.Generic;

namespace QuickBench;

public class QuickBenchBuilder {
    private readonly string _name;
    private readonly List<IBenchOperation> _ops = new();

    private QuickBenchBuilder(string name) => _name = name;
    public static QuickBenchBuilder Create(string name) => new(name);

    /// <summary>Create a benchmark for a single operation.</summary>
    public static QuickBenchBuilder Create(Action perform) {
        var b = new QuickBenchBuilder("Benchmark");
        b._ops.Add(BenchOp.Create(UnnamedTag, perform));
        return b;
    }

    /// <summary>Add an unnamed operation. Shows as "unnamed" if mixed with tagged ops, hidden if all ops are unnamed.</summary>
    public QuickBenchBuilder Add(Action perform) {
        _ops.Add(BenchOp.Create(UnnamedTag, perform));
        return this;
    }

    internal const string UnnamedTag = "__unnamed__";

    /// <summary>Add operation with one tag.</summary>
    public QuickBenchBuilder Add(string tag, Action perform) {
        _ops.Add(BenchOp.Create(tag, perform));
        return this;
    }

    /// <summary>Add operation with two tags (row, column).</summary>
    public QuickBenchBuilder Add(string tag1, string tag2, Action perform) {
        _ops.Add(BenchOp.Create(tag1, tag2, perform));
        return this;
    }

    /// <summary>Add operation with three tags (section, row, column).</summary>
    public QuickBenchBuilder Add(string tag1, string tag2, string tag3, Action perform) {
        _ops.Add(BenchOp.Create(new[] { tag1, tag2, tag3 }, perform));
        return this;
    }

    /// <summary>Add a custom operation.</summary>
    public QuickBenchBuilder Add(IBenchOperation op) {
        _ops.Add(op);
        return this;
    }

    public BenchmarkReport Run(int seconds = 25) =>
        QuickBenchEngine.Run(new BenchSuite(_name, _ops.ToArray()), seconds);

    public BenchmarkReport Run(TimeSpan duration) =>
        Run((int)duration.TotalSeconds);
}
