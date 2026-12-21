using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Project;
using OmlCli.Shared.Terminal;

namespace OmlCli.Studio;

// `oml studio apps|modules|versions|consumers|search|deps|pull|check`: the environment read through oml's part inside
// Service Studio (studio/ in this repo; it started from o11-mcp, MIT), a startup hook `oml studio start` loads into the
// one Service Studio process it starts, serving MCP on 127.0.0.1. It uses Studio's signed-in session, so it needs no
// login and no API permissions. oml finds it from its data folder,
// %LOCALAPPDATA%\oml-cli\studio, with the bearer token in `token` and the port in config.json ("port", default 48720).
// Only its read tools are called (status, listApplications, listModules, getModuleVersions, getConsumers,
// getElementConsumers, searchPublicElements, getApplicationDependencies, downloadModule, downloadModules,
// getTrueChange), by name: a field it adds is ignored, a field it drops reads as empty, a tool or argument it lacks (an
// older one) is named or worked around. Its own write tools refuse a module or application of OutSystems
// (Studio.Guard.cs, the refusal PlatformApps.Refusal). Bare `oml studio` also reports Service Studio's own MCP server
// (Core); the other `oml studio` forms (tabs, focus, open, close) talk to that server only. `start` and `setup` are in
// StudioStart.cs.
static partial class StudioBridge
{
    internal static readonly string[] Verbs = CliUsage.StudioVerbs;
    // The verbs Core runs against Service Studio's own MCP server (CommandTable sends every other verb here, so an
    // unknown one gets this command's error, as JSON under --json).
    internal static readonly string[] CoreVerbs = CliUsage.StudioCoreVerbs;
    internal const string Usage =
        "oml studio | start | setup [--remove] | permit [--until <HH:mm | date-time> --environment <host> | --revoke] | status | performance [--history | --reset] | apps [--filter <text>] | modules [--app <Name>] [--filter <text>] | versions <Module> | consumers <Module>[,<Module>...] [--element <Name>[,<Name>...] [--kind <Kind>]] "
        + "| uses <Element>[,<Element>...] [--producer <Module>] [--kind <Kind>] [--project <name>] [--no-count] | search \"<text>\" [--producer <Module>] [--kind <Kind>] | deps <App> | layout <Module> [--flows <path>[,<path>...]] | api <App> | changes [--since <date>] [--app <Name>] | check <Module> [--keys <key>[,<key>...]] [--cached] | pull <Module> [--version N|published|latest] --out <file.oml> | pull --app <Name>[,<Name>...] | --all [--no-prefix] --out <folder> [--version published|latest]; "
        + "apps, modules, versions, consumers, search, deps and changes return every row (--limit N, 1 to 2000, keeps the first N); every verb but pull takes --refresh; "
        + "exit 1 when an answer is partial or not covered (api or changes: a part under problems; consumers: an extension, a name it could not answer or whose kind it could not check; uses: an unknown row; check: errors or keys the open copy lacks; pull: a module not downloaded), 2 when nothing could be answered";
    internal static string OmlVersion => typeof(StudioBridge).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    // In a folder that pull --app or --all filled: which module version each file is, and the folder of each
    // application.
    internal const string ManifestName = "oml-studio.json";
    // The application of each pulled file, by its path in the folder; oml map build, architecture and check read it
    // (Architecture.ApplicationHint), so a loose .oml gets its application.
    internal const string ApplicationsName = "oml-applications.json";
    internal const string NoApplication = "(no application)";
    // A list asks for every row: no limit is sent, and oml studio answers the whole list. --limit N (1 to MaxLimit, the
    // most oml studio takes as a limit) asks for the first N, and the answer says how many more there are.
    const int MaxLimit = 2000;

    public static int Run(string[] args)
    {
        // commands.studio off: refused here too, whichever route called (ProjectConfig.Gate).
        if (ProjectConfig.Refuse(["studio", .. args]) is { } refused) return refused;
        if (args.Length == 0) return Overview();
        if (args[0] == "start") return Start(args[1..]);
        if (args[0] == "setup") return Setup(args[1..]);
        if (args[0] == "permit") return Permit(args[1..]);
        var watch = System.Diagnostics.Stopwatch.StartNew();
        try
        {
            if (args[0] == "performance") return Performance(args[1..]);
            var (verb, positional, options, flags) = Parse(args);
            string? One(string option) => options.GetValueOrDefault(option);
            // status and uses answer without oml studio too (what was last seen; the map half), so they do not need a
            // client first.
            if (verb is "status" or "uses")
            {
                var (early, earlyCode) =
                    verb == "status" ? StatusVerb()
                    : Uses(
                        positional!,
                        One("--producer"),
                        One("--kind"),
                        One("--project"),
                        !flags.Contains("--no-count"),
                        flags.Contains("--refresh"));
                early["seconds"] = Math.Round(watch.Elapsed.TotalSeconds, 1);
                TerminalOutput.PrintNode(early);
                return earlyCode;
            }
            var limit =
                One("--limit") is { } l ? int.TryParse(l, CultureInfo.InvariantCulture, out var n)
                && n is >= 1 and <= MaxLimit ? n
                : throw new BridgeError($"--limit takes a number from 1 to {MaxLimit}.") : (int?)null;
            using var client = Client.Find();
            // pull always reads the module list fresh: a module's latest upload decides whether its file is up to date.
            client.Refresh = flags.Contains("--refresh") || verb == "pull";
            var status = client.Status();
            var result = verb switch
            {
                "apps" => Apps(client, One("--filter"), limit, ProjectPrefixes()),
                "modules" => Modules(client, One("--app"), One("--filter"), limit),
                "versions" => Versions(client, positional!, limit),
                "consumers" when positional!.Contains(',') || One("--element") is { } e
                    && e.Contains(',') => ConsumersMany(client, positional, One("--element"), One("--kind"), limit),
                "consumers" => Consumers(client, positional!, One("--element"), One("--kind"), limit),
                "search" => Search(client, positional, One("--producer"), One("--kind"), limit),
                "deps" => Deps(client, positional!, limit),
                "layout" => Layout(client, positional!, One("--flows")),
                "check" => CheckModule(client, positional!, One("--keys"), flags.Contains("--cached")),
                "api" => Api(client, positional!),
                "changes" => Changes(client, One("--since"), One("--app"), limit),
                "pull" when positional is not null => PullOne(client, positional, One("--version"), One("--out")!),
                _ => PullMany(
                    client,
                    flags.Contains("--all") ? null
                        : One("--app")!
                            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries),
                    One("--version") ?? "published",
                    One("--out")!,
                    prefixes: flags.Contains("--all") && !flags.Contains("--no-prefix") ? ProjectPrefixes() : null),
            };
            var (output, code) = result;
            output["environment"] ??= status.Host;
            // An older oml part in Service Studio than this oml: it answers, and the next step says to restart Studio.
            if (Stale(status.Version) is { } stale)
            {
                output["studioVersion"] = status.Version;
                output["next"] =
                    output["next"]?.GetValue<string>() is { Length: > 0 } then ? $"{stale} Then: {then}" : stale;
            }
            output["seconds"] = Math.Round(watch.Elapsed.TotalSeconds, 1);
            TerminalOutput.PrintNode(output);
            return code;
        }
        catch (BridgeError e)
        {
            var o = new JsonObject { ["error"] = e.Message };
            if (e.MissingTool is not null) o["missingTool"] = e.MissingTool;
            if (e.Next is not null) o["next"] = e.Next;
            TerminalOutput.PrintNode(o);
            return 2;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            TerminalOutput.PrintNode(
                new JsonObject
                {
                    ["error"] =
                        $"The answer on the oml studio port is not MCP JSON oml can read. Check that the port in config.json in {Client.HomeFolder()} is oml studio's: oml studio."
                });
            return 2;
        }
    }

    // Bare `oml studio`: Service Studio's own MCP server (Core's answer, as before) and, under omlStudio, oml's part
    // inside Service Studio. The exit code is Core's.
    static int Overview()
    {
        // Only Core's stdout (its JSON answer) is captured; its progress lines on stderr ("Approve 'oml-cli' in the
        // Service Studio dialog...") reach the terminal as before, so they never end up inside the answer.
        var (previous, previousRun, output) = (Console.Out, TerminalOutput.InRun, new StringWriter());
        int code;
        Console.SetOut(output);
        TerminalOutput.InRun = true; // captured output is machine JSON, never the human view
        try { code = Program.RunCore(["studio"]); }
        finally { TerminalOutput.InRun = previousRun; Console.SetOut(previous); }
        var text = output.ToString().Trim();
        JsonObject o;
        try
        {
            o = text.Length == 0 ? new JsonObject() : JsonNode.Parse(text) as JsonObject ?? new JsonObject
            {
                ["output"] = text
            };
        }
        catch (JsonException) { o = new JsonObject { ["output"] = text }; }
        o["omlStudio"] = AddinStatus();
        TerminalOutput.PrintNode(o);
        return code;
    }

    // oml's part inside Service Studio: versions, the environment it is signed in to, and the read tools oml uses that
    // it lacks; when it does not answer, why, and `oml studio start`. canary: the update canary (oml studio status
    // only; bare oml studio answers as before and writes no canary record).
    static JsonObject AddinStatus(bool withCanary = false)
    {
        JsonObject? canary = null;
        try
        {
            using var client = Client.Find();
            var raw = client.RawStatus();
            if (withCanary) canary = Canary(client, raw);
            var status = Client.StatusOf(raw);
            var tools = client.ToolNames();
            var used = OmlTools;
            var o = new JsonObject
            {
                ["ready"] = true,
                ["version"] = status.Version,
                ["oml"] = OmlVersion,
                ["serviceStudio"] = status.ServiceStudio,
                ["url"] = client.Url,
                ["home"] = client.Home,
                ["environment"] = status.Host,
                ["user"] = status.User,
                ["tools"] = tools.Length,
            };
            var missing = used.Where(t => !tools.Contains(t)).ToArray();
            if (missing.Length > 0) o["missingTools"] = new JsonArray(missing.Select(m => (JsonNode)m).ToArray());
            if (canary is not null) o["canary"] = canary;
            o["next"] =
                Stale(status.Version)
                ?? (canary?["ok"]?.GetValue<bool>() == false ? canary["next"]?.GetValue<string>() : null)
                ?? "oml studio apps; oml studio modules --app <Name>; oml studio pull --app <Name> --out <folder>";
            return o;
        }
        catch (BridgeError e)
        {
            var o = new JsonObject
            {
                ["ready"] = false,
                ["error"] = e.Message,
                ["next"] = e.Next ?? "oml studio start"
            };
            if (e.MissingTool is not null) o["missingTool"] = e.MissingTool;
            if (canary is not null) o["canary"] = canary;
            return o;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return new JsonObject
            {
                ["ready"] = false,
                ["error"] =
                    $"The answer on the oml studio port is not MCP JSON oml can read. Check the port in config.json in {Client.HomeFolder()}.",
                ["next"] = "oml studio start"
            };
        }
    }

    // The next step when the running oml part is older than this oml (null when it is the same or newer).
    internal static string? Stale(string? running)
    {
        var mine = Version.TryParse(OmlVersion, out var m) ? m : null;
        var theirs = running is { Length: > 0 } && Version.TryParse(running.Split('-', '+')[0], out var t) ? t : null;
        if (mine is null || theirs is not null && theirs >= mine) return null;
        return $"Service Studio runs oml studio {(running is { Length: > 0 } ? running : "of an unknown version")}, older than this oml ({OmlVersion}): close Service Studio and start it again with oml studio start.";
    }

    // project.prefix of the project's config: the prefixes oml studio pull --all keeps (null: none set, no filter).
    static string[]? ProjectPrefixes() =>
        ProjectConfig.Load(null).Get("project.prefix")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 } p ? p
            : null;

    static bool HasPrefix(string app, string[] prefixes) =>
        prefixes.Any(p => app.StartsWith(p, StringComparison.OrdinalIgnoreCase));
}
