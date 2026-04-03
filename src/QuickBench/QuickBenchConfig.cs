namespace QuickBench;

/// <summary>Internal engine defaults. Not exposed to users — auto-calibration handles everything.</summary>
internal static class QuickBenchConfig {
    public const double TrimFraction = 0.15;
    public const double DropFirstFraction = 0.10;
    public const int GcEveryNRounds = 100;
}
