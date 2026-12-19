using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Cli;
using OmlCli.Project;
using OmlCli.Shared.Search;
using OmlCli.Shared.Studio;
using OmlCli.Shared.Terminal;
using OmlCli.Warm;

namespace OmlCli.Mcp;

internal static partial class McpServer
{
    static void Call(JsonNode id, JsonObject? parameters)
    {
        var tool = (parameters?["name"] as JsonValue)?.TryGetValue<string>(out var n) == true ? n : null;
        if (tool is null || !Tools.Contains(tool))
        {
            Send(id, error: Error(-32602, $"Unknown tool: {tool ?? "(none)"}. The tools are read, write and gated."));
            return;
        }
        if ((parameters!["arguments"] as JsonObject)?["args"] is not JsonArray list || list.Count == 0
            || !list.All(a => a is JsonValue value && value.TryGetValue<string>(out _)))
        {
            Refuse(
                id,
                "args must be a non-empty list of strings: the oml command line, for example [\"inspect\", \"App.oml\", \"--own\"].");
            return;
        }
        var args = CliUsage.Normalize(list.Select(a => a!.GetValue<string>()).ToArray());
        // --select <path> in the args: the command runs without it and the answer's output is selected (SelectPath).
        // --out <file> (a command with no --out of its own): the answer is saved there and a summary comes back
        // (OutFile). The file is a write, so the tool is checked with --out still in the line (read refuses it), and
        // the command runs without it.
        string? select;
        OutRequest? saveTo;
        try { args = SelectPath.Take(args, out select); OutFile.Take(args, out saveTo); }
        catch (SelectError e) { Refuse(id, e.Message); return; }
        if (args.Length == 0) { Refuse(id, "args must name a command; --select is an option of one."); return; }
        var asked = saveTo is null ? args : OutFile.Strip(args);   // the command as asked, for the --select lines of a summary
        string? temp = null;
        try
        {
            var refusal = Check(tool, args, out var useTool);
            if (refusal is null && args[0] == "batch") (refusal, useTool, args, temp) = CheckBatch(tool, args);
            if (refusal is not null) { Refuse(id, refusal, useTool); Delete(temp); return; }
        }
        catch (Exception e) { Refuse(id, e.Message); Delete(temp); return; }   // broad on purpose: a bad request is refused, never a crash of the server
        if (saveTo is not null) args = OutFile.Strip(args);

        var filtered = Filter(args);
        // Exclude time queued behind other commands. A worker fallback resumes the same measurement.
        var watch = new Stopwatch();
        Interlocked.Increment(ref pending);
        void Answer(CommandOutput command)
        {
            try
            {
                int exit;
                string text;
                var isError = false;
                var log = false;
                try
                {
                    var concern = ProjectConfig.ConcernOf(args, ProjectConfig.StartedIn);
                    log = concern.AllOn("usage.log");
                    var envelope = Envelope(command.Exit, command.Stdout, command.Stderr);
                    if (select is not null || saveTo is not null) envelope = Reduced(envelope, select, saveTo);
                    else if (!OutFile.Has(args)) envelope = SavedWhole(envelope, asked, concern.First);
                    exit = envelope["exit"]!.GetValue<int>();
                    text = ResultText(envelope);
                }
                catch (Exception e) when (e is not OutOfMemoryException)
                {
                    isError = true;
                    exit = CrashGuard.ExitCode;
                    text = ResultText(Envelope(exit, JsonOutput.Serialize(new
                    {
                        error = $"oml mcp could not shape the answer: {e.Message}",
                        hint = "This is a bug in oml. Report the command and this message."
                    }), ""));
                }
                Send(id, Result(text, isError));
                if (log)
                {
                    // Learn from the original command output. A shaping error can quote a private path or selector.
                    var failedAfterRun = isError || (command.Exit == 0 && exit != 0);
                    UsageLog.Record(
                        filtered, exit, watch.ElapsedMilliseconds, Encoding.UTF8.GetByteCount(text),
                        failedAfterRun ? "" : command.Stdout,
                        failedAfterRun ? "MCP could not select or save the result." : command.Stderr,
                        crashType: command.CrashType, logEnabled: log);
                }
            }
            finally { Delete(temp); Interlocked.Decrement(ref pending); }
        }
        void Execute(Func<CommandOutput> run)
        {
            watch.Start();
            Answer(Guarded(run));
        }
        if (InChild(tool, args)) Task.Run(() => Execute(() => Child(args, tool == "gated")));
        else
        {
            void Run() => Execute(() => InProcess(args, filtered));
            bool Parallel()
            {
                watch.Start();
                return TryParallel(args, filtered, Run, Answer);
            }
            var read = tool == "read";
            var work = new Work(Run, Write: !read, Parallel: read ? Parallel : null);
            bool queued;
            lock (Gate)
            {
                queued = !stopping;
                if (queued) { Commands.Enqueue(work); Monitor.PulseAll(Gate); }
            }
            if (!queued) Answer(new CommandOutput(2, JsonOutput.Serialize(new { error = "oml mcp is stopping." }), ""));
        }
    }

    // The command thread: one call at a time, in order. A read a worker takes runs on (TryParallel true) while this
    // thread goes on; a write first waits for the reads before it.
    static void CommandLoop()
    {
        while (Next() is { } work)
        {
            try
            {
                if (work.Parallel?.Invoke() == true) continue;
                if (work.Write) WaitForReads();
            }
            catch (Exception e) { Console.Error.WriteLine($"oml mcp: {e.Message}"); }   // the call still runs here
            work.Run();
        }
    }

    static Work? Next()
    {
        lock (Gate)
            while (true)
            {
                if (Fallbacks.Count > 0) return Fallbacks.Dequeue();
                if (Commands.Count > 0) return Commands.Dequeue();
                if (stopping && reading == 0) return null;   // a parallel read may still come back: wait for it
                Monitor.Wait(Gate);
            }
    }

    // Until no parallel read runs; a read that comes back (no worker was free) runs here meanwhile, before the write.
    static void WaitForReads()
    {
        while (true)
        {
            Work back;
            lock (Gate)
            {
                while (reading > 0 && Fallbacks.Count == 0) Monitor.Wait(Gate);
                if (Fallbacks.Count == 0) return;
                back = Fallbacks.Dequeue();
            }
            back.Run();
        }
    }

    static void ReadDone()
    {
        lock (Gate) { reading--; Monitor.PulseAll(Gate); }
    }

    // On the command thread: hands a read to a warm worker on its own thread and returns true, or returns false (warm
    // off, no worker for this command, --timings, an abandoned self-test): then it runs here as before. Everything the
    // worker needs from this process is read now (WarmPool.Prepare), in order with the commands that run here.
    static bool TryParallel(string[] args, string[] filtered, Action runHere, Action<CommandOutput> answer)
    {
        if (filtered.Contains("--timings") || Abandoned() is not null) return false;
        // A read the read store holds runs here (InProcess serves it in a few milliseconds), not in a worker.
        if (ReadStore.Holds(filtered)) return false;
        if (WarmPool.Prepare(args, filtered, args.Contains("--pretty")) is not { } call) return false;
        lock (Gate) reading++;
        try
        {
            new Thread(() =>
            {
                var (output, error) = (new StringWriter(), new StringWriter());
                string? crash = null;
                int? code = null;
                while (true)
                {
                    int seen;
                    lock (Gate) { inWorker++; seen = freed; }
                    var busy = false;
                    try { code = WarmPool.Dispatch(call, output, error, out crash, out busy); }
                    catch (Exception e)
                    {
                        Console.Error.WriteLine($"oml mcp: a parallel read runs here instead: {e.Message}");
                    }
                    finally { lock (Gate) { inWorker--; if (code is not null) freed++; Monitor.PulseAll(Gate); } }
                    if (code is not null || !busy) break;
                    // Every worker busy, most likely with this server's other reads: wait until one of them is done and
                    // try again, as the reads did when they ran one after another. Running it here would load Service
                    // Studio's model in this process first (seconds). When none of this server's reads holds a worker
                    // (another process keeps them busy) or the model is loaded here already, it runs here as before.
                    lock (Gate)
                    {
                        while (freed == seen && inWorker > 0 && Program.LoadedCore is null) Monitor.Wait(Gate);
                        if (freed == seen || Program.LoadedCore is not null) break;
                    }
                }
                if (code is not { } exit)
                {
                    // No worker took it: back to the command thread, before any other call (its buffers are dropped).
                    lock (Gate)
                    {
                        Fallbacks.Enqueue(new Work(() => { try { runHere(); } finally { ReadDone(); } }, false, null));
                        Monitor.PulseAll(Gate);
                    }
                    return;
                }
                try { answer(new CommandOutput(exit, output.ToString(), error.ToString(), crash)); }
                finally { ReadDone(); }
            })
            { IsBackground = true, Name = "oml mcp read" }.Start();
        }
        catch (Exception e) when (e is OutOfMemoryException or ThreadStartException) { ReadDone(); return false; }   // no thread: run it here
        return true;
    }

    // Whatever goes wrong around a command, the call still gets its one answer.
    static CommandOutput Guarded(Func<CommandOutput> run)
    {
        try { return run(); }
        catch (Exception e)   // broad on purpose: the call must get its one answer
        {
            var path = e is System.ComponentModel.Win32Exception || CliUsage.PathProblem(e);   // the child oml could not start: the environment
            return new CommandOutput(path ? 2 : CrashGuard.ExitCode, JsonOutput.Serialize(new
            {
                error = $"oml mcp could not run the command: {e.Message}",
                hint = path ? "Check that oml.exe and the folder oml mcp started in are still there."
                    : "This is a bug in oml. Report the command and this message."
            }), "");
        }
    }
}
