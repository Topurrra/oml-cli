using System.Globalization;
using System.Text.Json.Nodes;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    static (string verb, string? positional, Dictionary<string, string> options, HashSet<string> flags) Parse(
        string[] args)
    {
        if (args.Length == 0) throw new BridgeError(Usage);
        if (!Verbs.Contains(args[0]))
            throw new BridgeError(
                $"Unknown oml studio verb '{args[0]}'."
                    + (CliUsage.ClosestIn([.. Verbs, .. CoreVerbs], args[0]) is { } verbNear
                    ? $" Did you mean {verbNear}?" : "")
                + " Service Studio's own server: oml studio tabs | focus | open <Module> | close <Module>. " + Usage)
            { Next = "oml studio --help" };
        var verb = args[0];
        // search takes no text when --producer or --kind narrows it (every public element of a producer).
        var takesName =
            verb is "versions" or "consumers" or "deps" or "uses" or "layout" or "check" or "api"
            || verb is "pull" or "search" && args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal);
        string[] allowed = verb switch
        {
            "apps" => ["--filter", "--limit"],
            "modules" => ["--app", "--filter", "--limit"],
            "versions" => ["--limit"],
            "consumers" => ["--element", "--kind", "--limit"],
            "search" => ["--producer", "--kind", "--limit"],
            "deps" => ["--limit"],
            "api" => [],
            "status" => [],
            "uses" => ["--producer", "--kind", "--project"],
            "layout" => ["--flows"],
            "check" => ["--keys"],
            "changes" => ["--since", "--app", "--limit"],
            _ => takesName ? ["--version", "--out"] : ["--app", "--out", "--version"],
        };
        var i = 1;
        string? positional = null;
        // search "" (or only spaces) is search without text: the check below asks for text, --producer or --kind, never
        // a module's name.
        if (verb == "search" && takesName && string.IsNullOrWhiteSpace(args[i])) { takesName = false; i++; }
        if (takesName)
        {
            if (i == args.Length || string.IsNullOrWhiteSpace(args[i])
                || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new BridgeError(
                    $"{verb} needs {(verb is "deps" or "api" ? "the application's name" : verb == "uses" ? "an element's name (several: comma-separated)" : "the module's name")}. " + Usage);
            positional = args[i++];
        }
        // The flags (no value) this verb takes: --refresh (the lists fetched again now, not what oml studio keeps, up
        // to 5 minutes old) on every verb but pull (which always reads fresh), --no-count for uses (references only,
        // the quick answer), --cached for check, --all for pull without a name.
        var flagNames = new List<string>();
        if (verb != "pull") flagNames.Add("--refresh");
        if (verb == "uses") flagNames.Add("--no-count");
        if (verb == "check") flagNames.Add("--cached");
        if (verb == "pull" && !takesName) flagNames.AddRange(["--all", "--no-prefix"]);
        string[] every = [.. allowed, .. flagNames];
        var options = new Dictionary<string, string>();
        var flags = new HashSet<string>();
        while (i < args.Length)
        {
            var option = args[i++];
            if (flagNames.Contains(option))
            {
                if (!flags.Add(option)) throw new BridgeError($"Repeated option {option}: give it once. " + Usage);
                continue;
            }
            if (options.ContainsKey(option)) throw new BridgeError($"Repeated option {option}: give it once. " + Usage);
            // The message names every option and flag the verb takes, and the closest of them.
            if (!allowed.Contains(option))
                throw new BridgeError(
                    $"Unknown option {option}.{(CliUsage.ClosestIn(every, option) is { } near ? $" Did you mean {near}?" : "")} {verb} takes {(every.Length == 0 ? "no option" : string.Join(", ", every))}. " + Usage);
            if (i == args.Length || string.IsNullOrWhiteSpace(args[i])
                || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new BridgeError($"{option} needs a value. " + Usage);
            options[option] = args[i++];
        }
        if (verb == "consumers" && options.ContainsKey("--kind") && !options.ContainsKey("--element"))
            throw new BridgeError("--kind goes with --element <Name>. " + Usage);
        if (verb == "search" && positional is null && !options.ContainsKey("--producer")
            && !options.ContainsKey("--kind"))
            throw new BridgeError(
                "search needs the text to search for, --producer <Module> or --kind <Kind>. " + Usage);
        if (verb == "pull")
        {
            if (!takesName && flags.Contains("--all") == options.ContainsKey("--app"))
                throw new BridgeError("pull takes a module name, --app <Name>[,<Name>...] or --all. " + Usage);
            if (flags.Contains("--no-prefix") && !flags.Contains("--all"))
                throw new BridgeError(
                    "--no-prefix goes with --all: it pulls every application although project.prefix is set. " + Usage);
            if (!options.TryGetValue("--out", out var value))
                throw new BridgeError(
                    (takesName ? "pull needs --out <file.oml>. " : "pull --app or --all needs --out <folder>. ")
                        + Usage);
            // Refused before any call to oml studio.
            var isFile = value.EndsWith(".oml", StringComparison.OrdinalIgnoreCase);
            if (takesName && !isFile)
                throw new BridgeError("--out must be an .oml file (pull --app or --all takes a folder).");
            if (!takesName && isFile)
                throw new BridgeError(
                    "With --app or --all, --out is a folder: each module goes to <folder>/<App>/<Module>.oml.");
            VersionArg(options.GetValueOrDefault("--version"), allowNumber: takesName);
        }
        if (options.GetValueOrDefault("--limit") is { } limit
            && !(int.TryParse(limit, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= MaxLimit))
            throw new BridgeError($"--limit takes a number from 1 to {MaxLimit}.");
        return (verb, positional, options, flags);
    }

    // A file pulled from the environment is for reading, comparing, checking and reviewing. Service Studio publishes
    // only a module it opened from the server itself (it knows that module's version); the file is version 0 to it, and
    // a publish of a change built on it ends in "A concurrent publication was detected".
    static string PublishNote(string module) =>
        $"To publish a change to {module}, do not build it on this file. Open it in Service Studio from the server: oml studio open {module} --environment <server host> " +
        $"(Service Studio 11.55.99.65452 and later; ask the user first), or the user uses Open from Environment. Then oml pull {module} --out <file.oml>, apply the spec to that file, and publish it.";

    static string Quote(string s) =>
        s.Length > 0
        && s.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or ',' or '<' or '>' or ':' or '\\' or '/') ? s
        : "\"" + s.Replace("\"", "\\\"") + "\"";

    static JsonObject Args(params (string name, object? value)[] values)
    {
        var o = new JsonObject();
        foreach (var (name, value) in values)
            switch (value)
            {
                case null: break;
                case string s: o[name] = s; break;
                case int n: o[name] = n; break;
                case bool b: o[name] = b; break;
            }
        return o;
    }

    static JsonObject Row(params (string name, JsonNode? value)[] values)
    {
        var o = new JsonObject();
        foreach (var (name, value) in values)
            if (value is not null && !(value is JsonValue v && v.TryGetValue<string>(out var s) && s.Length == 0))
                o[name] = value;
        return o;
    }

    internal static JsonNode? Prop(JsonNode? node, string property) => node is JsonObject obj
        ? obj.FirstOrDefault(p => p.Key.Equals(property, StringComparison.OrdinalIgnoreCase)).Value : null;
    internal static string Text(JsonNode? node, string property) => Prop(node, property) switch
    {
        JsonValue value when value.TryGetValue<string>(out var s) => s,
        JsonValue value => value.ToJsonString(),
        _ => "",
    };
    static int? Int(JsonNode? node) => node is JsonValue value
        ? value.TryGetValue<int>(out var n) ? n : value.TryGetValue<long>(out var l)
            && l is >= int.MinValue and <= int.MaxValue ? (int)l
          : value.TryGetValue<string>(out var s) && int.TryParse(s, CultureInfo.InvariantCulture, out var p) ? p : null
        : null;
}
