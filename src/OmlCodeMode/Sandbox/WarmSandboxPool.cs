using System.Threading.Channels;
using OmlCodeMode.Models;

namespace OmlCodeMode.Sandbox;

/// <summary>
/// Pre-warmed single-use child process pool for out-of-process NDJSON sandboxes.
/// Processes never execute more than one program (guaranteeing isolation), while hiding spawn latency.
/// Guests start through the same <see cref="GuestLauncher"/> as <see cref="SubprocessSandboxExecutor"/>, so they get the same isolation.
/// </summary>
public sealed class WarmSandboxPool : ISandboxExecutor, IDisposable, IAsyncDisposable
{
    private readonly GuestLauncher _launcher;
    private readonly int _poolSize;
    private readonly int _timeoutMs;
    private readonly Channel<IGuestProcess> _pool;
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    /// <param name="isolation">Guest confinement; <c>null</c> keeps the pre-C1 plain child process (codemode.json defaults to auto).</param>
    public WarmSandboxPool(
        string executable,
        string[]? arguments = null,
        string? workingDir = null,
        int poolSize = 2,
        int timeoutMs = 30_000,
        GuestIsolationOptions? isolation = null)
    {
        _launcher = new GuestLauncher(executable, arguments, workingDir, isolation);
        _poolSize = Math.Clamp(poolSize, 1, 16);
        _timeoutMs = Math.Max(200, timeoutMs);
        _pool = Channel.CreateBounded<IGuestProcess>(new BoundedChannelOptions(_poolSize)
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

        for (var i = 0; i < _poolSize; i++)
        {
            _ = Task.Run(TryEnqueueFreshProcessAsync, _disposeCts.Token);
        }
    }

    public async Task<SandboxRunResult> ExecuteAsync(string code, IHostGateway gateway, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        IGuestProcess? guest = null;
        while (_pool.Reader.TryRead(out var candidate))
        {
            if (!candidate.Exited.IsCompleted)
            {
                guest = candidate;
                break;
            }

            KillAndDispose(candidate);
        }

        // Trigger async replenishment so the next run stays warm
        if (Volatile.Read(ref _disposed) == 0)
            _ = Task.Run(TryEnqueueFreshProcessAsync, _disposeCts.Token);

        if (guest is null)
        {
            try
            {
                guest = _launcher.Start();
            }
            catch (Exception ex)
            {
                return new SandboxRunResult(false, null, "", SubprocessSandboxExecutor.StartError(ex));
            }
        }

        try
        {
            return await GuestSession.RunAsync(guest, code, gateway, _timeoutMs, ct, _disposeCts.Token);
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
            var guest = _launcher.Start();
            if (Volatile.Read(ref _disposed) != 0 || !_pool.Writer.TryWrite(guest))
            {
                KillAndDispose(guest);
            }
        }
        catch
        {
            // Ignore warm-up failure; ExecuteAsync will surface start errors synchronously if needed.
        }

        return Task.CompletedTask;
    }

    private static void KillAndDispose(IGuestProcess guest)
    {
        try { guest.Dispose(); } catch { /* ignore */ }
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
        _disposeCts.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
