using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace QuickBench;


public record BenchmarkReport {
    public string SuiteName { get; init; }
    public BenchEnvironment Environment { get; init; }
    public BaselineResult Baseline { get; init; }
    public SlotResult[] Slots { get; init; }
    public int MeasurementSeconds { get; init; }
    public int Rounds { get; init; }
    public int DroppedRounds { get; init; }
}

public static class QuickBenchReportRenderer {

    private static readonly JsonSerializerOptions JsonOpts = new() {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static string ToJson(this BenchmarkReport report) =>
        JsonSerializer.Serialize(report, JsonOpts);

    public static void SaveJson(this BenchmarkReport report, string path) =>
        File.WriteAllText(path, report.ToJson());

    public static string PrintText(this BenchmarkReport report, TextWriter writer = null) {
        var text = RenderText(report);
        (writer ?? Console.Out).Write(text);
        return text;
    }

    public static string RenderText(BenchmarkReport r) {
        var sb = new StringBuilder();
        var env = r.Environment;
        var bl = r.Baseline;
        double bananaNs = bl.MeanUs / 10000 * 1000;
        double scale = 10000.0 / bl.MeanUs;

        sb.AppendLine();
        sb.AppendLine($"QuickBench — {r.SuiteName}");
        sb.AppendLine(new string('=', 70));

        sb.AppendLine($"Date: {env.Timestamp:yyyy-MM-dd HH:mm:ss} UTC");
        sb.AppendLine($"Machine: {env.MachineName}  CPU: {env.CpuCores} cores");
        sb.AppendLine($"Runtime: {env.Runtime}  Config: {env.BuildConfig}");
        if (!string.IsNullOrEmpty(env.GitBranch))
            sb.AppendLine($"Git: {env.GitBranch} @ {env.GitCommit}{(env.GitDirty ? " (dirty)" : "")}");
        sb.AppendLine($"Baseline: {bl.MeanUs:F1} ± {bl.PracticalCIUs:F1} μs  →  1🍌 = {bananaNs:F1} ns");
        string mode = r.MeasurementSeconds <= 15 ? "Quick" :
                      r.MeasurementSeconds <= 30 ? "Default" :
                      r.MeasurementSeconds <= 90 ? "Precise" : "HighPrecision";
        int usedRounds = r.Rounds - r.DroppedRounds;
        sb.AppendLine($"Mode: {mode} ({r.MeasurementSeconds}s)  Rounds: {usedRounds}");
        sb.AppendLine(bl.IsStable
            ? "✅ Baseline stable — results reliable"
            : "⚠️  Baseline unstable — results unreliable");
        sb.AppendLine();

        int tagDepth = r.Slots.Length > 0 ? r.Slots.Max(s => s.Tags.Length) : 1;

        if (tagDepth == 1)
            RenderFlat(sb, r, scale, bananaNs);
        else
            RenderMatrix(sb, r, scale, bananaNs, tagDepth);

        return sb.ToString();
    }

    /// <summary>1 tag: flat table, each tag = row. If all unnamed → single row without tag label.</summary>
    private static void RenderFlat(StringBuilder sb, BenchmarkReport r, double scale, double bananaNs) {
        bool allUnnamed = r.Slots.All(s => s.Tags[0] == QuickBenchBuilder.UnnamedTag);
        if (allUnnamed && r.Slots.Length == 1) {
            // Single unnamed op — minimal output
            var sl = r.Slots[0];
            sb.AppendLine($"  {Fmt(sl.MeanUs)} μs  /  {FmtScore(sl.MeanUs * scale)} 🍌  /  {FmtKb(sl.AllocKb)} KB");
            sb.AppendLine();
        } else {
            sb.AppendLine("           |       μs |       🍌 |    KB");
            sb.AppendLine("-----------+----------+----------+----------");
            foreach (var sl in r.Slots) {
                string label = sl.Tags[0] == QuickBenchBuilder.UnnamedTag ? "unnamed" : sl.Tags[0];
                sb.AppendLine($"{label,-10} | {Fmt(sl.MeanUs),8} | {FmtScore(sl.MeanUs * scale),8} | {FmtKb(sl.AllocKb),8}");
            }
            sb.AppendLine();
        }
    }

    /// <summary>2+ tags: first tag (or first two for 3+) = sections/rows, last tag = columns.</summary>
    private static void RenderMatrix(StringBuilder sb, BenchmarkReport r, double scale, double bananaNs, int tagDepth) {
        // Last tag = column, everything before = row key
        string[] columns = r.Slots.Select(s => DisplayTag(s.Tags[^1])).Distinct().ToArray();

        // Group slots: for 2 tags → group by tag[0] (rows). For 3+ → group by tag[0] (section), tag[1] (row).
        if (tagDepth == 2) {
            string[] rows = r.Slots.Select(s => DisplayTag(s.Tags[0])).Distinct().ToArray();
            RenderTable(sb, "Absolute (μs per op):", rows, columns, r.Slots,
                s => DisplayTag(s.Tags[0]), s => Fmt(s.MeanUs));
            RenderTable(sb, $"🍌 Bananas (1b = {bananaNs:F1} ns):", rows, columns, r.Slots,
                s => DisplayTag(s.Tags[0]), s => FmtScore(s.MeanUs * scale));
            RenderTable(sb, "Memory (KB per op):", rows, columns, r.Slots,
                s => DisplayTag(s.Tags[0]), s => FmtKb(s.AllocKb));
        } else {
            // 3+ tags: tag[0] = section, tag[1] = row, tag[-1] = column
            var sections = r.Slots.Select(s => s.Tags[0]).Distinct().ToArray();
            foreach (var section in sections) {
                var sectionSlots = r.Slots.Where(s => s.Tags[0] == section).ToArray();
                string[] rows = sectionSlots.Select(s => s.Tags[1]).Distinct().ToArray();

                RenderTable(sb, $"[{section}] Absolute (μs per op):", rows, columns, sectionSlots,
                    s => s.Tags[1], s => Fmt(s.MeanUs));
                RenderTable(sb, $"[{section}] 🍌 Bananas:", rows, columns, sectionSlots,
                    s => s.Tags[1], s => FmtScore(s.MeanUs * scale));
            }
        }

        sb.AppendLine("Slots: " + string.Join(", ",
            r.Slots.Select(sl => $"{sl.Key}({sl.OpCount}ops)")));
    }

    private static void RenderTable(StringBuilder sb, string title, string[] rows, string[] columns,
        SlotResult[] slots, Func<SlotResult, string> rowKey, Func<SlotResult, string> fmt) {
        sb.AppendLine(title);
        sb.Append("           ");
        foreach (var c in columns) sb.Append($" | {c,-8}");
        sb.AppendLine();
        sb.Append("-----------");
        foreach (var _ in columns) sb.Append("+----------");
        sb.AppendLine();

        foreach (var row in rows) {
            sb.Append($"{row,-10}");
            foreach (var col in columns) {
                var sl = slots.FirstOrDefault(s => rowKey(s) == row && DisplayTag(s.Tags[^1]) == col);
                sb.Append(sl != null ? $" | {fmt(sl),8}" : " |        -");
            }
            sb.AppendLine();
        }
        sb.AppendLine();
    }

    private static string DisplayTag(string tag) => tag == QuickBenchBuilder.UnnamedTag ? "unnamed" : tag;

    private static string Fmt(double us) => us < 10 ? $"{us:F2}" : us < 100 ? $"{us:F1}" : $"{us:F0}";
    private static string FmtScore(double s) => s < 10 ? $"{s:F1}" : s < 100 ? $"{s:F0}" : $"{s:N0}";
    private static string FmtKb(double kb) => kb < 10 ? $"{kb:F2}" : kb < 100 ? $"{kb:F1}" : $"{kb:F0}";
}
