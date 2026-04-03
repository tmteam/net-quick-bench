using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Runtime.CompilerServices;
using System.Threading;

namespace QuickBench;

internal static class QuickBenchEngine {

    private const double ParallelWarmupSeconds = 2.0;
    private const double JitWarmupSeconds = 1.0;
    private const int MinWarmupIterations = 30;
    private const double TargetBatchMs = 10.0;
    private const int CalibrationMinRuns = 5;
    private const double CalibrationSeconds = 0.5;
    private const int BaselineEveryN = 10;
    private const int TargetBlocks = 10;
    private const double PracticalCIMultiplier = 4.0;

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static long BaselineOp() {
        long sum = 0;
        for (int i = 0; i < 80_000; i++) {
            sum += (long)i * i;
            sum ^= sum >> 7;
        }
        return sum;
    }

    internal static BenchmarkReport Run(BenchSuite suite, int seconds) {
        var originalPriority = Thread.CurrentThread.Priority;
        Thread.CurrentThread.Priority = ThreadPriority.AboveNormal;
        try { return RunCore(suite, seconds); }
        finally { Thread.CurrentThread.Priority = originalPriority; }
    }

    private sealed class Slot {
        public string Key;        // tags joined by "|"
        public string[] Tags;
        public IBenchOperation[] Ops;
        public int BatchSize;
        public double CalibUs;
        public bool IsBaseline;
    }

    private static BenchmarkReport RunCore(BenchSuite suite, int measureSeconds) {
        double ticksToUs = 1_000_000.0 / Stopwatch.Frequency;

        // Group ops by tag key
        var slots = new List<Slot>();
        foreach (var group in suite.Ops.GroupBy(op => string.Join("|", op.Tags))) {
            slots.Add(new Slot {
                Key = group.Key,
                Tags = group.First().Tags,
                Ops = group.ToArray()
            });
        }

        int baselineSlotIdx = slots.Count;
        slots.Add(new Slot { Key = "__baseline__", Tags = new[] { "__baseline__" }, IsBaseline = true });

        var slotsArr = slots.ToArray();
        int numSlots = slotsArr.Length;
        var opSlotIndices = Enumerable.Range(0, numSlots).Where(i => !slotsArr[i].IsBaseline).ToArray();
        int numOpSlots = opSlotIndices.Length;

        // ── PARALLEL WARMUP ──
        {
            int coreCount = Environment.ProcessorCount;
            var threads = new Thread[coreCount];
            for (int c = 0; c < coreCount; c++) {
                threads[c] = new Thread(() => {
                    var d = Stopwatch.GetTimestamp() + (long)(ParallelWarmupSeconds * Stopwatch.Frequency);
                    while (Stopwatch.GetTimestamp() < d) BaselineOp();
                }) { Priority = ThreadPriority.AboveNormal, IsBackground = true };
            }
            foreach (var t in threads) t.Start();
            foreach (var t in threads) t.Join();
        }
        ForceGC();

        // ── CALIBRATE ──
        {
            long total = 0; int runs = 0;
            long cd = Stopwatch.GetTimestamp() + (long)(CalibrationSeconds * Stopwatch.Frequency);
            while (runs < CalibrationMinRuns || (Stopwatch.GetTimestamp() < cd && runs < 1000)) {
                long s = Stopwatch.GetTimestamp(); BaselineOp(); total += Stopwatch.GetTimestamp() - s; runs++;
            }
            slotsArr[baselineSlotIdx].CalibUs = (double)total / runs * ticksToUs;
            slotsArr[baselineSlotIdx].BatchSize = Math.Max(1,
                (int)(TargetBatchMs * 1000.0 / Math.Max(slotsArr[baselineSlotIdx].CalibUs, 0.01)));
        }
        for (int si = 0; si < numSlots; si++) {
            var slot = slotsArr[si];
            if (slot.IsBaseline) continue;
            long total = 0; int runs = 0;
            long cd = Stopwatch.GetTimestamp() + (long)(CalibrationSeconds * Stopwatch.Frequency);
            while (runs < CalibrationMinRuns || (Stopwatch.GetTimestamp() < cd && runs < 1000)) {
                long s = Stopwatch.GetTimestamp();
                foreach (var op in slot.Ops) op.Perform();
                total += Stopwatch.GetTimestamp() - s; runs++;
            }
            slot.CalibUs = (double)total / runs * ticksToUs;
            slot.BatchSize = Math.Max(1, (int)(TargetBatchMs * 1000.0 / Math.Max(slot.CalibUs, 0.01)));
        }

        // ── JIT WARMUP ──
        double allOnceUs = slotsArr.Sum(s => s.CalibUs);
        int warmupIter = Math.Max(MinWarmupIterations,
            (int)(JitWarmupSeconds * 1_000_000 / Math.Max(allOnceUs, 1)));
        for (int w = 0; w < warmupIter; w++) {
            BaselineOp();
            foreach (var slot in slotsArr)
                if (!slot.IsBaseline)
                    foreach (var op in slot.Ops) op.Perform();
        }
        ForceGC();

        // ── SHUFFLED MEASUREMENT ──
        var results = new List<double>[numSlots];
        for (int i = 0; i < numSlots; i++)
            results[i] = new List<double>(512);

        var rng = new Random(42);
        var order = new int[numOpSlots];
        Array.Copy(opSlotIndices, order, numOpSlots);

        long deadline = Stopwatch.GetTimestamp()
            + (long)(measureSeconds * (double)Stopwatch.Frequency);
        int roundCount = 0;

        while (Stopwatch.GetTimestamp() < deadline) {
            Shuffle(order, rng);

            bool measureBaseline = roundCount % BaselineEveryN == 0;
            int baselinePos = measureBaseline ? rng.Next(numOpSlots + 1) : -1;

            int opIdx = 0;
            for (int pos = 0; pos <= numOpSlots; pos++) {
                if (pos == baselinePos) {
                    var bslot = slotsArr[baselineSlotIdx];
                    long start = Stopwatch.GetTimestamp();
                    for (int b = 0; b < bslot.BatchSize; b++) BaselineOp();
                    long end = Stopwatch.GetTimestamp();
                    results[baselineSlotIdx].Add((end - start) * ticksToUs / bslot.BatchSize);
                }
                if (opIdx >= numOpSlots) break;
                int si = order[opIdx++];
                var slot = slotsArr[si];
                int opCount = slot.Ops.Length;
                long start2 = Stopwatch.GetTimestamp();
                for (int b = 0; b < slot.BatchSize; b++)
                    for (int j = 0; j < opCount; j++)
                        slot.Ops[j].Perform();
                long end2 = Stopwatch.GetTimestamp();
                results[si].Add((end2 - start2) * ticksToUs / slot.BatchSize / opCount);
            }

            roundCount++;
            if (roundCount % QuickBenchConfig.GcEveryNRounds == 0)
                GC.Collect(0, GCCollectionMode.Forced);
        }

        // ── MEMORY ──
        const int MemRuns = 5;
        var allocKb = new double[numSlots];
        for (int si = 0; si < numSlots; si++) {
            var slot = slotsArr[si];
            if (slot.IsBaseline) continue;
            var samples = new long[MemRuns];
            for (int r = 0; r < MemRuns; r++) {
                ForceGC();
                long before = GC.GetTotalAllocatedBytes(true);
                foreach (var op in slot.Ops) op.Perform();
                long after = GC.GetTotalAllocatedBytes(true);
                samples[r] = after - before;
            }
            Array.Sort(samples);
            allocKb[si] = samples[MemRuns / 2] / 1024.0 / slot.Ops.Length;
        }

        // ── STATISTICS ──
        int totalDropped = 0;
        for (int i = 0; i < numSlots; i++) {
            int slotDrop = (int)(results[i].Count * QuickBenchConfig.DropFirstFraction);
            results[i] = results[i].Skip(slotDrop).ToList();
            totalDropped += slotDrop;
        }

        double baselineUs = results[baselineSlotIdx].Count > 0
            ? TrimmedMean(results[baselineSlotIdx], QuickBenchConfig.TrimFraction) : 1;
        double baselineCi = results[baselineSlotIdx].Count >= 6
            ? BlockCI95(results[baselineSlotIdx], QuickBenchConfig.TrimFraction) : 0;
        double baselinePracticalCi = baselineCi * PracticalCIMultiplier;
        bool baselineStable = baselineUs > 0 && (baselinePracticalCi / baselineUs * 100) <= 3.0;

        var slotResults = new List<SlotResult>();
        for (int i = 0; i < numSlots; i++) {
            if (slotsArr[i].IsBaseline) continue;
            double mean = TrimmedMean(results[i], QuickBenchConfig.TrimFraction);
            double ci = results[i].Count >= 6
                ? BlockCI95(results[i], QuickBenchConfig.TrimFraction) : 0;
            slotResults.Add(new SlotResult {
                Tags = slotsArr[i].Tags, Key = slotsArr[i].Key,
                OpCount = slotsArr[i].Ops.Length,
                MeanUs = mean, CI95Us = ci, PracticalCIUs = ci * PracticalCIMultiplier,
                AllocKb = allocKb[i], BatchSize = slotsArr[i].BatchSize
            });
        }

        return new BenchmarkReport {
            SuiteName = suite.Name,
            Environment = CaptureEnvironment(),
            Baseline = new BaselineResult {
                MeanUs = baselineUs, CI95Us = baselineCi,
                PracticalCIUs = baselinePracticalCi, IsStable = baselineStable
            },
            Slots = slotResults.ToArray(),
            MeasurementSeconds = measureSeconds,
            Rounds = roundCount, DroppedRounds = totalDropped / Math.Max(numSlots, 1)
        };
    }

    private static BenchEnvironment CaptureEnvironment() {
        string gitBranch = "", gitCommit = "";
        bool gitDirty = false;
        try {
            string RunGit(string args) {
                var psi = new System.Diagnostics.ProcessStartInfo("git", args) {
                    RedirectStandardOutput = true, UseShellExecute = false, CreateNoWindow = true
                };
                using var p = System.Diagnostics.Process.Start(psi);
                string output = p!.StandardOutput.ReadToEnd().Trim();
                p.WaitForExit(2000);
                return output;
            }
            gitBranch = RunGit("rev-parse --abbrev-ref HEAD");
            gitCommit = RunGit("rev-parse --short HEAD");
            gitDirty = RunGit("status --porcelain").Length > 0;
        } catch { }

        return new BenchEnvironment {
            MachineName = System.Environment.MachineName,
            OS = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
            Runtime = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
            CpuCores = System.Environment.ProcessorCount,
            BuildConfig =
#if DEBUG
                "Debug",
#else
                "Release",
#endif
            GitBranch = gitBranch, GitCommit = gitCommit, GitDirty = gitDirty,
            Timestamp = DateTime.UtcNow
        };
    }

    private static void Shuffle(int[] arr, Random rng) {
        for (int i = arr.Length - 1; i > 0; i--) {
            int j = rng.Next(i + 1);
            (arr[i], arr[j]) = (arr[j], arr[i]);
        }
    }

    #region Statistics

    internal static double TrimmedMean(List<double> samples, double trimFraction) {
        var sorted = samples.OrderBy(x => x).ToArray();
        var (start, end) = TrimRange(sorted.Length, trimFraction);
        double sum = 0; int count = 0;
        for (int i = start; i < end; i++) { sum += sorted[i]; count++; }
        return sum / count;
    }

    private static double BlockCI95(List<double> samples, double trimFraction) {
        var sorted = samples.OrderBy(x => x).ToArray();
        var (trimStart, trimEnd) = TrimRange(sorted.Length, trimFraction);
        double lo = sorted[trimStart], hi = sorted[trimEnd - 1];
        var trimmed = samples.Where(x => x >= lo && x <= hi).ToList();

        if (trimmed.Count < 6) {
            if (trimmed.Count < 2) return 0;
            double m = trimmed.Average();
            double s = Math.Sqrt(trimmed.Sum(x => (x - m) * (x - m)) / (trimmed.Count - 1));
            return 1.96 * s / Math.Sqrt(trimmed.Count);
        }

        int blockSize = Math.Max(3, trimmed.Count / TargetBlocks);
        int nBlocks = trimmed.Count / blockSize;
        if (nBlocks < 3) { blockSize = trimmed.Count / 3; nBlocks = 3; }

        var blockMeans = new double[nBlocks];
        for (int b = 0; b < nBlocks; b++) {
            double sum = 0;
            for (int j = 0; j < blockSize; j++) sum += trimmed[b * blockSize + j];
            blockMeans[b] = sum / blockSize;
        }

        double grandMean = blockMeans.Average();
        double blockStd = Math.Sqrt(blockMeans.Sum(x => (x - grandMean) * (x - grandMean)) / (nBlocks - 1));
        double tValue = nBlocks <= 5 ? 2.776 : nBlocks <= 10 ? 2.262 : 1.96;
        return tValue * blockStd / Math.Sqrt(nBlocks);
    }

    private static (int start, int end) TrimRange(int count, double trimFraction) {
        int trim = (int)(count * trimFraction);
        if (trim * 2 >= count - 1) return (count / 2, count / 2 + 1);
        return (trim, count - trim);
    }

    private static void ForceGC() {
        GC.Collect(2, GCCollectionMode.Forced, true);
        GC.WaitForPendingFinalizers();
        GC.Collect(2, GCCollectionMode.Forced, true);
    }

    #endregion
}
