using System.Collections.Concurrent;
using System.Diagnostics;

namespace ServiceStudioBridge;

/// <summary>
/// How long oml studio's own calls take: each server call and each tool call, kept in memory for
/// status to show. This is where a call's seconds go — the server's answer, not oml studio's work —
/// so it is measured rather than guessed, and nothing is written to disk.
/// </summary>
internal static class Timing
{
    private sealed record Call(string What, int Ms, DateTime At);

    private const int Keep = 60;

    private static readonly ConcurrentQueue<Call> calls = new();

    public static void Record(string what, int ms)
    {
        calls.Enqueue(new Call(what, ms, DateTime.UtcNow));
        while (calls.Count > Keep && calls.TryDequeue(out _))
        {
        }
    }

    /// <summary>Runs body, recording how long it took under what (its own exceptions go to the caller).</summary>
    public static T Measure<T>(string what, Func<T> body)
    {
        var watch = Stopwatch.StartNew();
        try
        {
            return body();
        }
        finally
        {
            Record(what, (int)watch.ElapsedMilliseconds);
        }
    }

    public static void Reset() => calls.Clear();

    /// <summary>The last calls, newest first, for status.</summary>
    public static object Status() => new
    {
        Calls = calls.Reverse()
            .Select(c => (object)new { c.What, c.Ms, AgeSeconds = (int)(DateTime.UtcNow - c.At).TotalSeconds })
            .ToList(),
    };
}
