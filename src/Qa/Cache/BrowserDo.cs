using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Qa.Engines;
using OmlCli.Qa.Runner;

namespace OmlCli.Qa.Cache;

// `oml browser do <click|check|uncheck> <target> | <fill|select> <target> <text> | press <key> [<target>]`: one action in
// the session's browser, as a script step runs it. When the last run stopped at an agent step, the action is added to
// its recording, its target described by e2e's reader.
static class BrowserDo
{
    const string Usage =
        "browser do <click|check|uncheck> <target> | <fill|select> <target> <text> | press <key> [<target>]. A target is a locator such as role:button[name=\"Save\"], label:Email or testid:save.";

    // What the person typed. Target is a locator (or a JSON locator), Value the text of a fill or select, Key the key of
    // a press.
    sealed record Request(string Kind, string? Target, string? Value, string? Key, int Timeout);

    public static async Task<(int Code, JsonObject Output)> Run(
        string[] args, (IQaEngine Engine, string? Note)? shared)
    {
        if (shared is not { } session)
            throw new QaUsage(
                "browser do acts in a browser session: run oml browser start, then oml browser run <script> (it stops at the agent step), then oml browser do.");
        var request = Parse(args);
        var (result, described) = await Act(session.Engine, request);
        var secret = IsSecret(described);
        if (secret && request.Value is not null && !IsReference(request.Value))
            result["do"] = $"{request.Kind} {request.Target}=<secret>";
        var ok = result["ok"]?.GetValue<bool>() == true;
        if (ok && QaCache.Awaiting is { } file && QaCache.Read(file) is { } pending)
            result["recorded"] = Record(request, described, secret, file, pending);
        else if (ok && QaCache.Awaiting is null)
            result["recorded"] =
                "no: no run is waiting at an agent step in this session (oml browser run <script> stops at one).";
        return (ok ? 0 : 1, QaCommand.Prune(result));
    }

    static Request Parse(string[] args)
    {
        if (args.Length < 3 || !QaCache.Kinds.Contains(args[1])) throw new QaUsage(Usage);
        var kind = args[1];
        var positional = PositionalCount(kind, args);
        if (args.Length < 2 + positional)
            throw new QaUsage(
                $"browser do {kind}: give the target and the text, such as oml browser do {kind} label:Name \"Ana\".");
        var options = QaCommand.Options(args[(2 + positional)..]);
        var timeout = options.Int("--timeout", 15_000);
        return kind switch
        {
            "press" => new(kind, positional == 2 ? args[3] : null, null, args[2], timeout),
            "fill" or "select" => new(kind, args[2], args[3], null, timeout),
            _ => new(kind, args[2], null, null, timeout),
        };
    }

    // How many words follow the kind: a fill or select has a target and a text, a press a key and an optional target (told
    // apart from an option by the missing "--"), the rest a target.
    static int PositionalCount(string kind, string[] args)
    {
        if (kind is "fill" or "select") return 2;
        if (kind == "press" && args.Length > 3 && !args[3].StartsWith("--", StringComparison.Ordinal)) return 2;
        return 1;
    }

    static JsonNode TargetNode(string target) =>
        target.TrimStart().StartsWith('{') ? JsonNode.Parse(target)! : JsonValue.Create(target);

    // The script step the runner executes for the action.
    static JsonObject BuildStep(Request r)
    {
        var step = r.Kind switch
        {
            "fill" or "select" => new JsonObject { [r.Kind] = new JsonObject { [r.Target!] = r.Value } },
            "press" => new JsonObject
            {
                ["press"] = r.Target is null ? JsonValue.Create(r.Key)
                : new JsonObject { ["key"] = r.Key, ["target"] = TargetNode(r.Target) }
            },
            _ => new JsonObject { [r.Kind] = TargetNode(r.Target!) },
        };
        // The agent chose this click; the script's own clicks keep the guard.
        if (r.Kind == "click") step["allowDestructive"] = true;
        return step;
    }

    // Runs the step; described is the target as the page showed it, read before the input changed or removed it.
    static async Task<(JsonObject Result, JsonObject? Described)> Act(IQaEngine browser, Request r)
    {
        using var doc = JsonDocument.Parse(BuildStep(r).ToJsonString());
        var runner =
            new QaRunner(browser, null, r.Timeout, Path.Combine(Path.GetTempPath(), "oml-browser", "do"),
                person: null)
            { DescribeNext = r.Target is not null && browser is CdpEngine };
        var result = await runner.Step(1, doc.RootElement);
        result.Remove("n");
        return (result, runner.Described);
    }

    static bool IsSecret(JsonObject? described) =>
        described?["secret"]?.GetValue<bool>() == true || described?["type"]?.GetValue<string>() == "password";

    static bool IsReference(string value) =>
        value.StartsWith("$env:", StringComparison.Ordinal) || value.StartsWith("$account:", StringComparison.Ordinal);

    // Adds the action to the recording the last run left at its agent step, and returns what the agent is told.
    static JsonObject Record(Request r, JsonObject? described, bool secret, string file, JsonObject pending)
    {
        var notes = new List<string>();
        var truncated = QaCache.Truncated(pending);
        var actions = QaCache.Actions(pending);
        if (actions.Count >= QaCache.MaxActions)
        {
            truncated = true;
            notes.Add(
                $"over {QaCache.MaxActions} actions: the recording is truncated and never replays. Split the step into smaller agent steps.");
        }
        else if (r.Target is not null && described is null)
            notes.Add(
                "the target was not described (it left the page before oml read it); this action is not recorded. Do the step again from its start.");
        else
        {
            var uniques = pending["uniques"] as JsonObject;
            try
            {
                actions.Add(
                    QaCache.Stored(r.Kind,
                        QaUnique.Map(described, s => QaUnique.Template(s, uniques)) as JsonObject,
                        r.Value is null ? null : QaUnique.Template(r.Value, uniques), r.Key, secret, notes,
                        ref truncated));
            }
            catch (QaUsage e) { notes.Add(e.Message + " This action is not recorded."); }
        }
        pending["truncated"] = truncated;
        pending["source"] = "do";
        pending["recorded"] = DateTime.Now.ToString("s", CultureInfo.InvariantCulture);
        QaCache.Write(file, pending);
        return new JsonObject
        {
            ["step"] = pending["step"]?.DeepClone(),
            ["actions"] = actions.Count,
            ["file"] = file,
            ["truncated"] = truncated ? true : null,
            ["target"] = described?.DeepClone(),
            ["notes"] = notes.Count > 0 ? new JsonArray([.. notes.Select(x => (JsonNode)x)]) : null,
            ["next"] =
                $"when the step is done, run the script again: oml browser run {pending["script"]}. oml replays these actions and saves them when the next check passes.",
        };
    }
}
