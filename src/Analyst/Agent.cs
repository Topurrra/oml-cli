using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Project;
using OmlCli.Shared.Terminal;

namespace OmlCli;

static class Agent
{
    // The read subset is shared by batches and MCP. Neither accepts a shell command or delegates to a warm host.
    static bool Query(string[] args)
    {
        if (args.Any(a => a is null or "--dir" or "--in" or "--module" or "--assets" or "--force" or "--out" or "--html")) return false;
        var file = args switch
        {
            ["inspect" or "describe" or "flow", var path, ..] => path,
            ["find", _, var path, ..] => path,
            ["doc", "read", var path, ..] => path,
            _ => null
        };
        if (file != null)
        {
            var relative = Path.GetRelativePath(Workspace.Root, file);
            if (Path.IsPathRooted(relative) || relative.Split(Path.DirectorySeparatorChar).Any(p => p.StartsWith('.'))) return false;
            for (var item = Path.GetFullPath(file); item != Workspace.Root; item = Path.GetDirectoryName(item)!)
                if (item == null || new FileInfo(item).LinkTarget != null || new DirectoryInfo(item).LinkTarget != null) return false;
        }
        return args is
        ["inspect" or "describe" or "flow" or "find", ..] or
        ["map", "overview" or "brief" or "uses" or "impact" or "data" or "api", ..] or
        ["memory", "recall" or "list" or "show", ..] or
        ["doc", "--search", ..] or ["doc", "read", _] or ["doc", "read", _, "--lines", _];
    }

    static object Execute(string[] args)
    {
        var (code, output, error) = ExecuteQuery(args);
        return new { code, output, error };
    }

    internal static (int, string, string) ExecuteQuery(string[] args)
    {
        if (!Query(args)) throw new ArgumentException("Only local analysis queries are available.");
        var answer = ConsoleCapture.Run(() => Program.Dispatch(args));
        return (answer.Value, answer.Stdout, answer.Stderr);
    }

    internal static int Batch()
    {
        var commands = JsonSerializer.Deserialize<string[][]>(Console.In.ReadToEnd());
        if (commands is not { Length: > 0 and <= 32 } || !commands.All(Query))
            throw new ArgumentException("Pass 1–32 local analysis queries as JSON argument arrays.");
        Console.WriteLine(JsonSerializer.Serialize(commands.Select(Execute).ToArray()));
        return 0;
    }

    internal static int Serve()
    {
        while (Console.ReadLine() is { } line)
        {
            JsonNode? id = null;
            try
            {
                var request = JsonNode.Parse(line)!.AsObject();
                if (!request.ContainsKey("id")) continue;
                id = request["id"];
                object result = request["method"]?.ToString() switch
                {
                    "initialize" => new { protocolVersion = "2025-06-18", capabilities = new { tools = new { } },
                        serverInfo = new { name = "oml-analyst", version = typeof(Agent).Assembly.GetName().Version!.ToString(3) } },
                    "ping" => new { },
                    "tools/list" => new { tools = new[] { new { name = "oml_query",
                        description = "Pass arguments without oml for inspect, describe, find, flow, map queries, doc read/search or memory recall.",
                        inputSchema = new { type = "object", properties = new { args = new { type = "array", items = new { type = "string" } } }, required = Required } } } },
                    "tools/call" when request["params"]?["name"]?.ToString() == "oml_query" =>
                        new { content = new[] { new { type = "text", text = JsonSerializer.Serialize(Execute(
                            request["params"]!["arguments"]!["args"]!.Deserialize<string[]>()!)) } } },
                    _ => throw new ArgumentException("Unknown analyst method or tool.")
                };
                Console.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, result }));
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                Console.WriteLine(JsonSerializer.Serialize(new { jsonrpc = "2.0", id, error = new { code = -32602, message = e.Message } }));
            }
        }
        return 0;
    }
    static readonly string[] Required = ["args"];

    internal static int Hook(string verb)
    {
        try
        {
            var data = JsonNode.Parse(Console.In.ReadToEnd())!.AsObject();
            if (ProjectConfig.RootOf(data["cwd"]?.ToString()) is not { } root ||
                ProjectConfig.Load(root).Get("hooks.sessionProfile") == "false") return 0;
            if (verb is "copilot-compact" or "copilot-resume") return CompactHooks.Copilot(verb, data, root);
            if (verb == "compact") Console.WriteLine(CompactHooks.Guide);
            if (verb == "compacted") CompactHooks.Signal(data, root);
            if (verb == "session")
                Console.WriteLine(new JsonObject
                {
                    ["additionalContext"] = "Read skill/SKILL.md. Use read-only analysis and verify module versions.",
                    ["hookSpecificOutput"] = new JsonObject
                    {
                        ["hookEventName"] = "SessionStart",
                        ["additionalContext"] = "Read skill/SKILL.md. Use read-only analysis and verify module versions."
                    }
                }.ToJsonString());
            if (verb == "check" && CompactHooks.Take(data, root))
                Console.WriteLine(CompactHooks.Context("PreToolUse",
                    "Read-only OutSystems analysis. Read skill/SKILL.md and check oml memory profile. " + CompactHooks.Resume));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Console.WriteLine("{}"); }
        return 0;
    }
}
