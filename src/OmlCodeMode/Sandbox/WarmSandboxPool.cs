using System.Threading.Channels;
using OmlCodeMode.Models;

namespace OmlCodeMode.Sandbox;

/// <summary>
/// Pre-warmed single-use child process pool for out-of-process NDJSON sandboxes.
/// Processes never execute more than one program (guaranteeing isolation), while hiding spawn latency.
/// Guests start through the same <see cref="GuestLauncher"/> as <see cref="SubprocessSandboxExecutor"/>, so they get
/// the same isolation. With <c>preloadHelpers</c>, every warmed guest is handed those helper modules right after it
/// starts, so a run finds them compiled and run. </summary>
public sealed class WarmSandboxPool : ISandboxExecutor, IDisposable, IAsyncDisposable
{
    /// <summary>A started guest and the task that finishes when its preload frame (if any) is written; a run frame must
    /// not be written before that.</summary>
    private sealed record WarmGuest(IGuestProcess Guest, Task PreloadSent);

    private readonly GuestLauncher _launcher;
    private readonly int _poolSize;
    private readonly int _timeoutMs;
    private readonly Channel<WarmGuest> _pool;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly bool _replenish;
    private readonly string? _preloadFrame;
    private int _disposed;
    private int _started;
    private Task? _firstWarm;

    /// <summary>How many guest processes this pool has started so far (warm-up, replacements and cold starts). For
    /// tests and diagnostics.</summary>
    public int GuestsStarted => Volatile.Read(ref _started);

    /// <param name="replenish">Default true: start a replacement guest after every run. False for a one-shot caller:
    /// only one guest is warmed and none is started after a run.</param> <param name="isolation">Guest confinement;
    /// <c>null</c> keeps the pre-C1 plain child process (codemode.json defaults to auto).</param> <param
    /// name="preloadHelpers"> The helper modules a run will name (the same ones the runtime passes in <see
    /// cref="IHostGateway.Helpers"/>). Each warmed guest compiles and runs them as soon as it starts, and a run whose
    /// helper has the same name and source hash reuses that module instead of loading it again. A helper that cannot be
    /// loaded ahead of time (its top level calls the guest API, reads <c>args</c>, prints or raises) loads in the run
    /// as before. A guest runs one program and exits, so a preloaded module's state is never seen by a second run. Null
    /// or empty: no preload frame. </param>
    public WarmSandboxPool(
        string executable,
        string[]? arguments = null,
        string? workingDir = null,
        int poolSize = 2,
        int timeoutMs = 30_000,
        GuestIsolationOptions? isolation = null,
        bool cleanEnv = false,
        bool replenish = true,
        IReadOnlyList<GuestHelper>? preloadHelpers = null,
        string[]? cleanEnvAllow = null)
    {
        _replenish = replenish;
        if (preloadHelpers is { Count: > 0 })
            _preloadFrame = SubprocessSandboxExecutor.BuildPreloadFrame(preloadHelpers);
        _launcher = new GuestLauncher(executable, arguments, workingDir, isolation, cleanEnv, cleanEnvAllow);
        _poolSize = Math.Clamp(poolSize, 1, 16);
        _timeoutMs = Math.Max(200, timeoutMs);
        _pool = Channel.CreateBounded<WarmGuest>(new BoundedChannelOptions(_poolSize)
        {
            SingleReader = false,
            SingleWriter = false,
        });

        WarmUp();
    }

    /// <summary>The isolation level guests run at (off, job, appcontainer).</summary>
    public string IsolationLevel => _launcher.Level;

    public void WarmUp()
    {
        if (Volatile.Read(ref _disposed) != 0)
            return;

        // Without replenishment the pool serves one run, so warming more than one guest only spawns processes that get
        // killed.
        var count = _replenish ? _poolSize : 1;
        for (var i = 0; i < count; i++)
        {
            var t = Task.Run(TryEnqueueFreshProcessAsync, _disposeCts.Token);
            if (!_replenish) _firstWarm = t;
        }
    }

    /// <summary>
    /// Completes when a warm guest is waiting in the pool (it has been started and, with <c>preloadHelpers</c>, is
    /// being preloaded), so the next run does not start a cold one. A run that arrives earlier still works: it starts
    /// its own guest, which is not preloaded. </summary>
    public async Task WaitWarmAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        await _pool.Reader.WaitToReadAsync(ct);
    }

    public async Task<SandboxRunResult> ExecuteAsync(string code, IHostGateway gateway, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        WarmGuest? guest = null;
        while (_pool.Reader.TryRead(out var candidate))
        {
            if (!candidate.Guest.Exited.IsCompleted)
            {
                guest = candidate;
                break;
            }

            KillAndDispose(candidate);
        }

        // Trigger async replenishment so the next run stays warm
        if (_replenish && Volatile.Read(ref _disposed) == 0)
            _ = Task.Run(TryEnqueueFreshProcessAsync, _disposeCts.Token);

        // One-shot pool: the single warm guest is still starting. Wait for it instead of spawning a second process next
        // to it.
        if (guest is null && !_replenish && _firstWarm is { IsCompleted: false } warm)
        {
            try { await warm.WaitAsync(ct); }
            catch (OperationCanceledException) { throw; }
            catch (Exception) { } // warm-up failure: fall through to a direct start

            if (_pool.Reader.TryRead(out var late))
            {
                if (!late.Guest.Exited.IsCompleted) guest = late;
                else KillAndDispose(late);
            }
        }

        if (guest is null)
        {
            // A cold start is not preloaded: the run frame loads the helpers, as for any guest that was not warmed.
            try
            {
                guest = new WarmGuest(_launcher.Start(), Task.CompletedTask);
                Interlocked.Increment(ref _started);
            }
            catch (Exception ex)
            {
                return new SandboxRunResult(false, null, "", SubprocessSandboxExecutor.StartError(ex));
            }
        }

        try
        {
            // The preload frame goes first on the same pipe; its write never fails the run (a dead guest fails it
            // below).
            await guest.PreloadSent.WaitAsync(ct);
            return await GuestSession.RunAsync(guest.Guest, code, gateway, _timeoutMs, ct, _disposeCts.Token);
        }
        finally
        {
            KillAndDispose(guest);
        }
    }

    private Task TryEnqueueFreshProcessAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || _disposeCts.IsCancellationRequested)
            return Task.CompletedTask;

        try
        {
            var process = _launcher.Start();
            Interlocked.Increment(ref _started);
            var guest = new WarmGuest(process, _preloadFrame is null ? Task.CompletedTask : SendPreloadAsync(process));
            if (Volatile.Read(ref _disposed) != 0 || !_pool.Writer.TryWrite(guest))
            {
                KillAndDispose(guest);
            }
        }
        catch (Exception) { } // warm-up failure; ExecuteAsync surfaces start errors synchronously

        return Task.CompletedTask;
    }

    /// <summary>Writes the preload frame to a fresh guest. It can wait for the guest to boot and read, so the guest is
    /// pooled meanwhile and never throws.</summary>
    private async Task SendPreloadAsync(IGuestProcess process)
    {
        try
        {
            await process.Input.WriteLineAsync(_preloadFrame.AsMemory(), _disposeCts.Token);
            await process.Input.FlushAsync(_disposeCts.Token);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException
            or OperationCanceledException)
        { } // the guest died or the pool is closing
    }

    private static void KillAndDispose(WarmGuest guest)
    {
        try { guest.Guest.Dispose(); } catch (Exception) { } // disposal must not fail the pool
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _disposeCts.Cancel();
        _pool.Writer.TryComplete();
        while (_pool.Reader.TryRead(out var guest))
        {
            KillAndDispose(guest);
        }
        // (a guest whose preload write is pending is killed above, which fails that write; nothing waits on it)
        _disposeCts.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
