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
// keeps them busy, one was lost), the read comes back to the command thread before anything else (Fallbacks). A write
// waits until every read that came before it has its answer, and the calls after a write wait for it, so a read never
// sees a write in progress. With warm workers off (performance.warm off, which the tests use), every read runs here as
// before.
internal static partial class McpServer
{
    // Set while the server runs: Program.RunCore then asks Core to keep modules open and the process alive (Cli.Serve).
    public static bool Active;
    static bool NoSave;

    static readonly string[] Versions = ["2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05"];
    static readonly string[] Tools = ["read", "write", "gated"];
    // With JsonOutput.Safe: pure ASCII as oml prints it (\uXXXX above 0x7F), quotes and angle brackets not escaped.
    static readonly JsonSerializerOptions Wire = new()
    {
        MaxDepth = 1024,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };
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
        // --no-save (hidden, oml code's own server): an answer is never saved to a file, the program holds the whole
        // answer.
        if (rest is ["--no-save"]) { NoSave = true; rest = []; }
        if (rest.Length > 0)
        {
            TerminalOutput.PrintObject(
                new { error = "oml mcp takes no arguments.", next = "Start it as an MCP server over stdio: oml mcp" });
            return 2;
        }
        return Serve();
    }

    static int Serve()
    {
        Active = true;
        TerminalOutput.InRun = true;   // every captured output is machine JSON
        TerminalOutput.ForceJson = true;
        protocol = new StreamWriter(Console.OpenStandardOutput(), new UTF8Encoding(false))
        {
            AutoFlush = true,
            NewLine = "\n"
        };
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
        if (message is not JsonObject request)
        {
            Send(null, error: Error(-32600, "Invalid request: send one JSON-RPC object per line."));
            return;
        }
        // A notification (no id) and a response to a request of ours (no method) need no answer.
        if (!request.TryGetPropertyValue("id", out var idNode) || idNode is null
            || request["method"] is not JsonValue methodNode) return;
        var id = idNode.DeepClone();
        var method = methodNode.TryGetValue<string>(out var m) ? m : "";
        var parameters = request["params"] as JsonObject;
        switch (method)
        {
            case "initialize":
                var asked =
                    (parameters?["protocolVersion"] as JsonValue)?.TryGetValue<string>(out var v) == true ? v : null;
                Send(id, new JsonObject
                {
                    ["protocolVersion"] = Versions.Contains(asked) ? asked : Versions[0],
                    ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
                    ["serverInfo"] = new JsonObject
                    {
                        ["name"] = "oml",
                        ["version"] = typeof(McpServer).Assembly.GetName().Version?.ToString(3)
                    },
                    ["instructions"] =
                        "Each tool runs one oml command line: {\"args\": [\"inspect\", \"App.oml\", \"--own\"]}. read only reads, write writes new files, gated needs a person's approval. Paths are relative to the folder oml mcp started in.",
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
                    ["description"] =
                        "The oml command line as a list, for example [\"inspect\", \"App.oml\", \"--own\"]. Add \"--select\", \"<path>\" to get only part of the JSON answer: a.b [n] [*] [?field=value] {a,b} keys length, for example [\"inspect\", \"App.oml\", \"--select\", \"blocks[?public!=true].name\"]. \"--out\", \"<file>\" (write tool) saves the whole answer to a file and returns a short summary; an answer over 32 KB (mcp.maxAnswerKb) is saved the same way under .oml/out, whole.",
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

    static JsonObject Result(JsonObject envelope, bool isError) => new()
    {
        ["content"] =
            new JsonArray(
                new JsonObject { ["type"] = "text", ["text"] = JsonOutput.Safe(envelope.ToJsonString(Wire), false) }),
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
        if (path is not null) BestEffort.DeleteFile(path);
    }
}
