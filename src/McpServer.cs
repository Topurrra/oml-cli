using System.Diagnostics;
using System.Reflection;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Project;
using OmlCli.Shared.Search;
using OmlCli.Shared.Studio;
using OmlCli.Shared.Terminal;
using OmlCli.Warm;

namespace OmlCli;

// `oml mcp`: an MCP server on stdin and stdout (JSON-RPC 2.0, one message per line) with three tools, read, write and
// gated. Each takes {"args": [...]}: an oml command line. Commands run in this process, so Service Studio's model and
// the self-test load once, and a module a command only reads stays open for the next call (Model.Borrow, keyed by
// full path, write time and length). Which tool runs which command is CommandTable.McpTools.
//
// Threads: the reader answers initialize, ping, tools/list and refusals at once. Commands in this process run one at
// a time on one command thread, because they share Console.Out, the current Service Studio model, Timings and other
// process-wide state. Commands in a child oml process (InChild) run at the same time as everything else. Every request
// with an id gets exactly one answer. Only JSON-RPC messages go to stdout: a command's output is captured per call, and
// anything written outside a call goes to stderr.
//
// Parallel reads: the command thread takes the calls in the order they came. A read call a warm worker may run
// (WarmPool.Prepare) is prepared there, then handed to a worker on its own thread, and the command thread goes on to
// the next call, so the reads of oml code's parallel([...]) run in several workers at once. That thread only talks
// to the worker's pipe and fills the call's own buffers: it never touches Console or anything else of this process.
// When every worker is busy with this server's other reads, the read waits for one of them (never a cold Service
// Studio load in this process for a burst bigger than the pool). When no worker can take it otherwise (another process
// keeps them busy, one was lost), the read comes back to the command thread before anything else (Fallbacks). A write waits
// until every read that came before it has its answer, and the calls after a write wait for it, so a read never sees
// a write in progress. With warm workers off (performance.warm off, which the tests use), every read runs here as before.
internal static class McpServer
{
    // Set while the server runs: Program.RunCore then asks Core to keep modules open and the process alive (Cli.Serve).
    public static bool Active;
    static bool NoSave;

    static readonly string[] Versions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    static readonly string[] Tools = ["read", "write", "gated"];
    // With JsonOutput.Safe: pure ASCII as oml prints it (\uXXXX above 0x7F), quotes and angle brackets not escaped.
    static readonly JsonSerializerOptions Wire = new() { MaxDepth = 1024, Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    static readonly JsonDocumentOptions Deep = new() { MaxDepth = 1024 };
    static readonly object WriteLock = new();
    // The command thread's calls in arrival order, the parallel reads no worker could take (run first), how many
    // parallel reads run in workers now, and whether stdin closed. All under Gate.
    sealed record Work(Action Run, bool Write, Func<bool>? Parallel);
    static readonly object Gate = new();
    static readonly Queue<Work> Commands = new();
    static readonly Queue<Work> Fallbacks = new();
    static int reading;
    // Parallel reads inside WarmPool.Dispatch now, and how many of them a worker ran so far (each one freed a worker).
    static int inWorker, freed;
    static bool stopping;
    static TextWriter protocol = TextWriter.Null;
    static int pending;

    public static int Run(string[] rest)
    {
        // --no-save (hidden, oml code's own server): an answer is never saved to a file, the program holds the whole answer.
        if (rest is ["--no-save"]) { NoSave = true; rest = []; }
        if (rest.Length > 0)
        {
            TerminalOutput.PrintObject(new { error = "oml mcp takes no arguments.", next = "Start it as an MCP server over stdio: oml mcp" });
            return 2;
        }
        return Serve();
    }

    static int Serve()
    {
        Active = true;
        TerminalOutput.InRun = true;   // every captured output is machine JSON
        TerminalOutput.ForceJson = true;
        protocol = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false)) { AutoFlush = true, NewLine = "\n" };
        Console.SetOut(Console.Error);   // output outside a call (a late thread) must never reach the protocol stream
        Console.SetIn(TextReader.Null);   // a command that reads stdin gets nothing instead of protocol messages
        var input = new StreamReader(Console.OpenStandardInput(), new UTF8Encoding(false));
        new Thread(CommandLoop, 16 * 1024 * 1024) { IsBackground = true, Name = "oml mcp" }.Start();

        while (input.ReadLine() is { } line)
            if (line.Trim().Length > 0) Handle(line);

        // stdin closed: answer what was asked (at most 5 minutes more), then end.
        lock (Gate) { stopping = true; Monitor.PulseAll(Gate); }
        var wait = Stopwatch.StartNew();
        while (Volatile.Read(ref pending) > 0 && wait.Elapsed < TimeSpan.FromMinutes(5)) Thread.Sleep(50);
        return 0;
    }

    static void Handle(string line)
    {
        JsonNode? message;
        try { message = JsonNode.Parse(line, null, Deep); }
        catch (JsonException e) { Send(null, error: Error(-32700, $"Parse error: {e.Message}")); return; }
        if (message is not JsonObject request) { Send(null, error: Error(-32600, "Invalid request: send one JSON-RPC object per line.")); return; }
        // A notification (no id) and a response to a request of ours (no method) need no answer.
        if (!request.TryGetPropertyValue("id", out var idNode) || idNode is null || request["method"] is not JsonValue methodNode) return;
        var id = idNode.DeepClone();
        var method = methodNode.TryGetValue<string>(out var m) ? m : "";
        var parameters = request["params"] as JsonObject;
        switch (method)
        {
            case "initialize":
                var asked = (parameters?["protocolVersion"] as JsonValue)?.TryGetValue<string>(out var v) == true ? v : null;
                Send(id, new JsonObject
                {
                    ["protocolVersion"] = Versions.Contains(asked) ? asked : Versions[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject { ["name"] = "oml", ["version"] = typeof(McpServer).Assembly.GetName().Version?.ToString(3) },
                    ["instructions"] = "Each tool runs one oml command line: {\"args\": [\"inspect\", \"App.oml\", \"--own\"]}. read only reads, write writes new files, gated needs a person's approval. Paths are relative to the folder oml mcp started in.",
                });
                break;
            case "ping":
                Send(id, new JsonObject());
                break;
            case "tools/list":
                var tools = new JsonArray(Tools.Select(t => (JsonNode?)ToolEntry(t)).ToArray());
                Send(id, new JsonObject { ["tools"] = tools });
                break;
            case "tools/call":
                Call(id, parameters);
                break;
            default:
                Send(id, error: Error(-32601, $"Method not found: {method}"));
                break;
        }
    }

    static JsonObject ToolEntry(string tool) => new()
    {
        ["name"] = tool,
        ["description"] = Describe(tool),
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = new JsonObject
            {
                ["args"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject { ["type"] = "string" },
                    ["minItems"] = 1,
                    ["description"] = "The oml command line as a list, for example [\"inspect\", \"App.oml\", \"--own\"]. Add \"--select\", \"<path>\" to get only part of the JSON answer: a.b [n] [*] [?field=value] {a,b} keys length, for example [\"inspect\", \"App.oml\", \"--select\", \"blocks[?public!=true].name\"]. \"--out\", \"<file>\" (write tool) saves the whole answer to a file and returns a short summary; an answer over 32 KB (mcp.maxAnswerKb) is saved the same way under .oml/out, whole.",
                },
            },
            ["required"] = new JsonArray("args"),
        },
    };

    // The commands come from the command table; the exceptions are the rules of CommandTable.McpTools.
    static string Describe(string tool)
    {
        var commands = string.Join(", ", CommandTable.McpCommands(tool));
        var result = " Returns {exit, output, stderr}: output is the command's JSON.";
        // What writes a file by default (CommandTable.WritesByDefault), for both descriptions.
        var defaults = string.Join(", ", CommandTable.WritesByDefault.Where(w => !w.Hidden).Select(w => w.Label));
        return tool switch
        {
            "read" => $"Run an oml command that only reads. Commands: {commands}, help (also a command's --help). Not: memory add/retract/dream/init, map build, studio pull, skills add/remove, "
                      + $"what writes a file by default ({defaults}), any file output (--out, --html, --md, --notes, --save, --prepare, --assets, --init-rules, --force, check --json <file>), "
                      + "test data allow/create/update/cleanup. A batch here may only have read steps." + result,
            "write" => $"Run an oml command that writes new files: {commands}, memory add/retract/dream/init, map build, studio pull, skills add/remove, "
                       + $"what writes a file by default ({defaults}), and a read command with a file output (--out, --html, --md, --notes, --save, --prepare, --assets, --init-rules, --force, check --json <file>). "
                       + "A batch goes here when a step writes (apply). apply --user-approved is gated. browser runs in a child process. Nothing here starts a server (dashboard and mcp run in a terminal)." + result,
            _ => $"Run a command that needs a person's approval first: {commands}, apply --user-approved, "
                 + "test data allow/create/update/cleanup. Runs in a child oml process." + result,
        };
    }

    static void Call(JsonNode id, JsonObject? parameters)
    {
        var tool = (parameters?["name"] as JsonValue)?.TryGetValue<string>(out var n) == true ? n : null;
        if (tool is null || !Tools.Contains(tool))
        {
            Send(id, error: Error(-32602, $"Unknown tool: {tool ?? "(none)"}. The tools are read, write and gated.")); return;
        }
        if ((parameters!["arguments"] as JsonObject)?["args"] is not JsonArray list || list.Count == 0
            || !list.All(a => a is JsonValue value && value.TryGetValue<string>(out _)))
        {
            Refuse(id, "args must be a non-empty list of strings: the oml command line, for example [\"inspect\", \"App.oml\", \"--own\"].");
            return;
        }
        var args = CliUsage.Normalize(list.Select(a => a!.GetValue<string>()).ToArray());
        // --select <path> in the args: the command runs without it and the answer's output is selected (SelectPath).
        // --out <file> (a command with no --out of its own): the answer is saved there and a summary comes back (OutFile). The
        // file is a write, so the tool is checked with --out still in the line (read refuses it), and the command runs without it.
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

        Interlocked.Increment(ref pending);
        void Answer(JsonObject envelope)
        {
            try
            {
                if (select is not null || saveTo is not null) envelope = Reduced(envelope, select, saveTo);
                else if (!OutFile.Has(args)) envelope = SavedWhole(envelope, asked);
                Send(id, Result(envelope, false));
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Send(id, Result(Envelope(CrashGuard.ExitCode, JsonOutput.Serialize(new { error = $"oml mcp could not shape the answer: {e.Message}", hint = "This is a bug in oml. Report the command and this message." }), ""), true));
            }
            finally { Delete(temp); Interlocked.Decrement(ref pending); }
        }
        if (InChild(tool, args)) Task.Run(() => Answer(Guarded(() => Child(args, tool == "gated"))));
        else
        {
            void Run() => Answer(Guarded(() => InProcess(args)));
            var read = tool == "read";
            var work = new Work(Run, Write: !read, Parallel: read ? () => TryParallel(args, Run, Answer) : null);
            bool queued;
            lock (Gate)
            {
                queued = !stopping;
                if (queued) { Commands.Enqueue(work); Monitor.PulseAll(Gate); }
            }
            if (!queued) Answer(Envelope(2, JsonOutput.Serialize(new { error = "oml mcp is stopping." }), ""));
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
    static bool TryParallel(string[] args, Action runHere, Action<JsonObject> answer)
    {
        var filtered = Filter(args);
        if (filtered.Contains("--timings") || Abandoned() is not null) return false;
        // A read the read store holds runs here (InProcess serves it in a few milliseconds), not in a worker.
        if (ReadStore.Holds(filtered)) return false;
        if (WarmPool.Prepare(args, filtered, args.Contains("--pretty")) is not { } call) return false;
        lock (Gate) reading++;
        try
        {
            new Thread(() =>
            {
                var watch = Stopwatch.StartNew();
                var (output, error) = (new StringWriter(), new StringWriter());
                int? code = null;
                while (true)
                {
                    int seen;
                    lock (Gate) { inWorker++; seen = freed; }
                    var busy = false;
                    try { code = WarmPool.Dispatch(call, output, error, out _, out busy); }
                    catch (Exception e) { Console.Error.WriteLine($"oml mcp: a parallel read runs here instead: {e.Message}"); }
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
                try
                {
                    var (stdout, stderr) = (output.ToString(), error.ToString());
                    UsageLog.Record(filtered, exit, watch.ElapsedMilliseconds, Encoding.UTF8.GetByteCount(stdout), stdout, stderr);
                    answer(Envelope(exit, stdout, stderr));
                }
                finally { ReadDone(); }
            })
            { IsBackground = true, Name = "oml mcp read" }.Start();
        }
        catch (Exception e) when (e is OutOfMemoryException or ThreadStartException) { ReadDone(); return false; }   // no thread: run it here
        return true;
    }

    // Whatever goes wrong around a command, the call still gets its one answer.
    static JsonObject Guarded(Func<JsonObject> run)
    {
        try { return run(); }
        catch (Exception e)   // broad on purpose: the call must get its one answer
        {
            var path = e is System.ComponentModel.Win32Exception || CliUsage.PathProblem(e);   // the child oml could not start: the environment
            return Envelope(path ? 2 : CrashGuard.ExitCode, JsonOutput.Serialize(new
            {
                error = $"oml mcp could not run the command: {e.Message}",
                hint = path ? "Check that oml.exe and the folder oml mcp started in are still there." : "This is a bug in oml. Report the command and this message."
            }), "");
        }
    }

    // Null when this tool may run the command line, else why not (and the tool that runs it).
    static string? Check(string tool, string[] args, out string? useTool)
    {
        useTool = null;
        if (CliUsage.IsHelp(args)) return tool == "read" ? null : Wrong("help", useTool = "read", tool);
        var tools = CommandTable.McpTools(args);
        if (tools.Length == 0 && args.Length > 2 && args[0] == "studio" && args[1] == "permit")
            return $"oml studio permit {args[2]} is the person's own act: no tool of oml mcp runs it, the gated tool included. The person runs `{StudioLaunch.PermitUsage}` (or oml studio permit --revoke) in their own terminal. oml studio permit alone shows the permit.";
        if (tools.Length == 0)
            return $"'{args[0]}' is not a command of oml mcp. Read commands: {string.Join(", ", CommandTable.McpCommands("read"))}; ['help', '--all'] lists every usage line.";
        if (tools.Contains(tool)) return null;
        useTool = tools[0];
        return Wrong(Name(args), useTool, tool);
    }

    // The command, its subcommand and the option that decides the tool, without paths: "memory add".
    static string Name(string[] args) =>
        string.Join(' ', new[] { args[0], args.Length > 1 && args[1].Length > 0 && args[1].All(c => c is >= 'a' and <= 'z' or '-') && !args[1].StartsWith('-') ? args[1] : null }
            .Where(a => a is not null));

    static string Wrong(string what, string right, string tool) =>
        $"'{what}' runs with the {right} tool, not {tool}{(right == "gated" ? ": it needs a person's approval" : right == "write" ? ": it writes files" : "")}. Call {right} with the same args.";

    // `batch <steps.json>`: every step must be a command of this tool, so a write or gated command never runs through
    // read. The checked steps go to a temporary copy, which the batch then runs, so the file cannot change in between.
    // Paths inside steps are relative to the current folder, not to the steps file, so the copy runs the same.
    static (string? refusal, string? useTool, string[] args, string? temp) CheckBatch(string tool, string[] args)
    {
        var sources = args.Skip(1).Where(a => !a.StartsWith("--", StringComparison.Ordinal)).ToList();
        if (sources.Count != 1) return (null, null, args, null);   // oml batch prints its own usage
        if (sources[0] == "-") return ("oml mcp cannot pass steps on stdin: write them to a file and run ['batch', '<steps.json>'].", null, args, null);
        string text;
        try { text = File.ReadAllText(sources[0]); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { return ($"Cannot read the steps: {e.Message}", null, args, null); }
        JsonArray? steps;
        try { steps = (JsonNode.Parse(text, null, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true }) as JsonObject)?["steps"] as JsonArray; }
        catch (JsonException e) { return ($"Invalid steps JSON: {e.Message}", null, args, null); }
        if (steps is null || steps.Count == 0) return ("The steps file must be {\"steps\": [[\"inspect\", \"App.oml\"], ...]}: a non-empty list of commands.", null, args, null);
        var needs = "read";
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not JsonArray step || step.Count == 0 || !step.All(a => a is JsonValue value && value.TryGetValue<string>(out _)))
                return ($"Step {i + 1} must be a non-empty list of strings: the arguments of an oml command.", null, args, null);
            var stepArgs = SelectPath.Strip(CliUsage.Normalize(step.Select(a => a!.GetValue<string>()).ToArray())); // a step's own --select is no part of the command
            var tools = CommandTable.McpTools(stepArgs);
            if (tools.Contains("read")) continue;
            if (tools.Contains("write")) { needs = "write"; continue; }
            return ($"Step {i + 1} '{Name(stepArgs)}' cannot run in a batch: {(tools.Contains("gated") ? "it needs a person's approval. Run it on its own with the gated tool" : "it is not a command of oml mcp")}.",
                tools.Contains("gated") ? "gated" : null, args, null);
        }
        if (needs != tool) return ($"This batch runs with the {needs} tool, not {tool}: {(needs == "write" ? "a step writes files" : "every step only reads")}. Call {needs} with the same args.", needs, args, null);
        var temp = Path.Combine(Path.GetTempPath(), "oml-mcp-steps-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        var index = Array.IndexOf(args, sources[0], 1);
        var copy = (string[])args.Clone();
        copy[index] = temp;
        return (null, null, copy, temp);
    }

    // In a child oml process: every gated command (it may wait minutes for a person, Service Studio or the network); browser (its session lives
    // on between commands, and a handoff waits for Enter on stdin); doctor (doctor --selftest runs the self-test without
    // the time limit of this server, and doctor checks the setup of a fresh process).
    static bool InChild(string tool, string[] args) => tool == "gated" || args[0] is "browser" or "doctor";

    static JsonObject InProcess(string[] args)
    {
        var watch = Stopwatch.StartNew();
        var (output, error) = (new StringWriter(), new StringWriter());
        var (previousOut, previousError) = (Console.Out, Console.Error);
        var filtered = Filter(args);
        var code = 2;
        Console.SetOut(output);
        Console.SetError(error);
        try
        {
            if (Abandoned() is { } stopped)
                TerminalOutput.PrintObject(new { error = stopped });
            else if (filtered.Contains("--timings") && Program.TimingsRefused.Contains(filtered[0]))
                TerminalOutput.PrintObject(new { error = Program.TimingsRefusal(filtered[0]) });
            else
            {
                JsonOutput.Pretty = args.Contains("--pretty");
                ProjectConfig.ApplyEnvironment(filtered);   // this server's folder may hold another project's configuration than the last call saw
                code = ReadStore.Serve(filtered, Locations.ServiceStudio) ?? WarmPool.Run(args, filtered, fromMcp: true) ?? Program.Dispatch(args, filtered);
            }
        }
        catch (Exception e)   // broad on purpose: any failure of a command becomes its JSON error, never a crash of the server
        {
            while (e is TargetInvocationException { InnerException: { } inner }) e = inner;
            // Outside Program.Dispatch's guard (the warm pool, the stop check): oml's own failure, the same rule as that guard.
            var path = CliUsage.PathProblem(e);
            Console.Out.WriteLine(JsonOutput.Serialize(new { error = e.Message, hint = path ? "Check the path and the arguments of the command (oml <command> --help)." : "This is a bug in oml. Report the command and this message." }));
            code = path ? 2 : CrashGuard.ExitCode;
        }
        finally
        {
            JsonOutput.Pretty = false;
            TerminalOutput.InRun = true;
            Console.SetOut(previousOut);
            Console.SetError(previousError);
        }
        var (stdout, stderr) = (output.ToString(), error.ToString());
        UsageLog.Record(filtered, code, watch.ElapsedMilliseconds, Encoding.UTF8.GetByteCount(stdout), stdout, stderr);
        return Envelope(code, stdout, stderr);
    }

    static string[] Filter(string[] args) => TerminalOutput.StripJson(args.Where(a => a is not ("--pretty" or "--human" or "--ask" or "--debug")).ToArray());

    // After a self-test past its limit, the late self-test may still hold the model and write to Console.Out.
    static string? Abandoned() => Program.LoadedCore?.SelfTestAbandoned;

    static JsonObject Child(string[] args, bool approved)
    {
        try
        {
            var info = new ProcessStartInfo(Environment.ProcessPath!)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (var a in args) info.ArgumentList.Add(a);
            // The child prints JSON whatever output.format says: its output is read by this server.
            info.ArgumentList.Add("--json");
            // A gated call runs only after the person's approval: that is the one call that may open Service Studio (StudioLaunch).
            if (approved) info.Environment[InternalEnv.GatedApproved] = StudioLaunch.IssueApproval(); else info.Environment.Remove(InternalEnv.GatedApproved);
            using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start oml.");
            process.StandardInput.Close();   // nothing to read: a command that waits for stdin ends at once
            var stdout = process.StandardOutput.ReadToEndAsync();
            var stderr = process.StandardError.ReadToEndAsync();
            process.WaitForExit();
            return Envelope(process.ExitCode, stdout.Result, stderr.Result);
        }
        catch (Exception e) when (e is InvalidOperationException or System.ComponentModel.Win32Exception or IOException)
        {
            return Envelope(2, JsonOutput.Serialize(new { error = $"Could not run oml in a child process: {e.Message}" }), "");
        }
    }

    static JsonObject Envelope(int code, string stdout, string stderr)
    {
        var text = stdout.Trim();
        JsonNode? output;
        try { output = text.Length == 0 ? JsonValue.Create("") : JsonNode.Parse(text, null, Deep); }
        catch (JsonException) { output = JsonValue.Create(text); }
        var err = stderr.Trim();
        return new JsonObject { ["exit"] = code, ["output"] = output, ["stderr"] = err };
    }

    // --select: the answer's output reduced to the path (SelectPath); an error answer stays whole, and a path that fits
    // nothing, or a command that printed text, becomes exit 2 with the fix.
    // --out <file>: then the (selected) answer is saved and the output is the summary (OutFile).
    static JsonObject Reduced(JsonObject envelope, string? path, OutRequest? request)
    {
        var output = envelope["output"];
        if (output is JsonObject { } o && o["error"] is not null) return envelope;
        var code = envelope["exit"]?.GetValue<int>() ?? 2;
        if (code != 0 && output is not (JsonObject or JsonArray)) return envelope;   // a failure that printed text keeps its own message
        // oml mcp's envelope holds a command's text output as a string: no JSON to select from ("text: " never parses as JSON).
        var plainText = output is JsonValue v && v.TryGetValue<string>(out var plain) ? (plain.Length > 0 ? "text: " + plain : "") : null;
        int newCode;
        string text;
        if (path is not null)
            (newCode, text) = output is null ? SelectPath.Apply(path, code, "")
                : plainText is not null ? SelectPath.Apply(path, code, plainText)
                : SelectPath.Apply(path, code, output.ToJsonString());
        else (newCode, text) = (code, output is null ? "" : plainText ?? JsonOutput.Write(output));
        if (request is not null) (newCode, text) = OutFile.Finish(request, newCode, text);
        envelope["exit"] = newCode;
        envelope["output"] = JsonNode.Parse(text, null, Deep);
        return envelope;
    }

    // An answer over mcp.maxAnswerKb is saved whole to .oml/out and the answer is the summary (OutFile.Save). Not for an error,
    // text, or a call that carries its own --select or --out (the caller asked for the part or the file). 0: never.
    static JsonObject SavedWhole(JsonObject envelope, string[] command)
    {
        var output = envelope["output"];
        if (output is not (JsonObject or JsonArray) || output is JsonObject { } o && o["error"] is not null) return envelope;
        if (NoSave) return envelope;   // oml code's server: the program holds the whole answer
        var limit = ProjectConfig.Load(ProjectConfig.StartedIn).Get("mcp.maxAnswerKb");
        if (!long.TryParse(limit, System.Globalization.CultureInfo.InvariantCulture, out var kb) || kb <= 0) return envelope;
        var text = JsonOutput.Write(output);
        if (text.Length <= kb * 1024 && Encoding.UTF8.GetByteCount(text) <= kb * 1024) return envelope;
        var root = ProjectConfig.RootOf(ProjectConfig.StartedIn) ?? Environment.CurrentDirectory;
        var folder = Path.Combine(root, ".oml", "out");
        var name = new string(command[0].Where(c => char.IsAsciiLetterOrDigit(c) || c == '-').ToArray());
        var path = Path.Combine(folder, $"{(name.Length > 0 ? name : "answer")}-{DateTime.Now.ToString("yyyyMMdd-HHmmss", System.Globalization.CultureInfo.InvariantCulture)}-{Guid.NewGuid().ToString("N")[..6]}.json");
        try
        {
            Directory.CreateDirectory(folder);
            var size = (Encoding.UTF8.GetByteCount(text) + 1023) / 1024;
            var summary = OutFile.Save(path, true, text, output, command, $"the answer is {size} KB, over mcp.maxAnswerKb; it is whole in the file");
            DeleteOld(folder, path);
            envelope["output"] = JsonNode.Parse(summary, null, Deep);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Nothing is lost when the file cannot be written: the answer goes whole, as before.
            envelope["stderr"] = ((envelope["stderr"]?.GetValue<string>() ?? "") + $" mcp.maxAnswerKb: could not save the answer to {path} ({e.Message}); it is whole here.").Trim();
        }
        return envelope;
    }

    // Saved answers older than 7 days go when a new one is written (only then: reading costs nothing).
    static void DeleteOld(string folder, string keep)
    {
        try
        {
            foreach (var file in Directory.EnumerateFiles(folder, "*.json"))
                if (file != keep && File.GetLastWriteTimeUtc(file) < DateTime.UtcNow.AddDays(-7)) File.Delete(file);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // best-effort cleanup: an old file stays for the next write
    }

    static JsonObject Result(JsonObject envelope, bool isError) => new()
    {
        ["content"] = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = JsonOutput.Safe(envelope.ToJsonString(Wire), false) }),
        ["isError"] = isError,
    };

    // A refused call: oml did not run. Same shape as a result, with isError true.
    static void Refuse(JsonNode id, string message, string? useTool = null)
    {
        var output = new JsonObject { ["error"] = message };
        if (useTool is not null) output["useTool"] = useTool;
        Send(id, Result(new JsonObject { ["exit"] = 2, ["output"] = output, ["stderr"] = "" }, true));
    }

    static JsonObject Error(int code, string message) => new() { ["code"] = code, ["message"] = message };

    static void Send(JsonNode? id, JsonObject? result = null, JsonObject? error = null)
    {
        var message = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = id };
        if (error is not null) message["error"] = error;
        else message["result"] = result;
        var text = JsonOutput.Safe(message.ToJsonString(Wire), false);
        lock (WriteLock)
        {
            try { protocol.Write(text + "\n"); }
            catch (IOException) { }   // the client is gone; the reader sees the end of stdin next
        }
    }

    static void Delete(string? path)
    {
        if (path is null) return;
        try { File.Delete(path); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }   // best-effort cleanup of a temporary file
    }
}
