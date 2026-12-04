namespace OmlDoc.Shared;

/// Tracks nested parallel execution on the current thread so inner chunked
/// parallelism does not oversubscribe ThreadPool workers when a caller is
/// already converting multiple files in parallel.
internal static class ParallelContext
{
    [ThreadStatic]
    public static int Depth;
}
