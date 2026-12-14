using System.Runtime.ExceptionServices;

namespace OmlDoc.Shared;

/// Produces pieces on the thread pool and hands them to the calling thread in index order, each one as
/// soon as it and every piece before it is ready, so the caller can work on piece 0 while the later
/// ones are still being read. Only a few pieces are read ahead of the one being consumed, so a slow
/// consumer does not leave the whole file's pieces waiting in memory.
internal static class OrderedParallel
{
    /// Runs produce(i) for every i in [0, count) in parallel and consume(i, piece) on the calling thread
    /// in order i = 0, 1, ...; consume returns false to stop early. An exception from produce(i) is
    /// thrown here when the turn of i comes. The producers have all finished when this returns or throws.
    public static void Run<T>(int count, Func<int, T> produce, Func<int, T, bool> consume)
    {
        if (count == 0) return;
        int workers = Math.Min(count, Environment.ProcessorCount);
        var pieces = new T?[count];
        var ready = new TaskCompletionSource[count];
        for (int i = 0; i < count; i++)
            ready[i] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // A worker takes a permit before it takes the next index, so the pieces read but not yet
        // consumed are at most `window`, and the oldest unconsumed piece always has its permit.
        var permits = new SemaphoreSlim(workers * 2);
        int next = -1;
        bool abandoned = false;

        var producers = new Task[workers];
        for (int w = 0; w < workers; w++)
        {
            producers[w] = Task.Run(() =>
            {
                while (true)
                {
                    permits.Wait();
                    int i = Interlocked.Increment(ref next);
                    if (i >= count) return;
                    try
                    {
                        if (!Volatile.Read(ref abandoned)) pieces[i] = produce(i);
                        ready[i].TrySetResult();
                    }
                    catch (Exception e)
                    {
                        ready[i].TrySetException(e);
                    }
                }
            });
        }

        try
        {
            for (int i = 0; i < count; i++)
            {
                try
                {
                    ready[i].Task.Wait();
                }
                catch (AggregateException e)
                {
                    ExceptionDispatchInfo.Capture(e.InnerException ?? e).Throw();
                }
                var piece = pieces[i];
                pieces[i] = default;
                permits.Release();
                if (!consume(i, piece!)) break;
            }
        }
        finally
        {
            // Let every worker run out: they skip what is left and return.
            Volatile.Write(ref abandoned, true);
            permits.Release(count + workers);
            try
            {
                Task.WaitAll(producers);
            }
            catch (AggregateException)
            {
                // Every producer error was delivered through its own ready task.
            }
        }
    }
}
