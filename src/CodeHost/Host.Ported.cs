using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.CodeHost;

// The subcommands that are not run/get/approve/...: search, describe, prompt, instructions, config, doctor, init,
// prune, snippet. Each lives in its own file (Host.Query.cs, Host.Project.cs) as an `int? CmdX(List<string> rest)`
// that returns NotHandled for anything it does not take (an option or a config it does not know), and the Python host
// then answers (argparse says what is wrong). Command words are routed here only unless --host python was given
// (CodeMode.Run does not call TryRun then).
//
// Still on the Python host, because they have no C# version: serve, daemon, demo, bench and agent. They are not in
// Ported, so TryRun answers NotHandled for them. PythonLocator and the Python-host path in CodeMode go when this list
// is empty.
internal sealed partial class Host
{
    // The one answer for "this host does not take it: the Python host runs it". TryRun and RunPorted return it, and
    // a Cmd* method that does not take its arguments returns it too. CodeMode.Run reads it as "go on to the Python
    // host".
    internal static int? NotHandled => null;

    static readonly string[] Ported =
        [
            "search",
            "describe",
            "prompt",
            "instructions",
            "config",
            "doctor",
            "init",
            "prune",
            "snippet"];

    // The command word of the arguments (after --json/--config/--home/--agent and their values), when this host has it.
    // The interpreter lookup oml gave TryRun (remembered between commands); null result: no Python 3.9+.
    internal static Func<string?> PythonLookup = () => null;

    static string? PortedWord(string[] args)
    {
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a is "--config" or "--home" or "--agent") { i++; continue; }
            if (a.StartsWith('-')) continue;
            return Ported.Contains(a) ? a : null;
        }
        return null;
    }

    // The arguments without the command word: what the command's own parser reads. --config and --home are oml's (it
    // gives both); --agent is kept in `agent`.
    static List<string> After(string[] args, out bool json, out string? agent)
    {
        json = false;
        agent = null;
        var rest = new List<string>();
        var seen = false;
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (!seen && !a.StartsWith('-')) { seen = true; continue; }
            if (a == "--json") { json = true; continue; }
            if (a is "--config" or "--home") { i++; continue; }
            if (a.StartsWith("--config=", StringComparison.Ordinal)
                || a.StartsWith("--home=", StringComparison.Ordinal)) continue;
            if (a == "--agent" && i + 1 < args.Length) { agent = args[++i]; continue; }
            if (a.StartsWith("--agent=", StringComparison.Ordinal)) { agent = a["--agent=".Length..]; continue; }
            rest.Add(a);
        }
        return rest;
    }

    static int? RunPorted(
        string word, string[] args, string home, string configPath, string codemode, Func<string?> python)
    {
        var rest = After(args, out var json, out var agent);
        // No config, no Host: init runs before any config is loaded (cmd_init).
        if (word == "init") return CmdInit(rest, json, home, codemode, configPath);
        JsonObject config;
        try { config = PyJson.Parse(File.ReadAllText(configPath)) as JsonObject ?? new JsonObject(); }
        catch (Exception e) when (e is IOException or JsonException) { return NotHandled; }
        Host host;
        PythonLookup = python; // doctor and config may need the interpreter; the others never probe for it
        try { host = new Host(home, codemode, "", config); }
        catch (UnsupportedConfig) { return NotHandled; }
        catch (HostError) { return NotHandled; }
        using (host)
        {
            host.Agent = agent ?? Environment.GetEnvironmentVariable("CODEMODE_AGENT") ?? host.Agent;
            try
            {
                return word switch
                {
                    "search" => host.CmdSearch(rest, json),
                    "describe" => host.CmdDescribe(rest, json),
                    "prompt" => host.CmdPrompt(rest, json),
                    "instructions" => host.CmdInstructions(rest, json),
                    "config" => host.CmdConfig(rest, json),
                    "doctor" => host.CmdDoctor(rest, json),
                    "prune" => host.CmdPrune(rest, json),
                    "snippet" => host.CmdSnippet(rest, json),
                    _ => throw new InvalidOperationException($"'{word}' is in Ported but has no handler"),
                };
            }
            catch (HostError e) { return Error(e, json); }
        }
    }
}
