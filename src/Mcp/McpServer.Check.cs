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
        string.Join(
            ' ',
            new[]
            {
                args[0],
                args.Length > 1 && args[1].Length > 0 && args[1].All(c => c is >= 'a' and <= 'z' or '-')
                    && !args[1].StartsWith('-') ? args[1] : null
            }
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
        if (sources[0] == "-")
            return (
                "oml mcp cannot pass steps on stdin: write them to a file and run ['batch', '<steps.json>'].",
                null,
                args,
                null);
        string text;
        try { text = File.ReadAllText(sources[0]); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException)
        { return ($"Cannot read the steps: {e.Message}", null, args, null); }
        JsonArray? steps;
        try
        {
            steps =
                (JsonNode.Parse(
                    text,
                    null,
                    new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true })
                        as JsonObject)?["steps"] as JsonArray;
        }
        catch (JsonException e) { return ($"Invalid steps JSON: {e.Message}", null, args, null); }
        if (steps is null || steps.Count == 0)
            return (
                "The steps file must be {\"steps\": [[\"inspect\", \"App.oml\"], ...]}: a non-empty list of commands.",
                null,
                args,
                null);
        var needs = "read";
        for (var i = 0; i < steps.Count; i++)
        {
            if (steps[i] is not JsonArray step || step.Count == 0
                || !step.All(a => a is JsonValue value && value.TryGetValue<string>(out _)))
                return (
                    $"Step {i + 1} must be a non-empty list of strings: the arguments of an oml command.",
                    null,
                    args,
                    null);
            var stepArgs = SelectPath.Strip(CliUsage.Normalize(step.Select(a => a!.GetValue<string>()).ToArray())); // a step's own --select is no part of the command
            var tools = CommandTable.McpTools(stepArgs);
            if (tools.Contains("read")) continue;
            if (tools.Contains("write")) { needs = "write"; continue; }
            return ($"Step {i + 1} '{Name(stepArgs)}' cannot run in a batch: {(tools.Contains("gated") ? "it needs a person's approval. Run it on its own with the gated tool" : "it is not a command of oml mcp")}.",
                tools.Contains("gated") ? "gated" : null, args, null);
        }
        if (needs != tool)
            return (
                $"This batch runs with the {needs} tool, not {tool}: {(needs == "write" ? "a step writes files" : "every step only reads")}. Call {needs} with the same args.",
                needs,
                args,
                null);
        var temp = Path.Combine(Path.GetTempPath(), "oml-mcp-steps-" + Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(temp, text, new UTF8Encoding(false));
        var index = Array.IndexOf(args, sources[0], 1);
        var copy = (string[])args.Clone();
        copy[index] = temp;
        return (null, null, copy, temp);
    }

    // In a child oml process: every gated command (it may wait minutes for a person, Service Studio or the network);
    // browser (its session lives on between commands, and a handoff waits for Enter on stdin); doctor (doctor
    // --selftest runs the self-test without the time limit of this server, and doctor checks the setup of a fresh
    // process).
    static bool InChild(string tool, string[] args) => tool == "gated" || args[0] is "browser" or "doctor";
}
