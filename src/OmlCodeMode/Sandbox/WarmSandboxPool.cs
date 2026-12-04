using System.Diagnostics;
using System.Text;
using System.Threading.Channels;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;

namespace OmlCodeMode.Sandbox;

/// <summary>
/// Pre-warmed single-use child process pool for out-of-process NDJSON sandboxes.
/// Processes never execute more than one program (guaranteeing isolation), while hiding spawn latency.
/// </summary>
public sealed class WarmSandboxPool : ISandboxExecutor, IDisposable, IAsyncDisposable
{
    private readonly string _executable;
    private readonly string[] _arguments;
    private readonly string? _workingDir;
    private readonly int _poolSize;
    private readonly int _timeoutMs;
    private readonly Channel<Process> _pool;
    private readonly CancellationTokenSource _disposeCts = new();
    private int _disposed;

    public WarmSandboxPool(
        string executable,
        string[]? arguments = null,
        string? workingDir = null,
        int poolSize = 2,
        int timeoutMs = 30_000)
    {
        _executable = executable;
        _arguments = arguments ?? [];
        _workingDir = workingDir;
        _poolSize = Math.Clamp(poolSize, 1, 16);
        _timeoutMs = Math.Max(200, timeoutMs);
        _pool = Channel.CreateBounded<Process>(new BoundedChannelOptions(_poolSize)
        {
            SingleReader = false,
            SingleWriter = false,
        });

        WarmUp();
    }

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

        Process? proc = null;
        while (_pool.Reader.TryRead(out var candidate))
        {
            try
            {
                if (!candidate.HasExited)
                {
                    proc = candidate;
                    break;
                }
                candidate.Dispose();
            }
            catch
            {
                try { candidate.Dispose(); } catch { /* ignore */ }
            }
        }

        // Trigger async replenishment so the next run stays warm
        if (Volatile.Read(ref _disposed) == 0)
            _ = Task.Run(TryEnqueueFreshProcessAsync, _disposeCts.Token);

        if (proc is null)
        {
            try
            {
                proc = StartProcess();
            }
            catch (Exception ex)
            {
                return new SandboxRunResult(false, null, "", new ExecutionError("ExecutorStartFailed", ex.Message));
            }
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct, _disposeCts.Token);
        timeoutCts.CancelAfter(_timeoutMs);

        try
        {
            await proc.StandardInput.WriteLineAsync(SubprocessSandboxExecutor.BuildRunFrame(code).AsMemory(), timeoutCts.Token);
            await proc.StandardInput.FlushAsync(timeoutCts.Token);

            return await SubprocessSandboxExecutor.RunProtocolLoopAsync(proc.StandardOutput, proc.StandardInput, gateway, timeoutCts.Token);
        }
        catch (PauseExecutionException)
        {
            throw;
        }
        catch (CodemodeException)
        {
            throw;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested && !_disposeCts.IsCancellationRequested)
        {
            return new SandboxRunResult(false, null, "", new ExecutionError("Timeout", $"Program exceeded {_timeoutMs} ms limit."));
        }
        catch (Exception ex)
        {
            return new SandboxRunResult(false, null, "", new ExecutionError("SandboxCrashed", ex.Message));
        }
        finally
        {
            KillAndDispose(proc);
        }
    }

    private Task TryEnqueueFreshProcessAsync()
    {
        if (Volatile.Read(ref _disposed) != 0 || _disposeCts.IsCancellationRequested)
            return Task.CompletedTask;

        try
        {
            var proc = StartProcess();
            if (Volatile.Read(ref _disposed) != 0 || !_pool.Writer.TryWrite(proc))
            {
                KillAndDispose(proc);
            }
        }
        catch
        {
            // Ignore warm-up failure; ExecuteAsync will surface start errors synchronously if needed.
        }

        return Task.CompletedTask;
    }

    private Process StartProcess()
    {
        var psi = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = new UTF8Encoding(false),
        };

        foreach (var a in _arguments) psi.ArgumentList.Add(a);
        if (!string.IsNullOrWhiteSpace(_workingDir)) psi.WorkingDirectory = _workingDir;

        return Process.Start(psi)
               ?? throw CodemodeException.UsageError($"ExecutorStartFailed: Could not start '{_executable}'.");
    }

    private static void KillAndDispose(Process proc)
    {
        try
        {
            if (!proc.HasExited)
                proc.Kill(entireProcessTree: true);
        }
        catch
        {
            // Ignore already exited
        }
        finally
        {
            try { proc.Dispose(); } catch { /* ignore */ }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
            return;

        _disposeCts.Cancel();
        _pool.Writer.TryComplete();
        while (_pool.Reader.TryRead(out var proc))
        {
            KillAndDispose(proc);
        }
        _disposeCts.Dispose();
    }

    public ValueTask DisposeAsync()
    {
        Dispose();
        return ValueTask.CompletedTask;
    }
}
