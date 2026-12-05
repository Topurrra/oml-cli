using System.Diagnostics;

namespace OmlSearch.Index;

/// <summary>
/// Opt-in per-phase query timing for benchmarks (internal; off by default, one branch per phase when off).
/// Not thread-safe: enable it only for single-threaded measurement runs.
/// </summary>
internal static class QueryProfiler
{
    public const int Expand = 0;
    public const int Exact = 1;
    public const int Lexical = 2;
    public const int Proximity = 3;
    public const int Semantic = 4;
    public const int Fusion = 5;
    public const int Materialize = 6;
    public const int PhaseCount = 7;

    public static readonly string[] Names = ["expand", "exact", "lexical", "proximity", "semantic", "fusion", "materialize"];

    public static bool Enabled;
    public static readonly long[] Ticks = new long[PhaseCount];

    public static long Start() => Enabled ? Stopwatch.GetTimestamp() : 0;

    public static void Stop(int phase, long start)
    {
        if (Enabled)
        {
            Ticks[phase] += Stopwatch.GetTimestamp() - start;
        }
    }

    public static void Reset() => Array.Clear(Ticks);

    public static double Ms(int phase) => Ticks[phase] * 1000.0 / Stopwatch.Frequency;
}
