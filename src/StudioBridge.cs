using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Project;
using OmlCli.Shared.Studio;
using OmlCli.Shared.Terminal;

namespace OmlCli;

// `oml studio apps|modules|versions|consumers|search|deps|pull|check`: the environment read through oml's part inside Service
// Studio (studio/ in this repo; it started from o11-mcp, MIT), a startup hook `oml studio start` loads into the one
// Service Studio process it starts, serving MCP on 127.0.0.1. It uses Studio's signed-in session, so it needs no login
// and no API permissions. oml finds it from its data folder,
// %LOCALAPPDATA%\oml-cli\studio, with the bearer token in `token` and the port in config.json ("port", default 48720).
// Only its read tools are called (status, listApplications, listModules, getModuleVersions, getConsumers,
// getElementConsumers, searchPublicElements, getApplicationDependencies, downloadModule, downloadModules, getTrueChange), by name: a
// field it adds is ignored, a field it drops reads as empty, a tool or argument it lacks (an older one) is named or
// worked around. Its own write tools refuse a module or application of OutSystems (Studio.Guard.cs, the refusal
// PlatformApps.Refusal). Bare `oml studio` also reports Service Studio's own MCP server (Core); the other `oml studio`
// forms (tabs, focus, open, close) talk to that server only. `start` and `setup` are in StudioStart.cs.
static partial class StudioBridge
{
    internal static readonly string[] Verbs = CliUsage.StudioVerbs;
    // The verbs Core runs against Service Studio's own MCP server (CommandTable sends every other verb here, so an unknown
    // one gets this command's error, as JSON under --json).
    internal static readonly string[] CoreVerbs = CliUsage.StudioCoreVerbs;
    internal const string Usage = "oml studio | start | setup [--remove] | permit [--until <HH:mm | date-time> --environment <host> | --revoke] | status | apps [--filter <text>] | modules [--app <Name>] [--filter <text>] | versions <Module> | consumers <Module>[,<Module>...] [--element <Name>[,<Name>...] [--kind <Kind>]] "
        + "| uses <Element>[,<Element>...] [--producer <Module>] [--kind <Kind>] [--project <name>] [--no-count] | search \"<text>\" [--producer <Module>] [--kind <Kind>] | deps <App> | layout <Module> [--flows <path>[,<path>...]] | api <App> | changes [--since <date>] [--app <Name>] | check <Module> [--keys <key>[,<key>...]] [--cached] | pull <Module> [--version N|published|latest] --out <file.oml> | pull --app <Name>[,<Name>...] | --all [--no-prefix] --out <folder> [--version published|latest]; "
        + "apps, modules, versions, consumers, search, deps and changes return every row (--limit N, 1 to 2000, keeps the first N); every verb but pull takes --refresh; "
        + "exit 1 when an answer is partial or not covered (api or changes: a part under problems; consumers: an extension, a name it could not answer or whose kind it could not check; uses: an unknown row; check: errors or keys the open copy lacks; pull: a module not downloaded), 2 when nothing could be answered";
    internal static string OmlVersion => typeof(StudioBridge).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    // In a folder that pull --app or --all filled: which module version each file is, and the folder of each application.
    internal const string ManifestName = "oml-studio.json";
    // The application of each pulled file, by its path in the folder; oml map build, architecture and check read it
    // (Architecture.ApplicationHint), so a loose .oml gets its application.
    internal const string ApplicationsName = "oml-applications.json";
    internal const string NoApplication = "(no application)";
    // A list asks for every row: no limit is sent, and oml studio answers the whole list. --limit N (1 to MaxLimit, the most
    // oml studio takes as a limit) asks for the first N, and the answer says how many more there are.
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
            var (verb, positional, options, flags) = Parse(args);
            string? One(string option) => options.GetValueOrDefault(option);
            // status and uses answer without oml studio too (what was last seen; the map half), so they do not need a client first.
            if (verb is "status" or "uses")
            {
                var (early, earlyCode) = verb == "status" ? StatusVerb() : Uses(positional!, One("--producer"), One("--kind"), One("--project"), !flags.Contains("--no-count"), flags.Contains("--refresh"));
                early["seconds"] = Math.Round(watch.Elapsed.TotalSeconds, 1);
                TerminalOutput.PrintNode(early);
                return earlyCode;
            }
            var limit = One("--limit") is { } l ? int.TryParse(l, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= MaxLimit ? n : throw new BridgeError($"--limit takes a number from 1 to {MaxLimit}.") : (int?)null;
            using var client = Client.Find();
            // pull always reads the module list fresh: a module's latest upload decides whether its file is up to date.
            client.Refresh = flags.Contains("--refresh") || verb == "pull";
            var status = client.Status();
            var result = verb switch
            {
                "apps" => Apps(client, One("--filter"), limit, ProjectPrefixes()),
                "modules" => Modules(client, One("--app"), One("--filter"), limit),
                "versions" => Versions(client, positional!, limit),
                "consumers" when positional!.Contains(',') || One("--element") is { } e && e.Contains(',') => ConsumersMany(client, positional, One("--element"), One("--kind"), limit),
                "consumers" => Consumers(client, positional!, One("--element"), One("--kind"), limit),
                "search" => Search(client, positional, One("--producer"), One("--kind"), limit),
                "deps" => Deps(client, positional!, limit),
                "layout" => Layout(client, positional!, One("--flows")),
                "check" => CheckModule(client, positional!, One("--keys"), flags.Contains("--cached")),
                "api" => Api(client, positional!),
                "changes" => Changes(client, One("--since"), One("--app"), limit),
                "pull" when positional is not null => PullOne(client, positional, One("--version"), One("--out")!),
                _ => PullMany(client, flags.Contains("--all") ? null : One("--app")!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), One("--version") ?? "published", One("--out")!, prefixes: flags.Contains("--all") && !flags.Contains("--no-prefix") ? ProjectPrefixes() : null),
            };
            var (output, code) = result;
            output["environment"] ??= status.Host;
            // An older oml part in Service Studio than this oml: it answers, and the next step says to restart Studio.
            if (Stale(status.Version) is { } stale)
            {
                output["studioVersion"] = status.Version;
                output["next"] = output["next"]?.GetValue<string>() is { Length: > 0 } then ? $"{stale} Then: {then}" : stale;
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
            TerminalOutput.PrintNode(new JsonObject { ["error"] = $"The answer on the oml studio port is not MCP JSON oml can read. Check that the port in config.json in {Client.HomeFolder()} is oml studio's: oml studio." });
            return 2;
        }
    }

    // ---- The commands ----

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
        try { o = text.Length == 0 ? new JsonObject() : JsonNode.Parse(text) as JsonObject ?? new JsonObject { ["output"] = text }; }
        catch (JsonException) { o = new JsonObject { ["output"] = text }; }
        o["omlStudio"] = AddinStatus();
        TerminalOutput.PrintNode(o);
        return code;
    }

    // oml's part inside Service Studio: versions, the environment it is signed in to, and the read tools oml uses that it
    // lacks; when it does not answer, why, and `oml studio start`. canary: the update canary (oml studio status only; bare
    // oml studio answers as before and writes no canary record).
    static JsonObject AddinStatus(bool withCanary = false)
    {
        JsonObject? canary = null;
        try
        {
            using var client = Client.Find();
            var raw = client.RawStatus();
            if (withCanary) canary = Canary(client, raw);
            var status = client.StatusOf(raw);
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
            o["next"] = Stale(status.Version) ?? (canary?["ok"]?.GetValue<bool>() == false ? canary["next"]?.GetValue<string>() : null)
                ?? "oml studio apps; oml studio modules --app <Name>; oml studio pull --app <Name> --out <folder>";
            return o;
        }
        catch (BridgeError e)
        {
            var o = new JsonObject { ["ready"] = false, ["error"] = e.Message, ["next"] = e.Next ?? "oml studio start" };
            if (e.MissingTool is not null) o["missingTool"] = e.MissingTool;
            if (canary is not null) o["canary"] = canary;
            return o;
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException or FormatException)
        {
            return new JsonObject { ["ready"] = false, ["error"] = $"The answer on the oml studio port is not MCP JSON oml can read. Check the port in config.json in {Client.HomeFolder()}.", ["next"] = "oml studio start" };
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
        ProjectConfig.Load(null).Get("project.prefix").Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries) is { Length: > 0 } p ? p : null;

    static bool HasPrefix(string app, string[] prefixes) => prefixes.Any(p => app.StartsWith(p, StringComparison.OrdinalIgnoreCase));

    static (JsonObject, int) Apps(Client client, string? filter, int? limit, string[]? prefixes = null)
    {
        var a = Args(("filter", filter), ("limit", limit));
        var page = Page.Of(client.Call("apps", "listApplications", a));
        var rows = page.Items.Select(x => (JsonNode)Row(
            ("name", Text(x, "Name")), ("kind", Text(x, "ApplicationKind")), ("key", Text(x, "Key")),
            ("project", prefixes is not null && HasPrefix(Text(x, "Name"), prefixes) ? true : null),
            ("modules", Prop(x, "Modules") is JsonArray m ? m.DeepClone() : null))).ToArray();
        var o = page.Header(rows.Length);
        o["applications"] = new JsonArray(rows);
        if (rows.Any(r => IsServiceCenter(Text(r, "name")))) o["serviceCenterNote"] = ServiceCenterNote;
        o["next"] = page.More(limit, "narrow with --filter <text>", "oml studio modules --app <Name>; oml studio deps <Name>; oml studio pull --app <Name> --out <folder>");
        return (o, 0);
    }

    static (JsonObject, int) Modules(Client client, string? app, string? filter, int? limit)
    {
        var page = Page.Of(client.Call("modules", "listModules", Args(("application", app), ("filter", filter), ("limit", limit))));
        var rows = page.Items.Select(x => (JsonNode)ModuleRow(x)).ToArray();
        string? appName = null;
        if (rows.Length == 0 && app is not null)
        {
            // Nothing listed: an application the environment does not have is an error (exit 2), and so is one with no
            // module at all; one whose modules --filter left out is an empty answer that says so.
            var (real, names) = FindApp(client, app);
            if (real is null) throw UnknownApp(names, app, c => $"oml studio modules --app {Quote(c)}" + (filter is not null ? $" --filter {Quote(filter)}" : ""));
            if (filter is null || Page.Of(client.Call("modules", "listModules", Args(("application", real), ("limit", 1)))).Items.Length == 0)
                throw new BridgeError($"Application '{real}' has no modules{(IsServiceCenter(real) ? " in Service Studio's module list. " + ServiceCenterNote : ".")}") { Next = "oml studio apps --filter " + Quote(real) };
            appName = real;
        }
        var o = page.Header(rows.Length);
        if (appName is not null) o["application"] = appName;
        o["modules"] = new JsonArray(rows);
        if (IsServiceCenter(app) || rows.Any(r => IsServiceCenter(Text(r, "application"))) || (app is null && FilterMatchesServiceCenter(filter))) o["serviceCenterNote"] = ServiceCenterNote;
        o["next"] = appName is not null
            ? $"No module of application '{appName}' matches '{filter}': oml studio modules --app {Quote(appName)} lists them all."
            : page.More(limit, "narrow with --app <Name> or --filter <text>", "oml studio versions <Module>; oml studio consumers <Module>; oml studio pull <Module> --out <file.oml>");
        return (o, 0);
    }

    // Service Studio's module list (GetModules, passed on unfiltered) comes from the server without Service Center's own
    // ServiceCenter module, the platform's (System) producer: apps and modules say so where Service Center is in the answer.
    const string ServiceCenterNote = "Service Studio's module list (GetModules) comes from the server without Service Center's own ServiceCenter module (the platform's (System) producer), "
        + "so Service Center's modules here leave it out: oml studio api \"Service Center\" shows it.";

    static bool IsServiceCenter(string? application) => string.Equals(application?.Trim(), "Service Center", StringComparison.OrdinalIgnoreCase);
    // Service Center's own module by name, or as oml inspect names the platform's producer.
    static bool IsServiceCenterModule(string? module) => module?.Trim() is { } m && (m.Equals("ServiceCenter", StringComparison.OrdinalIgnoreCase) || m.Equals("(System)", StringComparison.OrdinalIgnoreCase));
    // A --filter that is after ServiceCenter (or names it): the list cannot have it, so the answer says why. A real match: the
    // name itself ("ServiceCenter", "(System)", "Service Center"), a filter that holds it, or a piece of it that crosses from
    // Service into Center ("viceCen", "ServiceC"); never a short or one-word filter ("e", "er", "Service", "Center") that many
    // other module names match too.
    internal static bool FilterMatchesServiceCenter(string? filter) => filter?.Trim() is { Length: > 0 } f
        && (IsServiceCenterModule(f) || IsServiceCenter(f) || f.Contains("ServiceCenter", StringComparison.OrdinalIgnoreCase) || f.Contains("Service Center", StringComparison.OrdinalIgnoreCase)
            || (f.Length >= 4 && "ServiceCenter".Contains(f, StringComparison.OrdinalIgnoreCase) && f.Contains("eC", StringComparison.OrdinalIgnoreCase)));

    // An extension's row has Kind "Extension" and a default ESpaceKind, so Kind decides for it.
    static bool IsExtension(JsonNode? module) => Text(module, "Kind").Equals("Extension", StringComparison.OrdinalIgnoreCase);

    static JsonObject ModuleRow(JsonNode? x) => Row(
        ("name", Text(x, "Name")), ("kind", IsExtension(x) ? "Extension" : Text(x, "ESpaceKind") is { Length: > 0 } k ? k : Text(x, "Kind")), ("application", Text(x, "ApplicationName")),
        ("version", Int(Prop(x, "Version"))), ("uploadedBy", Text(x, "UploaderUsername")), ("uploadedDate", Text(x, "UploadDate")),
        ("active", Prop(x, "IsActive") is JsonValue v && v.TryGetValue<bool>(out var b) && !b ? false : null));

    static (JsonObject, int) Versions(Client client, string module, int? limit)
    {
        JsonNode? result;
        try { result = client.Call("versions", "getModuleVersions", Args(("module", module), ("limit", limit)), next: "oml studio modules"); }
        catch (BridgeError e) when (IsNoSuchModule(e)) { throw UnknownModuleFor(client, module, e, close => $"oml studio versions {Quote(close)}"); }
        var page = Page.Of(result);
        // A kept list misses a version published since (in Service Studio, outside oml). The module list knows the latest
        // version too (kept as well, but fetched separately): a higher one there means this list is stale, so it is read again.
        if (page.CacheAge is > 0 && client.Takes("getModuleVersions", "refresh")
            && LatestListed(client, Text(Page.ResultOf(result), "Module") is { Length: > 0 } listedName ? listedName : module) is { } latest
            && latest > page.Items.Select(x => Int(Prop(x, "Version")) ?? 0).DefaultIfEmpty(0).Max())
            page = Page.Of(result = client.Call("versions", "getModuleVersions", Args(("module", module), ("limit", limit), ("refresh", true)), next: "oml studio modules"));
        var published = Int(Prop(Page.ResultOf(result), "PublishedVersion"));
        var rows = page.Items.Select(x => (JsonNode)Row(
            ("version", Int(Prop(x, "Version"))), ("published", Prop(x, "Published") is JsonValue v && v.TryGetValue<bool>(out var b) && b ? true : null),
            ("uploadedBy", Text(x, "UploaderUsername")), ("uploadedDate", Text(x, "UploadDate")), ("comment", Text(x, "CommitMessage")))).ToArray();
        var o = page.Header(rows.Length);
        var name = Text(Page.ResultOf(result), "Module") is { Length: > 0 } real ? real : module;   // the environment's spelling
        o["module"] = name;
        o["publishedVersion"] = published;
        o["versions"] = new JsonArray(rows);
        o["next"] = page.More(limit, null, $"oml studio pull {Quote(name)} --version <version> --out <file.oml>");
        return (o, 0);
    }

    // The latest version the module list gives for the module (exact name), null when it gives none or cannot be read.
    static int? LatestListed(Client client, string module)
    {
        try
        {
            return Page.Of(client.Call("versions", "listModules", Args(("filter", module)))).Items
                .Where(x => Text(x, "Name").Equals(module, StringComparison.OrdinalIgnoreCase)).Select(x => Int(Prop(x, "Version"))).Max();
        }
        catch (BridgeError e) when (!e.NotRunning) { return null; }
    }

    // consumers = the modules that reference the module (or one public element of it): Service Studio's references, as the
    // server has them from the consumers' published versions. Where in them the element is used is oml map uses.
    static (JsonObject, int) Consumers(Client client, string module, string? element, string? kind, int? limit)
    {
        JsonNode? result;
        try
        {
            result = element is null
            ? client.Call("consumers", "getConsumers", Args(("module", module), ("limit", limit)), next: "oml studio modules")
            : client.Call("consumers", "getElementConsumers", Args(("element", element), ("producer", module), ("kind", kind), ("limit", limit)), next: $"oml studio search {Quote(element)} --producer {Quote(module)}");
        }
        catch (BridgeError e) when (element is null && IsNoSuchModule(e)) { throw UnknownModuleFor(client, module, e, close => $"oml studio consumers {Quote(close)}"); }
        var page = Page.Of(result);
        var rows = page.Items.Select(x => (JsonNode)Row(("name", Text(x, "Name")), ("application", Text(x, "Application")), ("key", Text(x, "Key")))).ToArray();
        var o = page.Header(rows.Length);
        o["module"] = module;
        if (element is not null) o["element"] = element;
        o["consumers"] = new JsonArray(rows);
        // The server keeps no consumer list for an extension: its empty list does not mean nothing uses it (exit 1).
        if (element is null && rows.Length == 0 && (page.Total ?? 0) == 0)
        {
            var (found, read) = FindModuleRow(client, module);
            if (found is not null && IsExtension(found))
            {
                o["module"] = Text(found, "Name");
                o["covered"] = false;
                o["note"] = NotCovered(Text(found, "Name"));
                o["next"] = NotCoveredNext;
                return (o, 1);
            }
            if (!read)
            {
                o["extensionChecked"] = false;
                o["note"] = ExtensionUnknown(module);
                o["next"] = $"Run oml studio consumers {Quote(module)} again; oml studio modules --filter {Quote(module)} shows its kind.";
                return (o, 1);
            }
        }
        o["note"] = "References from the consumers' published versions, not uses: oml map uses <element> says where a flow calls it.";
        o["next"] = page.More(limit, null, "oml studio pull --app <Name> --out <folder>, then oml map build <project> --in <folder> and oml map uses <element>");
        return (o, 0);
    }

    static string NotCovered(string module) =>
        $"{module} is an extension: the server keeps no consumer list for extensions, so an empty list here does not mean that nothing references it; oml studio can't cover it.";
    const string NotCoveredNext = "Find its consumers in the module files: oml studio pull --all --out <folder>, then oml map build <project> --in <folder> and oml map uses <element>.";

    // A module's row in the environment's module list (names match in any case), or null when there is none or the list
    // could not be read.
    static JsonNode? ModuleRowOf(Client client, string module) => FindModuleRow(client, module).Row;

    // The same, and whether the list answered for it: Read is false when the list could not be read or was cut short
    // without the module, so a missing row there says nothing.
    // fresh: the list fetched from the server now, not the one oml studio keeps (up to minutes old), when oml studio takes refresh.
    static (JsonNode? Row, bool Read) FindModuleRow(Client client, string module, bool fresh = false)
    {
        try
        {
            var page = Page.Of(client.Call("modules", "listModules", Args(("filter", module),
                ("refresh", fresh && client.Takes("listModules", "refresh") ? true : null))));
            var row = page.Items.FirstOrDefault(x => Text(x, "Name").Equals(module, StringComparison.OrdinalIgnoreCase));
            return (row, row is not null || (page.Total ?? page.Items.Length) <= page.Items.Length);
        }
        catch (BridgeError e) when (!e.NotRunning) { return (null, false); }
    }

    static string ExtensionUnknown(string module) =>
        $"No consumers, but whether {module} is an extension could not be checked (the module list could not be read): the server keeps no consumer list for an extension, so this empty list may not mean that nothing references it.";

    // The add-on's refusal for a module that is not open ("X isn't open in Service Studio ... Open it first"), and a module
    // given by name (not a tabId with '/', not a module key), as the add-on's own NotOpenOrMissing tells them apart.
    static bool IsNotOpen(string message) =>
        message.Contains("isn't open", StringComparison.OrdinalIgnoreCase) || message.Contains("is not open", StringComparison.OrdinalIgnoreCase);
    static bool IsPlainName(string module) => module.Trim() is { Length: > 0 } name && !name.Contains('/') && !Guid.TryParse(name, out _);

    // The add-on's refusal for a module name or key the environment has none of ("No module named X on host: there is
    // nothing to open"), and its error with the step to find the name: never to open a module that does not exist.
    static bool IsNoSuchModule(BridgeError e) => !e.NotRunning && e.MissingTool is null && e.Message.Contains("No module named", StringComparison.Ordinal);
    // --filter matches names only: for a module key, the whole list (each row has its key with --details in pull's listing).
    static BridgeError FindNameInstead(BridgeError e, string module) => new(e.Message)
    { Next = Guid.TryParse(module.Trim(), out _) ? "oml studio modules lists the modules' names; use the name instead of the key." : $"oml studio modules --filter {Quote(module)} finds the module's name." };

    // check of a module that is not open: when the environment has no module by that name either, the error says
    // so with the closest names, and the next step is to find the name, not to open it. Null when the module exists (the
    // add-on's own "isn't open" and its open step stand), or when the whole list could not be read (nothing to say for sure).
    static BridgeError? NoSuchModule(Client client, string module)
    {
        Page page;
        string[] names;
        try
        {
            page = Page.Of(client.Call("modules", "listModules", Args()));
            if (!NamesOf(page).Contains(module, StringComparer.OrdinalIgnoreCase)) page = FetchedNow(client, "modules", "listModules", page);
            names = NamesOf(page);
        }
        catch (BridgeError e) when (!e.NotRunning) { return null; }
        if (names.Contains(module, StringComparer.OrdinalIgnoreCase) || (page.Total ?? names.Length) > page.Items.Length) return null;
        var close = Closest(module, names);
        return new BridgeError($"{module} isn't open in Service Studio, and {page.Host ?? "this environment"} has no module named {module}."
            + (close.Length > 0 ? $" Closest: {string.Join(", ", close)}." : ""))
        { Next = $"oml studio modules --filter {Quote(module)} finds the module's name. A module that is only a .oml file (never uploaded): open that file in Service Studio, then run this again." };
    }

    // consumers A,B,C (each module's consumers) or consumers <Producer> --element X,Y (each element's): one call to oml studio
    // (getConsumers modules / getElementConsumers elements, a few at a time inside Studio); an older one without those
    // arguments gets one call per name. A name that fails is a row with its reason (exit 1), the rest still answer.
    static (JsonObject, int) ConsumersMany(Client client, string module, string? element, string? kind, int? limit)
    {
        static string[] Split(string list) => list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var byElement = element is not null;
        if (byElement && module.Contains(','))
            throw new BridgeError("With --element, name one producer module: oml studio consumers <Producer> --element <Name>[,<Name>...].");
        var names = Split(byElement ? element! : module);
        var (tool, many) = byElement ? ("getElementConsumers", "elements") : ("getConsumers", "modules");
        var rows = new List<JsonNode>();
        int? age = null;
        if (client.Takes(tool, many))
        {
            var a = Args((many, string.Join(",", names)), ("limit", limit));
            if (byElement) { a["producer"] = module; if (kind is not null) a["kind"] = kind; }
            TerminalProgress.Message($"Reading the consumers of {names.Length} {(byElement ? "elements" : "modules")}...");
            var result = Page.ResultOf(client.CallUntilDone("consumers", tool, a, "Reading consumers"));
            foreach (var x in Page.Of(Prop(result, byElement ? "Elements" : "Modules")).Items)
            {
                var consumers = Page.Of(Prop(x, "Consumers"));
                if (consumers.CacheAge is { } c) age = Math.Max(age ?? 0, c);
                rows.Add(ManyRow(byElement, ElementName(Text(x, byElement ? "Element" : "Name")), Text(x, byElement ? "Producer" : "Application"), Text(x, "Kind"),
                    Text(x, "Status"), UserWords(Text(x, "Reason")), Prop(x, "Consumers") is null ? null : consumers));
            }
            if (Int(Prop(result, "Unreached")) is { } unreached and > 0)
                rows.Add(Row(("status", "unreached"), ("reason", $"{unreached} of {names.Length} were not reached in time: ask again for those.")));
        }
        else
            foreach (var name in names)
            {
                try
                {
                    var a = byElement ? Args(("element", name), ("producer", module), ("kind", kind), ("limit", limit)) : Args(("module", name), ("limit", limit));
                    var page = Page.Of(client.Call("consumers", tool, a));
                    if (page.CacheAge is { } c) age = Math.Max(age ?? 0, c);
                    rows.Add(ManyRow(byElement, name, byElement ? module : "", "", "", "", page));
                }
                catch (BridgeError e) when (e.MissingTool is null && !e.NotRunning) { rows.Add(ManyRow(byElement, name, byElement ? module : "", "", "failed", e.Message, null)); }
            }
        // A module with no consumer that is an extension: the server keeps no consumer list for it (status notCovered).
        JsonObject[] empty = byElement ? [] : rows.OfType<JsonObject>().Where(r => Prop(r, "status") is null && Int(Prop(r, "total")) == 0).ToArray();
        if (empty.Length > 0)
        {
            var listed = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
            var whole = true;
            try
            {
                var page = Page.Of(client.Call("consumers", "listModules", Args()));
                whole = (page.Total ?? page.Items.Length) <= page.Items.Length;
                foreach (var m in page.Items)
                    if (Text(m, "Name") is { Length: > 0 } n) listed.TryAdd(n, m!);
            }
            catch (BridgeError e) when (!e.NotRunning) { whole = false; }
            // A module past a list cut at MaxLimit (or a list that could not be read) is looked up by its name.
            foreach (var row in empty)
            {
                (JsonNode? m, bool read) = (listed.GetValueOrDefault(Text(row, "module")), true);
                if (m is null && !whole) (m, read) = FindModuleRow(client, Text(row, "module"));
                if (m is not null && IsExtension(m)) { row["status"] = "notCovered"; row["reason"] = NotCovered(Text(m, "Name")); }
                else if (!read) { row["status"] = "extensionUnknown"; row["reason"] = ExtensionUnknown(Text(row, "module")); }
            }
        }
        var notCovered = rows.Count(r => Text(r, "status") == "notCovered");
        var extensionUnknown = rows.Count(r => Text(r, "status") == "extensionUnknown");
        var failed = rows.Count(r => Prop(r, "status") is not null) - notCovered - extensionUnknown;
        var o = new JsonObject { ["total"] = names.Length, ["failed"] = failed };
        if (notCovered > 0) o["notCovered"] = notCovered;
        if (extensionUnknown > 0) o["extensionUnknown"] = extensionUnknown;
        if (age is { } ageSeconds) o["cacheAgeSeconds"] = ageSeconds;
        if (CacheNote(age) is { } cacheNote) o["cacheNote"] = cacheNote;
        if (byElement) o["module"] = module;
        o[byElement ? "elements" : "modules"] = new JsonArray(rows.ToArray());
        o["note"] = "References from the consumers' published versions, not uses: oml map uses <element> says where a flow calls it.";
        o["next"] = string.Join(" ", new[]
        {
            failed > 0 ? "A row with status failed or unreached says why it has no consumers; fix the name (oml studio search, oml studio modules --filter) and ask again." : null,
            notCovered > 0 ? "A row with status notCovered is an extension, which the server keeps no consumer list for. " + NotCoveredNext : null,
            extensionUnknown > 0 ? "A row with status extensionUnknown has no consumers, but the module list that says whether it is an extension could not be read: ask again." : null,
            failed + notCovered + extensionUnknown == 0 ? "oml studio pull --app <Name> --out <folder>, then oml map build <project> --in <folder> and oml map uses <element>" : null,
        }.Where(s => s is not null));
        return (o, failed + notCovered + extensionUnknown > 0 ? 1 : 0);
    }

    // oml studio names an element of a bulk answer "Name (Kind) in Producer": the name alone (kind and producer have their own fields).
    static string ElementName(string described) => described.IndexOf(" (", StringComparison.Ordinal) is var i and > 0 ? described[..i] : described;

    static JsonObject ManyRow(bool byElement, string name, string owner, string kind, string status, string reason, Page? consumers)
    {
        var row = byElement ? Row(("element", name), ("producer", owner), ("kind", kind)) : Row(("module", name), ("application", owner));
        if (status.Length > 0) { row["status"] = status; row["reason"] = reason; }
        if (consumers is not null)
        {
            row["total"] = consumers.Total ?? consumers.Items.Length;
            row["returned"] = consumers.Items.Length;
            row["consumers"] = new JsonArray(consumers.Items.Select(x => (JsonNode)Row(("name", Text(x, "Name")), ("application", Text(x, "Application")), ("key", Text(x, "Key")))).ToArray());
        }
        return row;
    }

    static (JsonObject, int) Search(Client client, string? text, string? producer, string? kind, int? limit)
    {
        var page = Page.Of(client.Call("search", "searchPublicElements", Args(("text", text), ("producer", producer), ("kind", kind), ("limit", limit))));
        var rows = page.Items.Select(x => (JsonNode)Row(("name", Text(x, "Name")), ("kind", Text(x, "Kind")), ("producer", Text(x, "Producer")),
            ("description", Text(x, "Description")))).ToArray();
        var o = page.Header(rows.Length);
        o["elements"] = new JsonArray(rows);
        o["next"] = rows.Length == 0 && (kind is not null || producer is not null) ? EmptySearch(client, text, producer, kind)
            : rows.Length == 0 ? $"No public element's name matches '{text}': try a shorter text, or narrow by --producer <Module> or --kind <Kind> alone."
            : page.More(limit, SearchNarrow(producer, kind), "oml studio consumers <Producer> --element <Name>");
        return (o, 0);
    }

    // How to narrow a search: by the filters it does not have yet (it used to offer --kind <Kind> to a search that had --kind).
    static string? SearchNarrow(string? producer, string? kind) => (producer, kind) switch
    {
        (null, null) => "narrow with --producer <Module> or --kind <Kind>",
        (null, _) => "narrow with --producer <Module> or a text",
        (_, null) => "narrow with --kind <Kind> or a text",
        _ => "narrow with a text",
    };

    // No element with --kind or --producer: a kind no public element has, or a module the environment does not have, is an
    // error (exit 2) that names the right ones; valid filters that leave nothing together say which to drop.
    static string EmptySearch(Client client, string? text, string? producer, string? kind)
    {
        static int Hits(Page p) => p.Total ?? p.Items.Length;
        if (kind is not null && Hits(Page.Of(client.Call("search", "searchPublicElements", Args(("kind", kind), ("limit", 1))))) == 0)
        {
            var every = Page.Of(client.Call("search", "searchPublicElements", Args()));
            var kinds = every.Items.Select(x => Text(x, "Kind")).Where(k => k.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var near = Closest(kind, kinds);
            // The kinds of every public element (the whole list is asked for); an older oml studio that still cut it is said.
            var of = Hits(every) > every.Items.Length ? $" (of the {every.Items.Length} of {Hits(every)} public elements an older oml studio answered: close Service Studio and start it again with oml studio start for all)" : "";
            throw new BridgeError($"No public element in this environment has kind '{kind}'." + (near.Length > 0 ? $" Closest: {string.Join(", ", near)}." : "")
                + (kinds.Length > 0 ? $" Kinds the public elements have{of}: {string.Join(", ", kinds)}." : ""))
            { Next = text is null ? "oml studio search --kind <Kind>" : $"oml studio search {Quote(text)} --kind <Kind>" };
        }
        if (producer is not null && Hits(Page.Of(client.Call("search", "searchPublicElements", Args(("producer", producer), ("limit", 1))))) == 0)
        {
            if (ModuleRowOf(client, producer) is { } module)
                return $"{Text(module, "Name")} exposes no public element: oml studio search {(text is null ? "" : Quote(text) + " ")}without --producer looks in every module.";
            var listing = Page.Of(client.Call("search", "listModules", Args()));
            var near = Closest(producer, listing.Items.Select(x => Text(x, "Name")).Where(n => n.Length > 0));
            throw new BridgeError($"No module named '{producer}' in this environment." + (near.Length > 0 ? $" Closest: {string.Join(", ", near)}." : ""))
            { Next = "oml studio modules --filter " + Quote(producer) };
        }
        return "No public element matches " + string.Join(" and ", new[] { text is null ? null : $"'{text}'", kind is null ? null : $"--kind {kind}", producer is null ? null : $"--producer {producer}" }.Where(s => s is not null))
            + " together: drop a filter or change the text.";
    }

    // check <Module>: Service Studio's own TrueChange messages of the module open in it (getTrueChange), every one, as
    // its TrueChange tab lists them; --keys keeps those on these elements or inside them (the keys apply and describe
    // report); --cached reads Studio's verify caches as they are instead of bringing them up to date. Exit 1 with errors or missing keys, 2 when Studio could not verify.
    static (JsonObject, int) CheckModule(Client client, string module, string? keys, bool cached)
    {
        JsonNode? result;
        try
        {
            result = client.Call("check", "getTrueChange", Args(("module", module), ("keys", keys), ("cachedOnly", cached ? true : null)),
                next: $"Open {module} in Service Studio first (oml studio open {Quote(module)} asks the user), then run oml studio check {Quote(module)} again.");
        }
        // Not open: when the environment has no module by that name either, the error says so, and the next step is to find
        // the name, never to open a module that does not exist. Only for the add-on's not-open refusal of a plain name (no
        // '/' of a tabId, not a key: the list matches names): any other failure, or a key or tabId, keeps the add-on's message.
        catch (BridgeError e) when (IsNoSuchModule(e))
        {
            // The add-on's own NotOpenOrMissing found no such module: its message names the host and close matches.
            throw FindNameInstead(e, module);
        }
        catch (BridgeError e) when (e.MissingTool is null && !e.NotRunning && IsNotOpen(e.Message) && IsPlainName(module))
        {
            if (NoSuchModule(client, module) is { } missing) throw missing;
            throw;
        }
        // A tabId or a module key that no open tab matches: never "oml studio open <tabId>" (open takes a name).
        catch (BridgeError e) when (e.MissingTool is null && !e.NotRunning && IsNotOpen(e.Message) && !IsPlainName(module))
        {
            throw NotOpenByTabOrKey(e, module, "check");
        }
        var o = TrueChange.Shape(result);
        var errors = Int(Prop(o, "errors")) ?? 0;
        var unverified = TrueChange.CouldNotVerify(o);
        var keysMissing = Prop(o, "keysMissing") is JsonArray { Count: > 0 };
        var keysNext = keysMissing ? SortMissingKeys(client, o, Page.ResultOf(result), Text(o, "module") is { Length: > 0 } open ? open : module, keys) : null;
        o["next"] = unverified
            ? $"Service Studio could not verify {Quote(module)} just now: the messages above come from its caches and may be empty or out of date, so this is not a clean result. Run oml studio check {Quote(module)} again shortly."
            : keysNext is not null
            ? keysNext
            : errors > 0
                ? "Fix each error at its element (elementKey and path say where; oml describe <module.oml> <Element> shows it), apply, open the changed module in Service Studio again, then check again."
                : "Service Studio reports no errors on this module.";
        // Exit 1 with errors or with keys the open copy lacks (nothing verified for them); 2 when Studio could not verify.
        return (o, unverified ? 2 : errors > 0 || keysMissing ? 1 : 0);
    }

    // The add-on's refusal of a tabId or module key that no open tab matches, with a step that works: a tabId is found again
    // through the module's name (open takes a name, never a tabId), a key through the module list. The add-on's message stays,
    // with the MCP tool it names (listOpenModules) said as the oml command that shows the open modules.
    static BridgeError NotOpenByTabOrKey(BridgeError e, string module, string verb)
    {
        // The add-on's words for its MCP tool listOpenModules are already the oml command (UserWords, in Client.Call).
        return new BridgeError(UserWords(e.Message))
        {
            Next = module.Contains('/')
                ? $"That tabId matches no open tab (a tabId stops matching once its tab closes or holds another module): run oml studio {verb} <Module> with the module's name; oml studio tabs lists the open modules. A name open in more than one tab gets an error that lists each tab's tabId."
                : $"No open tab holds the module with that key: oml studio modules lists the modules' names; open it in Service Studio (oml studio open <Module> asks the user), then run oml studio {verb} <Module> by name.",
        };
    }

    // check --keys: the keys the open copy lacks, sorted by why, so only a key of this module that the copy lacks says "open
    // another version". keysMalformed: no "<moduleKey>*<elementKey>" shape. keysOtherModule: the part before '*' is another
    // module's key (named when the module list has it). The rest stay as missing from this copy. keysMissing keeps every key
    // not found (the exit code is 1 for each). The open module's key comes from the answer (ModuleKey, when the add-on gives it),
    // else the keys that were found, else the module list. Returns the next step; rewrites note (the add-on's says "another
    // version" for every key).
    static string SortMissingKeys(Client client, JsonObject o, JsonNode? answer, string module, string? asked)
    {
        var missing = ((Prop(o, "keysMissing") as JsonArray) ?? []).Select(k => k?.GetValue<string>() ?? "").Where(k => k.Length > 0).ToList();
        var askedKeys = (asked ?? "").Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
        static string? PartOf(string key) => key.IndexOf('*') is var star and > 0 && star < key.Length - 1 ? key[..star] : null;
        var malformed = missing.Where(k => PartOf(k) is null).ToList();
        // The open module's key: the add-on's, else the one part every found key shares.
        var own = Text(answer, "ModuleKey") is { Length: > 0 } given ? given : null;
        if (own is null && askedKeys.Where(k => !missing.Contains(k)).Select(PartOf).OfType<string>().Distinct().ToArray() is [var shared]) own = shared;
        // The module list (by key) names the module a part belongs to; read only when a key has a part to look up.
        var rows = new List<(string Name, string Key)>();
        if (missing.Any(k => PartOf(k) is not null))
            try
            {
                foreach (var m in Page.Of(client.Call("check", "listModules", Args(("details", true)))).Items)
                    if (Text(m, "Name") is { Length: > 0 } n && Text(m, "Key") is { Length: > 0 } k) rows.Add((n, k));
            }
            catch (BridgeError e) when (!e.NotRunning) { }
        if (own is null && rows.FirstOrDefault(r => r.Name.Equals(module, StringComparison.OrdinalIgnoreCase)) is { Key.Length: > 0 } self) own = self.Key;
        var other = new List<(string Key, string? Owner)>();
        var absent = new List<string>();
        var unsure = new List<string>();
        foreach (var key in missing.Where(k => PartOf(k) is not null))
        {
            var part = PartOf(key)!;
            string? owner = rows.FirstOrDefault(r => SameModuleKey(part, r.Key)).Name;
            if (own is not null && SameModuleKey(part, own)) absent.Add(key);
            else if (owner is not null && !owner.Equals(module, StringComparison.OrdinalIgnoreCase)) other.Add((key, owner));
            else if (owner is not null || own is null) (owner is not null ? absent : unsure).Add(key);
            else other.Add((key, null));
        }
        if (malformed.Count > 0) o["keysMalformed"] = new JsonArray(malformed.Select(k => (JsonNode)JsonValue.Create(k)!).ToArray());
        if (other.Count > 0) o["keysOtherModule"] = new JsonArray(other.Select(x => (JsonNode)Row(("key", x.Key), ("module", x.Owner))).ToArray());
        static string Them(List<string> keys) => string.Join(", ", keys);
        static string Is(int n) => n == 1 ? "is" : "are";
        var notes = new List<string>();
        var steps = new List<string>();
        if (malformed.Count > 0)
        {
            notes.Add($"{Them(malformed)} {Is(malformed.Count)} not {(malformed.Count == 1 ? "an element key" : "element keys")}: an element key is <moduleKey>*<elementKey>, as oml apply and oml describe print it.");
            steps.Add($"Correct {Them(malformed)} (copy the key from oml apply's or oml describe's output).");
        }
        foreach (var group in other.GroupBy(x => x.Owner))
        {
            var list = group.Select(x => x.Key).ToList();
            notes.Add(group.Key is { } owner
                ? $"{Them(list)} {(list.Count == 1 ? "belongs" : "belong")} to {owner}, not {module}."
                : $"{Them(list)} {(list.Count == 1 ? "belongs" : "belong")} to another module: the part before '*' is not {module}'s key.");
            steps.Add(group.Key is { } o2 ? $"oml studio check {Quote(o2)} --keys {Quote(string.Join(",", list))}." : $"Check {Them(list)} on the module {(list.Count == 1 ? "it belongs" : "they belong")} to.");
        }
        if (absent.Count > 0)
        {
            notes.Add($"{Them(absent)} {Is(absent.Count)} {module}'s but not in the copy open in Service Studio: it is not the version {(absent.Count == 1 ? "it was" : "they were")} made in.");
            steps.Add($"Open the changed module file in Service Studio, then run oml studio check {Quote(module)} again.");
        }
        if (unsure.Count > 0)
        {
            notes.Add($"{Them(unsure)} {Is(unsure.Count)} not in the copy of {module} open in Service Studio: either that copy is another version than the one {(unsure.Count == 1 ? "it was" : "they were")} made in, or {(unsure.Count == 1 ? "the key is" : "the keys are")} another module's (the part before '*' is the module's key; {module}'s could not be read).");
            steps.Add($"If {(unsure.Count == 1 ? "the key is" : "the keys are")} {module}'s, open the changed module file in Service Studio and run oml studio check {Quote(module)} again; otherwise check the module {(unsure.Count == 1 ? "it belongs" : "they belong")} to.");
        }
        var askedCount = Math.Max(askedKeys.Length, missing.Count);
        o["note"] = (askedCount == 1 ? "The key asked for was not found. " : $"{missing.Count} of the {askedCount} keys asked for {(missing.Count == 1 ? "was" : "were")} not found. ") + string.Join(" ", notes);
        return string.Join(" ", steps);
    }

    // Whether the part of an element key before '*' is this module key: the same text, or the module list's key (a GUID) written as
    // the element keys write it (its 16 bytes in base64, '/' as '_', no padding; both byte orders are tried).
    static bool SameModuleKey(string part, string key)
    {
        static string Norm(string s) => s.Trim().TrimEnd('=').Replace('/', '_').Replace('-', '+');
        if (Norm(part) == Norm(key)) return true;
        if (!Guid.TryParse(key, out var guid)) return false;
        if (Guid.TryParse(part, out var other)) return other == guid;
        var bytes = guid.ToByteArray();
        var bigEndian = (byte[])bytes.Clone();
        Array.Reverse(bigEndian, 0, 4); Array.Reverse(bigEndian, 4, 2); Array.Reverse(bigEndian, 6, 2);
        return Norm(Convert.ToBase64String(bytes)) == Norm(part) || Norm(Convert.ToBase64String(bigEndian)) == Norm(part);
    }

    // deps <App>: the applications it depends on, as the server lists them (getApplicationDependencies, which has no limit:
    // --limit keeps the first N here and says how many more). The server leaves out system applications (Users, System
    // Components): the note says so, and the list stays as the server gives it.
    static (JsonObject, int) Deps(Client client, string app, int? limit)
    {
        JsonNode? result;
        try { result = client.Call("deps", "getApplicationDependencies", Args(("application", app)), next: "oml studio apps"); }
        catch (BridgeError e) when (IsNoSuchApp(e)) { throw UnknownAppFor(client, app, e, close => $"oml studio deps {Quote(close)}"); }
        var page = Page.Of(result);
        // The pull list in next names every dependency, also those --limit leaves out of dependsOn (the server gives them all).
        var everyName = page.Items.Select(x => Text(x, "Name")).Where(n => n.Length > 0).ToArray();
        if (limit is { } n) page.Items = page.Items.Take(n).ToArray();
        var name = AppName(client, app) ?? app;   // the environment's spelling
        var rows = page.Items.Select(x => (JsonNode)Row(("name", Text(x, "Name")), ("kind", Text(x, "ApplicationKind")), ("key", Text(x, "Key")))).ToArray();
        var o = page.Header(rows.Length);
        o["application"] = name;
        o["dependsOn"] = new JsonArray(rows);
        o["note"] = "The applications the server lists for it, as it gives them: it leaves out system applications (such as Users and System Components) "
            + "that its modules may reference, so the pull list in next misses those too. oml inspect <module.oml> lists every reference of a module; "
            + "oml studio pull --app <Name> pulls such an application by its name.";
        var pull = "oml studio pull --app " + Quote(string.Join(",", new[] { name }.Concat(everyName))) + " --out <folder>";
        o["next"] = page.More(limit, null, rows.Length < everyName.Length ? $"{pull} (the application and all {everyName.Length} dependencies, also those --limit left out above)" : pull);
        return (o, 0);
    }

    // The add-on's refusal of an application name the environment does not have ("No application named X"), as deps and api get it.
    static bool IsNoSuchApp(BridgeError e) => !e.NotRunning && e.MissingTool is null && e.Message.Contains("No application named", StringComparison.Ordinal);

    // That refusal with what modules --app adds: the closest names, or every application when none is close; next runs the same
    // verb on the closest name (an --filter of the misspelt name finds nothing). The add-on's message stays whole in front. When
    // the application list cannot be read, or has the name after all, the add-on's error stands with the list as the step.
    static BridgeError UnknownAppFor(Client client, string app, BridgeError e, Func<string, string> retry)
    {
        try
        {
            var (real, names) = FindApp(client, app);
            if (real is null)
            {
                var close = Closest(app, names);
                var message = e.Message.TrimEnd();
                message += (message.EndsWith('.') ? " " : ". ") + (close.Length > 0 ? $"Closest: {string.Join(", ", close)}." : $"Applications: {string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase))}.");
                return new BridgeError(message) { Next = close.Length > 0 ? retry(close[0]) : "oml studio apps" };
            }
        }
        catch (BridgeError other) when (!other.NotRunning) { }
        return new BridgeError(e.Message) { Next = "oml studio apps lists the applications' names." };
    }

    // The add-on's refusal of a module name the environment does not have ("No module named X."), as versions and consumers get
    // it, with the closest names from the module list; next runs the same verb on the closest name, else lists the modules (a
    // --filter of the misspelt name finds nothing). The add-on's message stays whole in front.
    static BridgeError UnknownModuleFor(Client client, string module, BridgeError e, Func<string, string> retry)
    {
        // Service Center's own module: the server's module list never has it (versions and consumers cannot find it), oml knows why.
        if (IsServiceCenterModule(module))
            return new BridgeError(e.Message.TrimEnd() + (e.Message.TrimEnd().EndsWith('.') ? " " : ". ") + ServiceCenterNote) { Next = "oml studio api \"Service Center\"" };
        string[] close = [];
        try
        {
            var page = Page.Of(client.Call("modules", "listModules", Args()));
            var names = NamesOf(page);
            if (!names.Contains(module, StringComparer.OrdinalIgnoreCase)) names = NamesOf(FetchedNow(client, "modules", "listModules", page));
            close = Closest(module, names).Where(n => !n.Equals(module, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        catch (BridgeError other) when (!other.NotRunning) { }
        var message = e.Message.TrimEnd();
        // The add-on's own "Close matches" (names that contain the word) gives way to the ranked list, so the message and next agree.
        if (close.Length > 0) message = CloseMatches().Replace(message, "").TrimEnd();
        if (close.Length > 0 && !message.Contains("Closest", StringComparison.Ordinal)) message += (message.EndsWith('.') ? " " : ". ") + $"Closest: {string.Join(", ", close)}.";
        return new BridgeError(message) { Next = close.Length > 0 ? retry(close[0]) : "oml studio modules lists every module's name (--filter <text> keeps the names that contain the text)." };
    }

    // The names close to a word, every one of them, closest first: a near spelling (at most a third of the word's letters
    // changed, at least 2), by edit distance; then a name that contains the word; then a name the word contains, each by how
    // many letters they differ in length. So a short name inside a misspelt one (OML in oml222thme) never comes before the near
    // spelling (Oml222Theme), and a next that runs the first name asks about the right one. Ties: the longer shared start,
    // then the name. A name equal to the word (in any case) is first; callers that look for another name leave it out.
    internal static string[] Closest(string word, IEnumerable<string> names)
    {
        var w = word.Trim().ToLowerInvariant();
        if (w.Length == 0) return [];
        var near = Math.Max(2, w.Length / 3);
        return names.Where(n => !string.IsNullOrWhiteSpace(n)).Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(n =>
            {
                var l = n.Trim().ToLowerInvariant();
                var d = EditDistance(w, l);
                var tier = d <= near ? 0 : l.Contains(w, StringComparison.Ordinal) ? 1 : w.Contains(l, StringComparison.Ordinal) ? 2 : 3;
                var shared = 0;
                while (shared < w.Length && shared < l.Length && w[shared] == l[shared]) shared++;
                return (Name: n, Tier: tier, Score: tier == 0 ? d : Math.Abs(l.Length - w.Length), Shared: shared);
            })
            .Where(x => x.Tier < 3)
            .OrderBy(x => x.Tier).ThenBy(x => x.Score).ThenByDescending(x => x.Shared).ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Select(x => x.Name).ToArray();
    }

    static int EditDistance(string a, string b)
    {
        var row = Enumerable.Range(0, b.Length + 1).ToArray();
        for (var i = 1; i <= a.Length; i++)
        {
            var previous = row[0];
            row[0] = i;
            for (var j = 1; j <= b.Length; j++)
            {
                var current = row[j];
                row[j] = Math.Min(Math.Min(row[j] + 1, row[j - 1] + 1), previous + (a[i - 1] == b[j - 1] ? 0 : 1));
                previous = current;
            }
        }
        return row[b.Length];
    }

    // The add-on's "Close matches: A, B." sentence (its own list of names that contain the word).
    static readonly System.Text.RegularExpressions.Regex CloseMatchesSentence = new(@"\s*Close matches: ([^.]*)\.", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    static System.Text.RegularExpressions.Regex CloseMatches() => CloseMatchesSentence;

    // The add-on's messages are written for its MCP clients and name its tools; a person or agent at oml's command line runs
    // oml commands. Each sentence that names a tool is said as the oml command that does the same (the add-on's own words for
    // MCP clients stay as they are), and the add-on's "Close matches" list is put in the closest-first order of Closest, so
    // the first name is the likeliest one, as in oml's own messages.
    static readonly (string Tool, string Oml)[] AddinWords =
    [
        ("Service Studio's listOpenModules gives the current ones.", "the module's name works instead (oml studio tabs lists the open modules by name)."),
        ("Service Studio's listOpenModules lists it", "oml studio tabs lists it"),
        (" listModules lists the modules there.", " oml studio modules lists the modules there."),
        (" listModules lists them.", " oml studio modules lists them."),
        ("check its application (listModules) and moveModule it there", "check its application (oml studio modules) and move it there in Service Studio"),
        ("Call closeModule on ", "Run oml studio close "),
        // An element no module exposes (the add-on words it for each caller, its MCP tools by name): oml's commands instead. oml
        // has no way to ask about a part, so that clause goes.
        ("searchPublicElements (oml studio search) finds names that are close.", "oml studio search finds names that are close."),
        ("searchPublicElements finds names that are close.", "oml studio search finds names that are close."),
        ("; getElementConsumers takes the entity as element and the record, attribute or action as part).", ")."),
        ("the server's module-level consumer list (getConsumers) has none", "the server's module-level consumer list (oml studio consumers <Module>) has none"),
        ("Call getElementConsumers with element (and part) to search again.", "Run the same oml studio command again to search again."),
        ("as getElementConsumers gives them for one element", "as oml studio consumers <Producer> --element <Name> gives them for one element"),
        ("as getConsumers gives them for one module", "as oml studio consumers <Module> gives them for one module"),
        // layout (an add-on before 2.4.0): its refusal of a --flows name and its sizeNote named its tools.
        ("as getFlowLayout's Path gives them (\"/Customer_CreateOrUpdate\")", "as each flow's path gives them"),
        ("the way layoutFlows places it", "the way a layout places it"),
    ];

    internal static string UserWords(string message)
    {
        foreach (var (tool, oml) in AddinWords) message = message.Replace(tool, oml, StringComparison.Ordinal);
        if (System.Text.RegularExpressions.Regex.Match(message, @"No module named (.+?)(?: on [^:]+)?[.:]") is { Success: true } named)
            message = CloseMatches().Replace(message, m =>
            {
                var listed = m.Groups[1].Value.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
                var ranked = Closest(named.Groups[1].Value, listed);
                return $" Close matches: {string.Join(", ", ranked.Concat(listed.Except(ranked, StringComparer.OrdinalIgnoreCase)))}.";
            });
        return message;
    }

    // The application's name as the environment spells it (names match in any case), and every application's name.
    static (string? Name, string[] All) FindApp(Client client, string app)
    {
        var page = Page.Of(client.Call("apps", "listApplications", Args()));
        var names = NamesOf(page);
        if (!names.Contains(app, StringComparer.OrdinalIgnoreCase)) names = NamesOf(FetchedNow(client, "apps", "listApplications", page));
        return (names.FirstOrDefault(n => n.Equals(app, StringComparison.OrdinalIgnoreCase)), names);
    }

    static string[] NamesOf(Page page) => page.Items.Select(x => Text(x, "Name")).Where(n => n.Length > 0).ToArray();

    // A whole list (limit MaxLimit) that oml studio answered from what it keeps (CacheAge above 0) may predate a module or
    // application created since: before a name is called missing, it is read again, fetched now. The same page when it
    // was fetched just now, or when this oml studio takes no refresh.
    static Page FetchedNow(Client client, string verb, string tool, Page kept) =>
        kept.CacheAge is > 0 && client.Takes(tool, "refresh") ? Page.Of(client.Call(verb, tool, Args(("refresh", true)))) : kept;

    // The same, or null when it cannot be read (an answer that only echoes the name).
    static string? AppName(Client client, string app)
    {
        try { return FindApp(client, app).Name; }
        catch (BridgeError e) when (!e.NotRunning) { return null; }
    }

    // api <App>: what the application exposes (the public elements of each module), who uses it (consumedBy), what it uses
    // (consumes) and its live address, as the server describes them (getApplicationApi). A part the server did not answer
    // is named under problems. notes says once what the elements lack (descriptions the environment has none of, kinds not
    // known). An older oml studio's Consumes (no ConsumedBy, no ConsumesSource) lists who uses the application, not what it
    // uses: it is left out with a Consumes problem, never shown as consumes.
    static (JsonObject, int) Api(Client client, string app)
    {
        JsonNode? result;
        try { result = client.Call("api", "getApplicationApi", Args(("application", app)), next: "oml studio apps"); }
        catch (BridgeError e) when (IsNoSuchApp(e)) { throw UnknownAppFor(client, app, e, close => $"oml studio api {Quote(close)}"); }
        var r = Page.ResultOf(result);
        static JsonArray Elements(JsonNode? elements) => new(((elements as JsonArray) ?? []).Select(e => (JsonNode)Row(
            ("name", Text(e, "Name")), ("kind", Text(e, "Kind")), ("description", Text(e, "Description")))).ToArray());
        // consumingModules: how many of the server's rows (one per consuming module) were merged into this one; shownAs: the
        // name the platform shows for it ((System) for ServiceCenter).
        static JsonArray Modules(JsonNode? api) => new(((Prop(api, "Modules") as JsonArray) ?? []).Select(m => (JsonNode)Row(
            ("module", Text(m, "Module")), ("key", Text(m, "Key")), ("kind", Text(m, "Kind")), ("shownAs", Text(m, "ShownAs")),
            ("consumingModules", Int(Prop(m, "ConsumingModules"))), ("elements", Elements(Prop(m, "PublicElements"))))).ToArray());
        static JsonNode? True(JsonNode? api, string field) => Prop(api, field) is JsonValue v && v.TryGetValue<bool>(out var b) && b ? true : null;
        // A row only the dependency graph (fromDependencies) or Studio's module consumers (fromModuleConsumers, for a system
        // application) name has no modules: elementDetail says why, and an empty list would read as "uses nothing". listed:
        // false marks a consumer the environment's application list lacks.
        static JsonNode? ModulesOf(JsonNode? api) => Prop(api, "Modules") is null && (True(api, "FromDependencies") ?? True(api, "FromModuleConsumers")) is not null ? null : Modules(api);
        static JsonNode? Unlisted(JsonNode? api) => Prop(api, "Listed") is JsonValue v && v.TryGetValue<bool>(out var b) && !b ? false : null;
        static JsonNode Contract(JsonNode? api) => Row(("application", Text(api, "Name")), ("kind", Text(api, "ApplicationKind")), ("apiHash", Text(api, "APIHash")),
            ("hasLocalChanges", True(api, "HasLocalChanges")), ("modules", Modules(api)));
        // consumedBy: each application that uses this one (its name, kind and API hash), with this application's modules and the elements it uses.
        static JsonNode User(JsonNode? api) => Row(("consumer", Text(api, "Consumer") is { Length: > 0 } c ? c : Text(api, "Name")), ("kind", Text(api, "ApplicationKind")),
            ("apiHash", Text(api, "APIHash")), ("inApplication", True(api, "InApplication")), ("listed", Unlisted(api)),
            ("fromDependencies", True(api, "FromDependencies")), ("fromModuleConsumers", True(api, "FromModuleConsumers")), ("elementDetail", Text(api, "ElementDetail")), ("modules", ModulesOf(api)));
        // consumes: each application this one uses, with its modules and the elements of them this one uses.
        static JsonNode Used(JsonNode? api) => Row(("producer", Text(api, "Producer") is { Length: > 0 } p ? p : Text(api, "Name")), ("kind", Text(api, "ApplicationKind")),
            ("fromDependencies", True(api, "FromDependencies")), ("elementDetail", Text(api, "ElementDetail")), ("modules", ModulesOf(api)));
        var details = Prop(r, "Details");
        var name = Text(r, "Application") is { Length: > 0 } real ? real : app;   // the environment's spelling
        var o = new JsonObject { ["environment"] = Page.HostOf(result), ["application"] = name };
        var problems = new JsonArray(((Prop(r, "Problems") as JsonArray) ?? []).Select(p => (JsonNode)Row(("part", Text(p, "Part")), ("reason", Text(p, "Reason")))).ToArray());
        // The live address as oml studio builds it (Service Studio's Open in Browser: the application's prefix, else its
        // front-office module), with where it came from; else the note why there is none; else oml studio's Url problem.
        var url = Text(r, "Url") is { Length: > 0 } u ? u : Text(details, "ApplicationUrl") is { Length: > 0 } du ? du : null;
        if (url is not null)
        {
            o["url"] = url;
            o["urlSource"] = Text(r, "UrlSource") is { Length: > 0 } source ? source : Text(r, "Url").Length > 0 ? null : "the details' ApplicationUrl";
        }
        else if (Text(r, "UrlNote") is { Length: > 0 } note) o["urlNote"] = note;
        else if (!problems.Any(p => Text(p, "part").Equals("Url", StringComparison.OrdinalIgnoreCase)))
            problems.Add(Row(("part", "Url"), ("reason", "The answer gives no address and no reason why: this oml studio is older than this oml (oml studio start runs the one this oml ships).")));
        if (details is not null)
            o["details"] = Row(("kind", Text(details, "ApplicationKind")), ("description", Text(details, "Description")), ("revision", Int(Prop(details, "Revision"))),
                ("isolated", True(details, "IsIsolated")),
                ("url", Text(details, "ApplicationUrl")), ("frontOfficeModule", Text(details, "FrontOfficeESpaceName")), ("backOfficeModule", Text(details, "BackOfficeESpaceName")),
                ("modules", new JsonArray(((Prop(details, "Modules") as JsonArray) ?? []).Select(x => (JsonNode)ModuleRow(x)).ToArray())));
        // A part that was not answered is left out (it is under problems): an empty list would read as "none".
        if (Prop(r, "Exposes") is JsonObject exposes) o["exposes"] = Contract(exposes);
        if (Prop(r, "ConsumedBy") is JsonArray users)
        {
            o["consumedBy"] = new JsonArray(users.Select(User).ToArray());
            if (Text(r, "ConsumedBySource") is { Length: > 0 } from) o["consumedBySource"] = from;
        }
        if (Prop(r, "Consumes") is JsonArray consumed && Prop(r, "ConsumedBy") is null && Text(r, "ConsumesSource").Length == 0)
            problems.Add(Row(("part", "Consumes"), ("reason", "oml studio is older than this oml: restart Service Studio with oml studio start. Its Consumes lists the applications "
                + $"that use {name}, not the ones it uses, so it is left out here.")));
        else if (Prop(r, "Consumes") is JsonArray used)
        {
            o["consumes"] = new JsonArray(used.Select(Used).ToArray());
            if (Text(r, "ConsumesSource") is { Length: > 0 } how) o["consumesSource"] = how;
        }
        var notes = ((Prop(r, "Notes") as JsonArray) ?? []).Select(n => n is JsonValue v && v.TryGetValue<string>(out var t) ? t : "").Where(t => t.Length > 0).ToArray();
        if (notes.Length > 0) o["notes"] = new JsonArray(notes.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray());
        if (problems.Count > 0) o["problems"] = problems;
        o["next"] = problems.Count > 0 ? ApiProblemsNext(o, problems) : $"oml studio deps {Quote(name)}; oml studio consumers <Module> --element <Name>; oml studio changes --app {Quote(name)}";
        return (o, problems.Count > 0 ? 1 : 0);
    }

    // What api's problems mean for the answer: a part not answered is left out (never an empty list); a part present under a
    // problem (consumedBy whose graph asks failed, say) may lack what the reason names; names and descriptions say so too.
    internal static string ApiProblemsNext(JsonObject answer, JsonArray problems)
    {
        string[] shown = ["url", "details", "exposes", "consumedBy", "consumes"];
        var parts = problems.Select(p => Text(p, "part")).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        static string Key(string part) => char.ToLowerInvariant(part[0]) + part[1..];
        var leftOut = parts.Where(p => shown.Contains(Key(p)) && answer[Key(p)] is null).Select(Key).ToList();
        var partial = parts.Where(p => shown.Contains(Key(p)) && answer[Key(p)] is not null).Select(Key).ToList();
        var other = parts.Where(p => !shown.Contains(Key(p))).ToList();
        var said = new List<string>();
        if (leftOut.Count > 0) said.Add($"{string.Join(", ", leftOut)} {(leftOut.Count == 1 ? "was" : "were")} not answered and {(leftOut.Count == 1 ? "is" : "are")} left out of this answer (never an empty list)");
        if (partial.Count > 0) said.Add($"{string.Join(", ", partial)} {(partial.Count == 1 ? "is" : "are")} here but may lack what the reason names");
        if (other.Count > 0) said.Add($"{string.Join(", ", other)}: the reason says which names or descriptions are missing");
        return $"Under problems: {string.Join("; ", said)}. Each reason says why and how to ask again; every part no problem names is complete.";
    }

    // changes [--since <date>] [--app <Name>] [--limit N]: what was published since the date (default: the last 7 days), newest
    // first, as the server lists commits; --app keeps one application's modules. --limit keeps the newest N and says so.
    // appChecked: the caller checked app already (watch, on the module list it just fetched), so the kept application list,
    // which can predate an application created since, does not check it again.
    // The server's commits (ListCommits) carry no application: each row's application comes from the module list (by module
    // key, else name), the one the caller just fetched (moduleList, watch) or listModules (what oml studio keeps). A row that
    // has an application of its own keeps it. A row whose module the list does not have (deleted since, or past a list cut
    // short) has no application: --app cannot place it, and the answer says how many there are, never "in other applications".
    // A module list that could not be read (listModules here; oml studio's own ApplicationsNote, or an older one's Applications
    // problem, only says why it left rows without an application, which are placed here) leaves rows without an application:
    // without --app that is applicationNote (the changes are whole, exit 0); with --app it is an Applications problem (exit 1),
    // since --app may leave some of the application's changes out.
    static (JsonObject, int) Changes(Client client, string? since, string? app, int? limit, bool appChecked = false, JsonNode[]? moduleList = null, bool moduleListWhole = true)
    {
        var date = since is null ? DateTime.Now.Date.AddDays(-7) : ParseSince(since);
        var text = date.ToString("s", System.Globalization.CultureInfo.InvariantCulture);
        // --app: an application the environment does not have is an error (exit 2, as modules --app), not an empty window.
        string? appName = appChecked ? app : null;
        if (app is not null && !appChecked)
        {
            var (real, names) = FindApp(client, app);
            appName = real ?? throw UnknownApp(names, app, c => $"oml studio changes --app {Quote(c)}" + (since is not null ? $" --since {Quote(since)}" : "") + (limit is not null ? $" --limit {limit}" : ""));
        }
        var result = client.Call("changes", "listChanges", Args(("since", text)), next: "oml studio modules");
        var r = Page.ResultOf(result);
        var every = Page.Of(Prop(r, "Changes")).Items.OfType<JsonNode>().ToArray();
        var ops = (Prop(r, "DeveloperOperations") as JsonArray)?.OfType<JsonNode>().ToArray() ?? [];
        // The add-on's word that its module list could not be read (ApplicationsNote; an older one's Applications problem) is
        // not passed on: each row it left without an application is placed here, from the caller's module list or listModules,
        // and what that read could not place is said below.
        var problems = new JsonArray(((Prop(r, "Problems") as JsonArray) ?? []).OfType<JsonNode>().Where(p => !Text(p, "Part").Equals("Applications", StringComparison.OrdinalIgnoreCase))
            .Select(p => (JsonNode)Row(("part", Text(p, "Part")), ("reason", Text(p, "Reason")))).ToArray());
        // The application of each module the rows name, when a row has none of its own (or --app filters the operations).
        var asked = every.Where(x => Text(x, "ApplicationName").Length == 0).Select(x => (Key: Text(x, "Key"), Name: Text(x, "Name"))).ToList();
        if (appName is not null) asked.AddRange(ops.Where(x => Text(x, "ApplicationName").Length == 0).Select(x => (Key: "", Name: Text(x, "ESpaceName"))));
        var places = ModuleApplications(client, asked.ToArray(), moduleList, moduleListWhole, out var listProblem);
        string ApplicationOf(JsonNode x, string keyField, string nameField) =>
            Text(x, "ApplicationName") is { Length: > 0 } own ? own
            : places.GetValueOrDefault("key:" + Text(x, keyField)) ?? places.GetValueOrDefault("name:" + Text(x, nameField)) ?? "";
        var applications = every.ToDictionary<JsonNode, JsonNode, string>(x => x, x => ApplicationOf(x, "Key", "Name"), ReferenceEqualityComparer.Instance);
        var all = every.Where(x => appName is null || applications[x].Equals(appName, StringComparison.OrdinalIgnoreCase)).ToArray();
        var unplaced = every.Where(x => applications[x].Length == 0).ToArray();
        var elsewhere = every.Length - all.Length - (appName is null ? 0 : unplaced.Length);
        var shown = limit is { } n ? all.Take(n).ToArray() : all;
        var rows = shown.Select(x => (JsonNode)Row(("module", Text(x, "Name")), ("application", applications[x]), ("version", Int(Prop(x, "Version"))),
            ("by", Text(x, "UploaderUsername")), ("byName", Text(x, "UploaderName")), ("at", Text(x, "UploadDate")), ("comment", Text(x, "CommitMessage")))).ToArray();
        var o = new JsonObject { ["environment"] = Page.HostOf(result), ["since"] = text };
        if (appName is not null) o["application"] = appName;
        o["source"] = Text(r, "Source");
        o["total"] = all.Length;
        o["returned"] = rows.Length;
        if (rows.Length < all.Length) o["note"] = $"The newest {rows.Length} of {all.Length}: raise --limit, or leave it out for all.";
        // Rows whose application is not known: listed (without --app) or left out (with it), named either way.
        var unplacedNames = unplaced.Select(x => Text(x, "Name")).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
        // The module list could not be read: a note without --app (the changes are whole), a problem with it (below).
        var changesCount = $"{unplaced.Length} change{(unplaced.Length == 1 ? "" : "s")}";
        var unreadList = listProblem is null ? null : $"{listProblem} so the application of {changesCount} is not known (the changes themselves are whole).";
        if (unplaced.Length > 0 && unreadList is not null && appName is null)
            o["applicationNote"] = unreadList;
        else if (unplaced.Length > 0 && unreadList is null)
            o["applicationNote"] = $"{unplaced.Length} change{(unplaced.Length == 1 ? " has" : "s have")} no application: {(unplacedNames.Length == 0 ? "the rows name no module" : $"the environment's module list has no module {string.Join(", ", unplacedNames)}")} "
                + (moduleListWhole ? "(deleted or renamed since)" : "(deleted or renamed since, or past the module list, which was cut short)")
                + (appName is null ? "." : $", so --app {Quote(appName)} cannot say whether {(unplaced.Length == 1 ? "it was" : "they were")} in it; {(unplaced.Length == 1 ? "it is" : "they are")} left out (oml studio changes without --app lists {(unplaced.Length == 1 ? "it" : "them")}).");
        o["changes"] = new JsonArray(rows);
        // The operations of the application's modules only, with --app (the operation's own ApplicationName, else ESpaceName against the module list).
        var shownOps = appName is null ? ops : ops.Where(x => (Text(x, "ApplicationName") is { Length: > 0 } own ? own : places.GetValueOrDefault("name:" + Text(x, "ESpaceName")) ?? "").Equals(appName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (shownOps.Length > 0)
            o["operations"] = new JsonArray(shownOps.Select(x => (JsonNode)Row(("developer", Text(x, "DeveloperUsername")), ("module", Text(x, "ESpaceName")))).ToArray());
        // The module list could not be read and --app filters by application: a part not answered (exit 1). Without --app it is applicationNote above.
        if (unreadList is not null && unplaced.Length > 0 && appName is not null)
            problems.Add(Row(("part", "Applications"), ("reason", $"{unreadList.TrimEnd()} --app {Quote(appName)} leaves out the {changesCount} without an application, and some of them may be its.")));
        if (problems.Count > 0) o["problems"] = problems;
        var counts = new List<string>();
        if (elsewhere > 0) counts.Add($"{elsewhere} change{(elsewhere == 1 ? "" : "s")} in other applications");
        if (unplaced.Length > 0) counts.Add($"{unplaced.Length} whose application is not known");
        var then = all.Length > 0 ? "oml studio versions <Module>; oml studio pull <Module> --out <file.oml>; oml watch (download what changed, then check and review it)"
            : appName is null ? "Nothing was published since then: try an earlier --since."
            : $"Nothing in application '{appName}' was published since then" + (counts.Count > 0 ? $" ({string.Join("; ", counts)})" : "") + ": try an earlier --since"
                + (unplaced.Length > 0 ? ", or oml studio changes without --app to see the changes whose application is not known." : ".");
        // As api: a part under problems was not answered (exit 1), and next says so first.
        o["next"] = problems.Count > 0 ? $"A part under problems was not answered: the reason says why, and source says where the list of changes comes from. Then: {then}" : then;
        return (o, problems.Count > 0 ? 1 : 0);
    }

    // The application of each module asked about, by "key:<key>" and "name:<name>" (names in any case): from moduleList when the
    // caller has one, else listModules (what oml studio keeps; fetched now when a name is missing from a kept list). Problem: why
    // the list could not be read (null when it was, or nothing was asked).
    static Dictionary<string, string> ModuleApplications(Client client, (string Key, string Name)[] wanted, JsonNode[]? moduleList, bool moduleListWhole, out string? problem)
    {
        problem = null;
        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (wanted.Length == 0) return map;
        void Add(IEnumerable<JsonNode?> list)
        {
            foreach (var m in list)
            {
                if (Text(m, "ApplicationName") is not { Length: > 0 } appName) continue;
                if (Text(m, "Key") is { Length: > 0 } key) map.TryAdd("key:" + key, appName);
                if (Text(m, "Name") is { Length: > 0 } name) map.TryAdd("name:" + name, appName);
            }
        }
        bool Placed() => wanted.All(w => w.Key.Length > 0 && map.ContainsKey("key:" + w.Key) || w.Name.Length > 0 && map.ContainsKey("name:" + w.Name) || w.Key.Length == 0 && w.Name.Length == 0);
        if (moduleList is not null)
        {
            Add(moduleList);
            if (Placed() || moduleListWhole) return map;
        }
        try
        {
            var page = Page.Of(client.Call("changes", "listModules", Args()));
            Add(page.Items);
            if (!Placed()) Add(FetchedNow(client, "changes", "listModules", page).Items);
        }
        catch (BridgeError e) when (!e.NotRunning) { if (moduleList is null) problem = $"The module list, which gives each change's application, could not be read ({e.Message}),"; }
        return map;
    }

    internal static DateTime ParseSince(string since) =>
        DateTime.TryParse(since, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AssumeLocal, out var d) ? d
            : throw new BridgeError("--since takes a date such as 2026-12-01 or 2026-12-01T08:00.");

    // pull <Module> --out <file.oml>: one version (default published) into a new file; an existing file is refused.
    static (JsonObject, int) PullOne(Client client, string module, string? version, string outArg)
    {
        var outFile = Path.GetFullPath(outArg);
        if (!outFile.EndsWith(".oml", StringComparison.OrdinalIgnoreCase)) throw new BridgeError("--out must be an .oml file (pull --app or --all takes a folder).");
        if (File.Exists(outFile) || Directory.Exists(outFile)) throw new BridgeError($"Output already exists: {outFile}. Use another --out path, or delete that file first.");
        var wanted = VersionArg(version, allowNumber: true);
        var folder = Path.GetDirectoryName(outFile)!;
        var staging = Path.Combine(folder, ".oml-studio-download-" + Guid.NewGuid().ToString("N")[..8]);
        try
        {
            CreateFolder(folder);
            CreateFolder(staging);
            TerminalProgress.Message($"Downloading {module}...");
            var got = Download(client, module, wanted, staging);
            File.Move(got.Path, outFile);
            var o = new JsonObject
            {
                ["module"] = got.Module ?? module,
                ["version"] = got.Version,
                ["published"] = got.Published,
                ["uploadedBy"] = got.UploadedBy,
                ["file"] = outFile,
                ["bytes"] = new FileInfo(outFile).Length,
                ["sha256"] = got.Sha256,
                ["next"] = $"oml inspect --header \"{outFile}\"",
                ["publish"] = PublishNote(got.Module ?? module),
            };
            // A module of an OutSystems application: pulled because it was named, for reading only (PlatformApps).
            if (PlatformApps.ModuleApplication(null, got.Module ?? module) is { } app)
            {
                o["application"] = app;
                o["protected"] = true;
                o["note"] = PlatformApps.Refusal(got.Module ?? module, app);
            }
            return (o, 0);
        }
        finally { TryDeleteFolder(staging); }
    }

    // pull --app A[,B] | --all --out <folder>: every module into <folder>/<App>/<Module>.oml, the manifest and the
    // applications file. A module whose version and file did not change is not downloaded again; a module that moved to
    // another application moves to that folder; a file oml did not write (or that changed since) is never overwritten.
    // What PullMany is about to put in place, told to beforeReplace before the file is moved there: OldRel and OldFull name
    // the file it replaces (the module's last version, pulled by oml), null when there is none.
    sealed record Replacing(string Name, string App, int? Version, string Rel, string? OldRel, string? OldFull);

    static (JsonObject, int) PullMany(Client client, string[]? apps, string version, string outArg, Action<Replacing>? beforeReplace = null, List<string>? unchangedNames = null, string[]? prefixes = null)
    {
        var folder = Path.GetFullPath(outArg);
        if (File.Exists(folder) || folder.EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
            throw new BridgeError("With --app or --all, --out is a folder: each module goes to <folder>/<App>/<Module>.oml.");
        var wanted = VersionArg(version, allowNumber: false);
        if (apps is { Length: 0 }) throw new BridgeError("--app needs at least one application name. " + Usage);
        var listing = client.Call("pull", "listModules", Args(("details", true)));
        var page = Page.Of(listing);
        var all = page.Items.OfType<JsonNode>().ToArray();
        var warnings = new JsonArray();
        if (page.Total is { } total && total > all.Length) warnings.Add($"The environment has {total} modules; oml studio returned {all.Length}, so the rest were not pulled.");
        JsonNode[] selected;
        var appRows = AppRows(client);
        var prefixSkipped = 0;   // applications project.prefix left out of --all (platform applications not counted: --all leaves them out anyway)
        if (apps is null && prefixes is not null)
        {
            selected = all.Where(m => HasPrefix(AppOf(m), prefixes)).ToArray();
            var others = all.Where(m => !HasPrefix(AppOf(m), prefixes) && ProtectedApp(m, appRows) is null).Select(AppOf).Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            prefixSkipped = others.Length;
            if (!selected.Any(m => ProtectedApp(m, appRows) is null))
            {
                var shown = string.Join(", ", others.Take(5)) + (others.Length > 5 ? $" and {others.Length - 5} more" : "");
                var fix = $"oml config set project.prefix <prefix> (the current one is {string.Join(",", prefixes)}), or oml studio pull --all --no-prefix --out {Quote(outArg)} to pull every application";
                return (new JsonObject
                {
                    ["error"] = $"No application starts with the project prefix {string.Join(",", prefixes)}. Applications: {(shown.Length > 0 ? shown : "none")}. Fix: {fix}.",
                    ["next"] = $"oml config set project.prefix <prefix>; or oml studio pull --all --no-prefix --out {Quote(outArg)}",
                }, 1);
            }
        }
        else if (apps is null) selected = all;
        else
        {
            var names = all.Select(AppOf).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            // A list cut short (the warning above says so) may leave out an application's modules: the application list decides.
            var cut = page.Total > all.Length;
            foreach (var app in apps)
                if (!names.Contains(app, StringComparer.OrdinalIgnoreCase) && !(cut && FindApp(client, app).Name is not null))
                    throw UnknownApp(names, app, c => $"oml studio pull --app {AppListWith(apps, app, c)}{(version != "published" ? $" --version {Quote(version)}" : "")} --out {Quote(outArg)}");
            selected = all.Where(m => apps.Contains(AppOf(m), StringComparer.OrdinalIgnoreCase)).ToArray();
        }
        // OutSystems applications (PlatformApps): --all leaves them out; --app names them, so they are pulled (read only)
        // and marked protected in the manifest and the applications file.
        var protectedApp = selected.ToDictionary(m => m, m => ProtectedApp(m, appRows));
        var protectedSkips = new JsonArray();
        if (apps is null)
            foreach (var group in selected.Where(m => protectedApp[m] is not null).GroupBy(AppOf, StringComparer.OrdinalIgnoreCase).OrderBy(g => g.Key, StringComparer.OrdinalIgnoreCase))
                protectedSkips.Add(Row(("application", group.Key), ("modules", group.Count()),
                    ("reason", $"An OutSystems application: oml never changes it, and pull --all leaves it out. To read it, name it: oml studio pull --app {Quote(group.Key)} --out <folder>.")));
        var mine = selected.Where(m => apps is not null || protectedApp[m] is null)
            .OrderBy(AppOf, StringComparer.OrdinalIgnoreCase).ThenBy(m => Text(m, "Name"), StringComparer.OrdinalIgnoreCase).ToArray();
        CreateFolder(folder);
        var manifest = Manifest.Read(folder);
        var host = Page.HostOf(listing) ?? "";
        if (manifest.Host is { Length: > 0 } old && host.Length > 0 && !old.Equals(host, StringComparison.OrdinalIgnoreCase) && manifest.Modules.Count > 0)
            throw new BridgeError($"{folder} holds modules pulled from {old}; Service Studio is signed in to {host}. Use another --out folder.");
        manifest.Host = host;
        var staging = Path.Combine(folder, ".oml-studio-download");
        var (downloaded, moved, skipped, failed) = (new JsonArray(), new JsonArray(), new JsonArray(), new JsonArray());
        var adopted = new JsonArray();   // files in the way with the bytes oml would have pulled: recorded in the manifest, nothing replaced
        var nothingToPull = new JsonArray();   // what oml studio says has no OML (an extension, no published version): no problem
        var unchanged = 0;
        try
        {
            // 1. What each module needs: nothing (same latest upload, the file as pulled), skipped (a file oml did not
            //    write is in the way), or a download.
            var needs = new List<Wanted>();
            foreach (var m in mine)
            {
                var (name, key, app, latest) = (Text(m, "Name"), Text(m, "Key"), AppOf(m), Int(Prop(m, "Version")));
                if (key.Length == 0) key = "name:" + name;   // an answer without details: the name stands in for the key
                var rel = manifest.FolderOf(app) + "/" + Safe(name) + ".oml";
                var target = Path.Combine(folder, rel);
                var entry = manifest.Modules.GetValueOrDefault(key);
                var oldRel = entry?["file"]?.GetValue<string>();
                var ours = oldRel is not null && IsPulledFile(Path.Combine(folder, oldRel), entry!);
                var isProtected = protectedApp[m] is not null;
                if (entry is not null) { if (isProtected) entry["protected"] = true; else entry.Remove("protected"); }
                // Same mode, same latest upload as last time, and the file is still the one pulled: nothing to download.
                if (ours && entry!["mode"]?.GetValue<string>() == wanted && latest is not null && Int(entry["latestSeen"]) == latest)
                {
                    if (MoveIfNeeded(folder, oldRel!, rel, name, app, moved, skipped)) { entry["file"] = rel; entry["application"] = app; }
                    unchanged++;
                    unchangedNames?.Add(name);
                    continue;
                }
                if ((File.Exists(target) || Directory.Exists(target)) && !(ours && SamePath(oldRel!, rel)))
                {
                    // A file oml may have moved into place in an earlier run that stopped before the manifest recorded it: it is
                    // downloaded to staging, and adopted if the bytes are the same (step 3); else skipped there, as here.
                    if (File.Exists(target) && !ours)
                    {
                        needs.Add(new Wanted(name, key, app, latest, rel, target, entry, oldRel, ours, isProtected, Adopt: true));
                        continue;
                    }
                    skipped.Add(Row(("name", name), ("file", rel), ("reason", "The file exists and oml did not pull it (or it changed since). Delete it, or use another --out folder.")));
                    continue;
                }
                needs.Add(new Wanted(name, key, app, latest, rel, target, entry, oldRel, ours, isProtected));
            }

            // 2. The downloads: one downloadModules call (several at once inside Service Studio), or one call per module
            //    from an oml studio without it.
            var got = new Dictionary<Wanted, (Downloaded? File, string? Failed, string? Nothing)>();
            if (needs.Count > 0)
            {
                CreateFolder(staging);
                if (client.Takes("downloadModules", "modules")) got = DownloadMany(client, needs, wanted, staging);
                else
                {
                    var step = 0;
                    foreach (var w in needs)
                    {
                        TerminalProgress.Message($"  {++step}/{needs.Count}: {w.App}/{w.Name}");
                        try { got[w] = (Download(client, w.Name, wanted, staging), null, null); }
                        catch (BridgeError e) when (e.MissingTool is null && !e.NotRunning) { got[w] = (null, e.Message, null); }
                    }
                }
            }

            // 3. Each file into place: unchanged (same version and bytes), moved, or the new version. The manifest is written at
            //    most every 2 seconds here and once after the loop (94 full rewrites in a few seconds made the replace collide
            //    with antivirus and file watchers); a write that fails here is kept for the final write, never aborts the pull.
            //    A crash loses at most 2 seconds of records; the files are adopted by the next pull (same bytes).
            var sinceWrite = System.Diagnostics.Stopwatch.StartNew();
            foreach (var w in needs)
            {
                var (file, why, nothing) = got.GetValueOrDefault(w);
                try
                {
                    if (nothing is not null) { nothingToPull.Add(Row(("name", w.Name), ("application", w.App), ("reason", nothing))); continue; }
                    if (file is null) { failed.Add(Row(("name", w.Name), ("reason", why ?? "oml studio did not download it (no answer for this module)."))); continue; }
                    var entry = w.Entry;
                    if (w.Adopt)
                    {
                        // A file is in the way and the manifest does not have it. The same bytes as the download: it is the file an
                        // earlier pull put there, so it is recorded. Other bytes: it may be the user's edit, it is never replaced.
                        if (Sha256(w.Target) == file.Sha256)
                        {
                            File.Delete(file.Path);
                            manifest.Modules[w.Key] = NewEntry(w, file, wanted);
                            adopted.Add(Row(("name", w.Name), ("application", w.App), ("file", w.Rel)));
                            unchanged++;
                            unchangedNames?.Add(w.Name);
                        }
                        else skipped.Add(Row(("name", w.Name), ("file", w.Rel), ("reason", "The file exists and oml did not pull it (or it changed since). Delete it, or use another --out folder.")));
                        continue;
                    }
                    if (w.Ours && Int(entry!["version"]) == file.Version && entry["sha256"]?.GetValue<string>() == file.Sha256)
                    {
                        File.Delete(file.Path);
                        if (MoveIfNeeded(folder, w.OldRel!, w.Rel, w.Name, w.App, moved, skipped)) { entry["file"] = w.Rel; entry["application"] = w.App; }
                        entry["latestSeen"] = w.Latest;
                        if (file.VersionId is { } vid) entry["versionId"] = vid;
                        unchanged++;
                        unchangedNames?.Add(w.Name);
                        continue;
                    }
                    // The metadata fast path trusted the stored hash to decide "nothing to download"; replacing or deleting the file is
                    // where a wrong guess would cost the user's edit (same size, time put back), so the file is read here, once.
                    if (w.Ours && w.OldRel is not null && File.Exists(Path.Combine(folder, w.OldRel)) && Sha256(Path.Combine(folder, w.OldRel)) != entry!["sha256"]?.GetValue<string>())
                    {
                        skipped.Add(Row(("name", w.Name), ("file", w.OldRel), ("reason", "The file exists and oml did not pull it (or it changed since). Delete it, or use another --out folder.")));
                        continue;
                    }
                    CreateFolder(Path.GetDirectoryName(w.Target)!);
                    // oml watch keeps the file this one replaces (the module's last version), to review the change against, and
                    // records the module as pending before anything is replaced.
                    var replaces = w.Ours && w.OldRel is not null && File.Exists(Path.Combine(folder, w.OldRel));
                    beforeReplace?.Invoke(new Replacing(w.Name, w.App, file.Version, w.Rel, replaces ? w.OldRel : null, replaces ? Path.Combine(folder, w.OldRel!) : null));
                    File.Move(file.Path, w.Target, overwrite: w.Ours && SamePath(w.OldRel!, w.Rel));
                    if (w.Ours && !SamePath(w.OldRel!, w.Rel))
                    {
                        File.Delete(Path.Combine(folder, w.OldRel!));
                        DeleteIfEmpty(Path.GetDirectoryName(Path.Combine(folder, w.OldRel!))!, folder);
                        moved.Add(Row(("name", w.Name), ("from", w.OldRel), ("to", w.Rel), ("application", w.App)));
                    }
                    manifest.Modules[w.Key] = NewEntry(w, file, wanted);
                    downloaded.Add(Row(("name", w.Name), ("application", w.App), ("version", file.Version), ("file", w.Rel)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed.Add(Row(("name", w.Name), ("reason", $"Could not put the file in place: {e.Message}"))); }
                finally
                {
                    if (sinceWrite.ElapsedMilliseconds >= 2000)
                    {
                        try { manifest.Write(folder); }
                        catch (BridgeError) { }   // the final write tries again and reports
                        sinceWrite.Restart();
                    }
                }
            }
        }
        finally { TryDeleteFolder(staging); }
        string? manifestProblem = null;
        try
        {
            manifest.Write(folder);
            // The file an older oml left behind a failed write (the exact old name only).
            try { File.Delete(Path.Combine(folder, ManifestName + ".tmp")); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
        }
        catch (BridgeError e) { manifestProblem = e.Message; }
        WriteApplications(folder, manifest);   // derived from the manifest; a failure here still stops the command (oml watch relies on it)
        // Listed: also the protected modules --all left out, so a file an earlier --app pulled is not "notListed".
        var listed = new HashSet<string>(selected.Select(m => Text(m, "Key") is { Length: > 0 } k ? k : "name:" + Text(m, "Name")));
        // A prefix pull is like an --app list of the matching applications: modules of other applications are not "notListed".
        var gone = manifest.Modules.Where(p => !listed.Contains(p.Key) && (apps is null ? prefixes is null || HasPrefix(p.Value?["application"]?.GetValue<string>() ?? "", prefixes) : apps.Contains(p.Value?["application"]?.GetValue<string>() ?? "", StringComparer.OrdinalIgnoreCase)))
            .Select(p => (JsonNode)(p.Value?["file"]?.GetValue<string>() ?? p.Key)).ToArray();
        var o = new JsonObject
        {
            ["environment"] = host,
            ["folder"] = folder,
            ["version"] = wanted,
            ["modules"] = mine.Length,
            ["applications"] = new JsonArray(mine.GroupBy(AppOf, StringComparer.OrdinalIgnoreCase).Select(g => (JsonNode)Row(("name", g.Key), ("folder", manifest.FolderOf(g.Key)),
                ("protected", g.Any(m => protectedApp[m] is not null) ? true : null))).ToArray()),
            ["downloaded"] = downloaded.Count,
            ["unchanged"] = unchanged,
        };
        if (apps is null && prefixes is not null)
        {
            o["prefix"] = string.Join(",", prefixes);
            if (prefixSkipped > 0)
            {
                o["applicationsSkippedByPrefix"] = prefixSkipped;
                o["note"] = $"project.prefix is {string.Join(",", prefixes)}: {prefixSkipped} application{(prefixSkipped == 1 ? "" : "s")} that do{(prefixSkipped == 1 ? "es" : "")} not start with it {(prefixSkipped == 1 ? "was" : "were")} left out. --all --no-prefix pulls every application";
            }
        }
        if (downloaded.Count > 0) o["files"] = downloaded;
        if (moved.Count > 0) o["moved"] = moved;
        if (adopted.Count > 0) o["adopted"] = adopted;
        var problems = skipped.Count + failed.Count + (manifestProblem is null ? 0 : 1);
        if (manifestProblem is not null)
        {
            o["manifestProblem"] = manifestProblem;
            o["note"] = (o["note"] is { } prefixNote ? prefixNote.GetValue<string>() + ". " : "") + "The pulled files are in place. The manifest is not written; run the same pull again after the fix: it continues where it stopped (files with the pulled bytes are adopted).";
        }   // the protected applications --all leaves out are no problem (exit 0)
        foreach (var row in protectedSkips) skipped.Add(row!.DeepClone());
        foreach (var row in nothingToPull) skipped.Add(row!.DeepClone());   // an extension or a module never published: no OML to pull, no problem
        if (skipped.Count > 0) o["skipped"] = skipped;
        if (failed.Count > 0) o["failed"] = failed;
        if (gone.Length > 0) o["notListed"] = new JsonArray(gone);   // in the manifest, no longer in the environment's list: left as it is
        if (warnings.Count > 0) o["warnings"] = warnings;
        o["manifest"] = Path.Combine(folder, ManifestName);
        o["next"] = $"oml map build <project> --in \"{folder}\" (then oml map overview), or oml check --in and oml architecture --in that folder";
        return (o, problems > 0 ? 1 : 0);
    }

    static JsonObject NewEntry(Wanted w, Downloaded file, string wanted)
    {
        var info = new FileInfo(w.Target);
        var entry = new JsonObject
        {
            ["name"] = w.Name,
            ["key"] = w.Key,
            ["application"] = w.App,
            ["file"] = w.Rel,
            ["mode"] = wanted,
            ["version"] = file.Version,
            ["versionId"] = file.VersionId,
            ["latestSeen"] = w.Latest,
            ["published"] = file.Published,
            ["bytes"] = info.Length,
            ["sha256"] = file.Sha256,
            ["pulledAt"] = DateTime.UtcNow.ToString("o"),
            ["mtimeTicks"] = info.LastWriteTimeUtc.Ticks,
        };
        if (w.Protected) entry["protected"] = true;
        return entry;
    }

    // Is the file on disk the one the manifest entry describes? When the entry has the file's size and modified time (UTC ticks)
    // and both still match, the stored SHA-256 stands and the file is not read; otherwise it is hashed. An entry without them
    // (written by an older oml) is hashed once, and gains them when it matches.
    static bool IsPulledFile(string path, JsonObject entry)
    {
        var info = new FileInfo(path);
        if (!info.Exists) return false;
        var stored = entry["sha256"]?.GetValue<string>();
        if (stored is null) return false;
        var ticks = info.LastWriteTimeUtc.Ticks;
        if (entry["bytes"] is JsonValue b && b.TryGetValue<long>(out var bytes) && entry["mtimeTicks"] is JsonValue t && t.TryGetValue<long>(out var mtime)
            && bytes == info.Length && mtime == ticks) return true;
        if (Sha256(path) != stored) return false;
        entry["bytes"] = info.Length;
        entry["mtimeTicks"] = ticks;
        return true;
    }

    // The application rows by key and by name, for the StudioFlags oml studio puts on them (PlatformApps.Flagged); empty when
    // oml studio lacks listApplications or refuses it (the module rows and oml's list still decide).
    static Dictionary<string, JsonNode> AppRows(Client client)
    {
        var rows = new Dictionary<string, JsonNode>(StringComparer.OrdinalIgnoreCase);
        try
        {
            foreach (var x in Page.Of(client.Call("pull", "listApplications", Args())).Items.OfType<JsonNode>())
            {
                if (Text(x, "Key") is { Length: > 0 } key) rows.TryAdd("key:" + key, x);
                if (Text(x, "Name") is { Length: > 0 } name) rows.TryAdd("name:" + name, x);
            }
        }
        catch (BridgeError e) when (!e.NotRunning) { }
        return rows;
    }

    // The protected application of a module row (null: oml may change it): its application by key, flags or (no key)
    // name, else the module by key or (no key) name. Independent Modules never.
    static string? ProtectedApp(JsonNode m, Dictionary<string, JsonNode> appRows)
    {
        var (appKey, appName, key) = (Text(m, "ApplicationKey"), Text(m, "ApplicationName"), Text(m, "Key"));
        if (appKey == PlatformApps.IndependentModulesKey || appKey.Length == 0 && appName == PlatformApps.IndependentModules) return null;
        var appRow = appRows.GetValueOrDefault("key:" + appKey) ?? appRows.GetValueOrDefault("name:" + appName);
        return PlatformApps.Application(appKey.Length > 0 ? appKey : null, appName.Length > 0 ? appName : null, appRow)
            ?? (PlatformApps.Flagged(m) ? AppOf(m) : null)
            ?? PlatformApps.ModuleApplication(key.Length > 0 ? key : null, Text(m, "Name"));
    }

    // An unchanged module whose application changed: its file moves to the new application's folder.
    static bool MoveIfNeeded(string folder, string oldRel, string rel, string name, string app, JsonArray moved, JsonArray skipped)
    {
        if (SamePath(oldRel, rel)) return false;
        var target = Path.Combine(folder, rel);
        if (File.Exists(target) || Directory.Exists(target))
        {
            skipped.Add(Row(("name", name), ("file", rel), ("reason", $"The module moved to {app}, but {rel} exists and oml did not pull it; {oldRel} stays. Delete {rel}, or use another --out folder.")));
            return false;
        }
        CreateFolder(Path.GetDirectoryName(target)!);
        File.Move(Path.Combine(folder, oldRel), target);
        DeleteIfEmpty(Path.GetDirectoryName(Path.Combine(folder, oldRel))!, folder);
        moved.Add(Row(("name", name), ("from", oldRel), ("to", rel), ("application", app)));
        return true;
    }

    static bool SamePath(string a, string b) => string.Equals(a.Replace('\\', '/'), b.Replace('\\', '/'), StringComparison.OrdinalIgnoreCase);

    static void DeleteIfEmpty(string dir, string root)
    {
        try
        {
            if (!SamePath(Path.GetFullPath(dir), Path.GetFullPath(root)) && Directory.Exists(dir) && !Directory.EnumerateFileSystemEntries(dir).Any()) Directory.Delete(dir);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static void WriteApplications(string folder, Manifest manifest)
    {
        var (files, marks) = (new JsonObject(), new JsonObject());
        foreach (var e in manifest.Modules.Values.OfType<JsonObject>().OrderBy(e => e["file"]?.GetValue<string>(), StringComparer.OrdinalIgnoreCase))
            if (e["file"]?.GetValue<string>() is { } file)
            {
                files[file] = e["application"]?.GetValue<string>() ?? NoApplication;
                if (e["protected"]?.GetValueKind() == JsonValueKind.True) marks[file] = true;
            }
        var doc = new JsonObject { ["schema"] = 1, ["about"] = "The application of each .oml file here, by its path; written by oml studio pull, read by oml map build, architecture and check.", ["files"] = files };
        // The modules of OutSystems applications: oml never changes them (apply in place, install, tidy, publish refuse).
        if (marks.Count > 0) doc["protected"] = marks;
        WriteAtomic(Path.Combine(folder, ApplicationsName), doc.ToJsonString(JsonOutput.EscapedIndented));
    }

    static string AppOf(JsonNode? m) => Text(m, "ApplicationName") is { Length: > 0 } a ? a : NoApplication;

    // "published", "latest" or (for one module) a version number.
    static string VersionArg(string? version, bool allowNumber)
    {
        if (version is null) return "published";
        var v = version.ToLowerInvariant();
        if (v is "published" or "latest") return v;
        if (allowNumber && int.TryParse(version, out var n) && n > 0) return n.ToString(CultureInfo.InvariantCulture);
        throw new BridgeError(allowNumber
            ? "--version takes a version number (oml studio versions <Module> lists them), published or latest."
            : "--version with --app or --all takes published or latest; a version number is for one module (pull <Module> --version N).");
    }

    sealed record Downloaded(string Path, string? Module, int? Version, bool? Published, string? UploadedBy, string Sha256, int? VersionId = null);

    // A module pull --app or --all downloads: where it goes, and what the manifest had of it.
    sealed record Wanted(string Name, string Key, string App, int? Latest, string Rel, string Target, JsonObject? Entry, string? OldRel, bool Ours, bool Protected, bool Adopt = false);

    // downloadModules for every module that needs it, into the staging folder (oml studio's own layout there: a subfolder
    // per application; its manifest in staging goes with the folder, so the folder the user sees has one manifest, oml's).
    // Each module by name (module names are unique in an environment). A file must be under staging and match its SHA-256.
    static Dictionary<Wanted, (Downloaded? File, string? Failed, string? Nothing)> DownloadMany(Client client, List<Wanted> needs, string version, string staging)
    {
        var got = new Dictionary<Wanted, (Downloaded?, string?, string?)>();
        TerminalProgress.Message($"Downloading {needs.Count} module{(needs.Count == 1 ? "" : "s")} (four at a time)...");
        var result = Page.ResultOf(client.CallUntilDone("pull", "downloadModules", Args(("modules", string.Join(",", needs.Select(w => w.Name))), ("version", version),
            ("outputDir", staging.Replace('\\', '/')), ("changedOnly", false), ("workers", 4)), "Downloading"));
        var rows = Page.Of(Prop(result, "Modules")).Items.Where(r => r is not null).GroupBy(r => Text(r, "Name"), StringComparer.OrdinalIgnoreCase).ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
        var root = Path.GetFullPath(staging).TrimEnd('\\') + "\\";
        foreach (var w in needs)
        {
            if (!rows.TryGetValue(w.Name, out var row)) { got[w] = (null, "oml studio did not reach it in time: run the pull again.", null); continue; }
            var status = Text(row, "Status");
            if (status == "skipped") { got[w] = (null, null, Text(row, "Reason")); continue; }
            if (status != "downloaded") { got[w] = (null, Text(row, "Reason") is { Length: > 0 } r ? r : $"oml studio answered {status} for it.", null); continue; }
            var full = Path.GetFullPath(Text(row, "Path"));
            if (!full.StartsWith(root, StringComparison.OrdinalIgnoreCase) || !File.Exists(full)) { got[w] = (null, $"oml studio saved {w.Name} to {full}, not under the folder oml gave it ({staging}).", null); continue; }
            var sha = Sha256(full);
            if (!sha.Equals(Text(row, "Sha256"), StringComparison.OrdinalIgnoreCase) || new FileInfo(full).Length == 0)
            { File.Delete(full); got[w] = (null, $"The file oml studio saved for {w.Name} does not match its own SHA-256. Nothing was kept; try again.", null); continue; }
            got[w] = (new Downloaded(full, w.Name, Int(Prop(row, "Version")), Prop(row, "IsPublishedVersion") is JsonValue p && p.TryGetValue<bool>(out var b) ? b : null, null, sha, Int(Prop(row, "VersionId"))), null, null);
        }
        return got;
    }

    // downloadModule into the staging folder (oml studio names the file); the file it names must be there, in that folder.
    static Downloaded Download(Client client, string module, string version, string staging)
    {
        var result = Page.ResultOf(client.Call("pull", "downloadModule", Args(("module", module), ("version", version), ("outputDir", staging.Replace('\\', '/'))),
            next: $"oml studio versions {Quote(module)}"));
        var path = Text(result, "Path");
        if (path.Length == 0) throw new BridgeError($"oml studio's downloadModule answer for {module} names no Path.");
        var full = Path.GetFullPath(path);
        if (!SamePath(Path.GetDirectoryName(full)!, Path.GetFullPath(staging)) || !File.Exists(full))
            throw new BridgeError($"oml studio saved {module} to {full}, not to the folder oml gave it ({staging}).");
        if (new FileInfo(full).Length == 0) { File.Delete(full); throw new BridgeError($"oml studio saved an empty file for {module}. Nothing was kept."); }
        var sha = Sha256(full);
        if (Text(result, "Sha256") is { Length: > 0 } said && !said.Equals(sha, StringComparison.OrdinalIgnoreCase))
        { File.Delete(full); throw new BridgeError($"The file oml studio saved for {module} does not match its own SHA-256. Nothing was kept; try again."); }
        return new Downloaded(full, Text(result, "Module") is { Length: > 0 } n ? n : null, Int(Prop(result, "Version")),
            Prop(result, "IsPublishedVersion") is JsonValue p && p.TryGetValue<bool>(out var b) ? b : null, Text(result, "UploadedBy") is { Length: > 0 } u ? u : null, sha, Int(Prop(result, "VersionId")));
    }

    // retry: the same command on the closest name, as next (deps and api give it too); none, or nothing close: the application list.
    static BridgeError UnknownApp(string[] names, string app, Func<string, string>? retry = null)
    {
        var close = Closest(app, names);
        return new BridgeError($"No application '{app}' in this environment (names match in any case). "
            + (close.Length > 0 ? $"Closest: {string.Join(", ", close)}." : $"Applications: {string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase))}."))
        { Next = close.Length > 0 && retry is not null ? retry(close[0]) : "oml studio apps" };
    }

    // An --app list with one name replaced by the closest one, for a next that runs the command again.
    static string AppListWith(string[] apps, string wrong, string right) => Quote(string.Join(",", apps.Select(a => a.Equals(wrong, StringComparison.Ordinal) ? right : a)));

    // A name as a folder or file name, the same every run: characters Windows refuses become _, a trailing dot or space
    // becomes _, a reserved device name (CON, NUL, COM1, ...) gets a _ after it, and an empty name is _.
    internal static string Safe(string name)
    {
        var bad = Path.GetInvalidFileNameChars().Concat(['<', '>', ':', '"', '/', '\\', '|', '?', '*']).ToHashSet();
        var s = new StringBuilder(name.Length);
        foreach (var c in name) s.Append(bad.Contains(c) || char.IsControl(c) ? '_' : c);
        var text = s.ToString();
        var end = text.Length;
        while (end > 0 && text[end - 1] is '.' or ' ') end--;
        text = text[..end] + new string('_', text.Length - end);
        if (text.Length == 0) return "_";
        var stem = text.Split('.')[0].TrimEnd(' ').ToUpperInvariant();
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 && (stem.StartsWith("COM", StringComparison.Ordinal) || stem.StartsWith("LPT", StringComparison.Ordinal)) && stem[3] is >= '0' and <= '9')
            text = text.Insert(text.Split('.')[0].Length, "_");
        return text;
    }

    // ---- The manifest (oml-studio.json): environment, the folder of each application, and per module key its file,
    // version, the latest upload seen, size and hash. ----

    sealed class Manifest
    {
        public string? Host;
        public readonly Dictionary<string, JsonObject?> Modules = new(StringComparer.Ordinal);
        public readonly Dictionary<string, string> Folders = new(StringComparer.OrdinalIgnoreCase);

        public static Manifest Read(string folder)
        {
            var m = new Manifest();
            try
            {
                var path = Path.Combine(folder, ManifestName);
                if (!File.Exists(path) || JsonNode.Parse(ReadShared(path)) is not JsonObject o) return m;
                m.Host = o["environment"]?.GetValue<string>();
                if (o["applications"] is JsonObject apps)
                    foreach (var (app, dir) in apps) if (dir?.GetValue<string>() is { Length: > 0 } d) m.Folders[app] = d;
                if (o["modules"] is JsonObject modules)
                    foreach (var (key, entry) in modules) if (entry is JsonObject e) m.Modules[key] = (JsonObject)e.DeepClone();
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { }
            return m;
        }

        // The application's folder: the one the manifest has for it, else its safe name; when another application has that
        // folder already, the safe name and a short hash of the real name, so two names never share a folder.
        public string FolderOf(string app)
        {
            if (Folders.TryGetValue(app, out var known)) return known;
            var safe = Safe(app);
            if (Folders.Values.Contains(safe, StringComparer.OrdinalIgnoreCase))
                safe += "~" + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(app))).ToLowerInvariant()[..8];
            Folders[app] = safe;
            return safe;
        }

        public void Write(string folder)
        {
            var apps = new JsonObject();
            foreach (var (app, dir) in Folders.OrderBy(p => p.Key, StringComparer.OrdinalIgnoreCase)) apps[app] = dir;
            var modules = new JsonObject();
            foreach (var (key, entry) in Modules.OrderBy(p => p.Value?["file"]?.GetValue<string>() ?? p.Key, StringComparer.OrdinalIgnoreCase)) modules[key] = entry?.DeepClone();
            var doc = new JsonObject { ["schema"] = 1, ["environment"] = Host, ["applications"] = apps, ["modules"] = modules };
            WriteAtomic(Path.Combine(folder, ManifestName), doc.ToJsonString(JsonOutput.EscapedIndented));
        }
    }

    // Reads a file the way a reader that must never block a writer does: FileShare.Delete lets the writer's replace (File.Move
    // over the file) go through while this handle is open. File.ReadAllText opens with FileShare.Read only.
    internal static string ReadShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, true);
        return reader.ReadToEnd();
    }

    // Writes the file whole or not at all: a unique temp file in the same folder, then a replace. On Windows the replace fails
    // (UnauthorizedAccessException or IOException) while another handle holds the destination without FILE_SHARE_DELETE (an
    // antivirus or indexer scan, an editor's file watcher, another oml reading it), so it is retried with a short backoff:
    // 50+100+200+400+800+1000 ms, about 2.5 s, longer than any scan of a small file and short enough that a handle that is
    // held for good fails the command in a few seconds instead of hanging.
    static void WriteAtomic(string path, string text)
    {
        var tmp = path + ".tmp-" + Guid.NewGuid().ToString("N")[..8];
        try
        {
            try { File.WriteAllText(tmp, text); }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            { throw new BridgeError($"Could not write {path}: {e.Message} Check that the folder is writable."); }
            int[] waits = [50, 100, 200, 400, 800, 1000];
            for (var attempt = 0; ; attempt++)
            {
                try { File.Move(tmp, path, overwrite: true); return; }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    if (attempt < waits.Length) { Thread.Sleep(waits[attempt]); continue; }
                    throw new BridgeError($"Could not write {path}: {e.Message} Close the program that holds {Path.GetFileName(path)} open (an editor, a file watcher or antivirus), then run the same command again.");
                }
            }
        }
        finally { try { File.Delete(tmp); } catch (Exception e) when (e is IOException or UnauthorizedAccessException) { } }
    }

    static void CreateFolder(string folder)
    {
        try { Directory.CreateDirectory(folder); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        { throw new BridgeError($"Could not create the folder {folder}. Check the path."); }
    }

    static void TryDeleteFolder(string folder)
    {
        try { if (Directory.Exists(folder)) Directory.Delete(folder, true); }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException) { }
    }

    static string Sha256(string file)
    {
        using var stream = File.OpenRead(file);
        return Convert.ToHexString(SHA256.HashData(stream)).ToLowerInvariant();
    }

    // ---- Arguments ----

    static (string verb, string? positional, Dictionary<string, string> options, HashSet<string> flags) Parse(string[] args)
    {
        if (args.Length == 0) throw new BridgeError(Usage);
        if (!Verbs.Contains(args[0]))
            throw new BridgeError($"Unknown oml studio verb '{args[0]}'." + (CliUsage.ClosestIn([.. Verbs, .. CoreVerbs], args[0]) is { } verbNear ? $" Did you mean {verbNear}?" : "")
                + " Service Studio's own server: oml studio tabs | focus | open <Module> | close <Module>. " + Usage)
            { Next = "oml studio --help" };
        var verb = args[0];
        // search takes no text when --producer or --kind narrows it (every public element of a producer).
        var takesName = verb is "versions" or "consumers" or "deps" or "uses" or "layout" or "check" or "api" || verb is "pull" or "search" && args.Length > 1 && !args[1].StartsWith("--", StringComparison.Ordinal);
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
        // search "" (or only spaces) is search without text: the check below asks for text, --producer or --kind, never a module's name.
        if (verb == "search" && takesName && string.IsNullOrWhiteSpace(args[i])) { takesName = false; i++; }
        if (takesName)
        {
            if (i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal))
                throw new BridgeError($"{verb} needs {(verb is "deps" or "api" ? "the application's name" : verb == "uses" ? "an element's name (several: comma-separated)" : "the module's name")}. " + Usage);
            positional = args[i++];
        }
        // The flags (no value) this verb takes: --refresh (the lists fetched again now, not what oml studio keeps, up to 5
        // minutes old) on every verb but pull (which always reads fresh), --no-count for uses (references only, the quick
        // answer), --cached for check, --all for pull without a name.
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
                throw new BridgeError($"Unknown option {option}.{(CliUsage.ClosestIn(every, option) is { } near ? $" Did you mean {near}?" : "")} {verb} takes {(every.Length == 0 ? "no option" : string.Join(", ", every))}. " + Usage);
            if (i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--", StringComparison.Ordinal)) throw new BridgeError($"{option} needs a value. " + Usage);
            options[option] = args[i++];
        }
        if (verb == "consumers" && options.ContainsKey("--kind") && !options.ContainsKey("--element")) throw new BridgeError("--kind goes with --element <Name>. " + Usage);
        if (verb == "search" && positional is null && !options.ContainsKey("--producer") && !options.ContainsKey("--kind"))
            throw new BridgeError("search needs the text to search for, --producer <Module> or --kind <Kind>. " + Usage);
        if (verb == "pull")
        {
            if (!takesName && flags.Contains("--all") == options.ContainsKey("--app")) throw new BridgeError("pull takes a module name, --app <Name>[,<Name>...] or --all. " + Usage);
            if (flags.Contains("--no-prefix") && !flags.Contains("--all")) throw new BridgeError("--no-prefix goes with --all: it pulls every application although project.prefix is set. " + Usage);
            if (!options.TryGetValue("--out", out var value)) throw new BridgeError((takesName ? "pull needs --out <file.oml>. " : "pull --app or --all needs --out <folder>. ") + Usage);
            // Refused before any call to oml studio.
            var isFile = value.EndsWith(".oml", StringComparison.OrdinalIgnoreCase);
            if (takesName && !isFile) throw new BridgeError("--out must be an .oml file (pull --app or --all takes a folder).");
            if (!takesName && isFile) throw new BridgeError("With --app or --all, --out is a folder: each module goes to <folder>/<App>/<Module>.oml.");
            VersionArg(options.GetValueOrDefault("--version"), allowNumber: takesName);
        }
        if (options.GetValueOrDefault("--limit") is { } limit && !(int.TryParse(limit, CultureInfo.InvariantCulture, out var n) && n is >= 1 and <= MaxLimit))
            throw new BridgeError($"--limit takes a number from 1 to {MaxLimit}.");
        return (verb, positional, options, flags);
    }

    // A file pulled from the environment is for reading, comparing, checking and reviewing. Service Studio publishes only a module it
    // opened from the server itself (it knows that module's version); the file is version 0 to it, and a publish of a change
    // built on it ends in "A concurrent publication was detected".
    static string PublishNote(string module) =>
        $"To publish a change to {module}, do not build it on this file. Open it in Service Studio from the server: oml studio open {module} --environment <server host> " +
        $"(Service Studio 11.55.99.65452 and later; ask the user first), or the user uses Open from Environment. Then oml pull {module} --out <file.oml>, apply the spec to that file, and publish it.";

    static string Quote(string s) => s.Length > 0 && s.All(c => char.IsLetterOrDigit(c) || c is '_' or '-' or '.' or ',' or '<' or '>' or ':' or '\\' or '/') ? s : "\"" + s.Replace("\"", "\\\"") + "\"";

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
            if (value is not null && !(value is JsonValue v && v.TryGetValue<string>(out var s) && s.Length == 0)) o[name] = value;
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
        ? value.TryGetValue<int>(out var n) ? n : value.TryGetValue<long>(out var l) && l is >= int.MinValue and <= int.MaxValue ? (int)l
          : value.TryGetValue<string>(out var s) && int.TryParse(s, CultureInfo.InvariantCulture, out var p) ? p : null
        : null;

    // A tool's result: {"Environment": {...}, "Result": {"Total", "Returned", "Note", "Items"}} (or Result an array, or
    // the list one level down, as getModuleVersions has it under Versions).
    sealed class Page
    {
        public JsonNode?[] Items = [];
        public int? Total;
        public string? Host;

        public static JsonNode? ResultOf(JsonNode? result) => Prop(result, "Result") ?? result;
        public static string? HostOf(JsonNode? result) => Text(Prop(result, "Environment"), "Host") is { Length: > 0 } h ? h : null;

        public static Page Of(JsonNode? result)
        {
            var page = new Page { Host = HostOf(result) };
            var r = ResultOf(result);
            if (r is JsonArray list) { page.Items = list.ToArray(); page.Total = list.Count; return page; }
            var holder = Prop(r, "Items") is JsonArray ? r : (r as JsonObject)?.Select(p => p.Value).FirstOrDefault(v => Prop(v, "Items") is JsonArray);
            if (Prop(holder, "Items") is JsonArray items) { page.Items = items.ToArray(); page.Total = Int(Prop(holder, "Total")) ?? items.Count; }
            // How old the list oml studio answered from is (null there: fetched by this call, so 0). getModuleVersions and
            // getElementConsumers say it beside the page, whose own CacheAgeSeconds is null: the oldest of the two counts,
            // so a kept list never reads as fetched now.
            var ages = new[] { holder, r }.OfType<JsonObject>().Distinct()
                .Where(h => h.Any(p => p.Key.Equals("CacheAgeSeconds", StringComparison.OrdinalIgnoreCase))).ToList();
            if (ages.Count > 0) page.CacheAge = ages.Select(h => Int(Prop(h, "CacheAgeSeconds"))).Max() ?? 0;
            return page;
        }

        public int? CacheAge;

        public JsonObject Header(int returned)
        {
            var o = new JsonObject { ["environment"] = Host, ["total"] = Total ?? returned, ["returned"] = returned };
            if (CacheAge is { } age) o["cacheAgeSeconds"] = age;
            if (CacheNote(CacheAge) is { } note) o["cacheNote"] = note;
            return o;
        }

        // The next command: more to see (raise --limit, or narrow), else what to do with the list.
        // No --limit asks for every row: a list that still came back shorter was cut by an older oml studio, said so.
        public string More(int? limit, string? narrow, string then)
        {
            if (Total is not { } t || t <= Items.Length) return then;
            if (limit is null)
                return $"{t - Items.Length} more: every row was asked for, but oml studio answered {Items.Length} of {t} (an older oml studio inside Service Studio cuts lists: "
                    + "close Service Studio and start it again with oml studio start)" + (narrow is not null ? $"; meanwhile {narrow}" : "") + ". Then: " + then;
            var how = new List<string> { "leave out --limit for every row" };
            if (narrow is not null) how.Add(narrow);
            return $"{t - Items.Length} more: " + string.Join(", or ", how) + ". Then: " + then;
        }
    }

    // An answer from a list oml studio kept: oml's own publishes make it read again (StudioPublishRecord), but a change made
    // in Service Studio or elsewhere since then is not in it.
    static string? CacheNote(int? age) => age is > 0
        ? $"oml studio kept this list from {age} s ago: a publish or change made outside oml since then is not in it; add --refresh to read it now."
        : null;

    // ---- The client ----

    sealed record Status(string? Version, string? ServiceStudio, string? Host, string? User);

    sealed class BridgeError(string message) : Exception(message)
    {
        public string? Next { get; init; }
        public string? MissingTool { get; init; }
        public bool NotRunning { get; init; }
    }

    const string StartIt = "Start Service Studio with oml studio start (it loads oml's part for that one Service Studio process; close Service Studio first), sign in to the environment, then run oml studio.";

    sealed class Client : IDisposable
    {
        public readonly string Home, Url;
        readonly string token;
        readonly HttpClient http;
        int id;
        string? session;
        bool initialized;
        string[]? tools;
        Dictionary<string, HashSet<string>>? arguments;
        // --refresh: read tools that take refresh get refresh: true (the lists fetched again, not what oml studio keeps).
        public bool Refresh;
        // The newest publish or deploy oml made (StudioPublishRecord), null when none: oml studio cannot see it, so what it
        // kept from before it is stale. ForgetKept drops that once per run; an older oml studio has its stale answers read again.
        public DateTime? PublishedAt;
        bool? forgot;

        Client(string home, string url, string token)
        {
            Home = home;
            Url = url;
            this.token = token;
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(600) };
        }

        public void Dispose() => http.Dispose();

        // oml's data folder for oml studio: %LOCALAPPDATA%\oml-cli\studio (token, config.json, studio.log, downloads).
        public static string HomeFolder() => Locations.StudioHome;

        public static Client Find()
        {
            var home = HomeFolder();
            var tokenFile = Path.Combine(home, "token");
            string token;
            try { token = File.Exists(tokenFile) ? File.ReadAllText(tokenFile).Trim() : ""; }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException) { token = ""; }
            if (token.Length == 0) throw new BridgeError($"oml studio is not running in Service Studio: no token in {tokenFile}. {StartIt}") { NotRunning = true, Next = "oml studio start" };
            if (token.Any(c => char.IsControl(c) || c > 126)) throw new BridgeError($"The token in {tokenFile} has characters a token cannot have. Delete the file and start Service Studio with oml studio start again.") { NotRunning = true, Next = "oml studio start" };
            var port = 48720;
            try
            {
                var config = Path.Combine(home, "config.json");
                if (File.Exists(config) && JsonNode.Parse(File.ReadAllText(config)) is JsonObject c && Int(Prop(c, "port")) is { } p)
                    port = p is > 0 and < 65536 ? p : throw new BridgeError($"The port in {config} is not a port number.");
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { }
            return new Client(home, $"http://127.0.0.1:{port}/mcp", token) { PublishedAt = StudioPublishRecord.Newest(DateTime.UtcNow) };
        }

        // The add-on's whole status answer (versions, connections, Capabilities), signed in or not.
        public JsonNode? RawStatus() => Call("studio", "status", new JsonObject());

        public Status Status() => StatusOf(RawStatus());

        public Status StatusOf(JsonNode? s)
        {
            var ready = (Prop(s, "Connections") as JsonArray)?.OfType<JsonObject>().FirstOrDefault(c => Prop(c, "Ready") is JsonValue v && v.TryGetValue<bool>(out var b) && b);
            if (ready is null)
                throw new BridgeError("Service Studio runs with oml studio, but it is not signed in to an environment (or still signing in). Sign in in Service Studio, then run oml studio.") { Next = "oml studio", NotRunning = true };
            // OmlStudio: its version (oml's); Bridge: the field an older one (0.20.0 and before) named it.
            var version = Text(s, "OmlStudio") is { Length: > 0 } v1 ? v1 : Text(s, "Bridge");
            StudioLaunch.RememberEnvironment(Text(ready, "Host"));   // what a permit's start is checked against (StudioPermit.cs)
            return new Status(version, Text(s, "ServiceStudio"), Text(ready, "Host"), Text(ready, "User"));
        }

        public string[] ToolNames()
        {
            if (tools is not null) return tools;
            var r = Rpc("tools/list", new JsonObject());
            var list = (Prop(r, "tools") as JsonArray)?.OfType<JsonObject>().ToArray() ?? [];
            arguments = new(StringComparer.Ordinal);
            foreach (var t in list)
                if (Text(t, "name") is { Length: > 0 } name)
                    arguments[name] = (Prop(Prop(t, "inputSchema"), "properties") as JsonObject)?.Select(p => p.Key).ToHashSet(StringComparer.Ordinal) ?? [];
            return tools = list.Select(t => Text(t, "name")).Where(n => n.Length > 0).ToArray();
        }

        // Whether the tool takes this argument (an older oml studio lacks refresh, modules, elements).
        public bool Takes(string tool, string argument)
        {
            ToolNames();
            return arguments!.TryGetValue(tool, out var names) && names.Contains(argument);
        }

        // One tool call: its text content parsed as JSON. An error result (isError) is its message; an unknown tool is
        // named. With --refresh, refresh: true goes to a tool that takes it. After a publish by oml (PublishedAt), oml studio
        // first drops what it kept from before it (ForgetKept); an older one without forgetKept has an answer older than the
        // publish (its oldest CacheAgeSeconds) read again with refresh: true, and the rest stays kept (a partial answer's next
        // call gets further).
        public JsonNode? Call(string verb, string tool, JsonObject arguments, string? next = null)
        {
            var read = tool != "status" && !arguments.ContainsKey("refresh") && !arguments.ContainsKey("job") && Takes(tool, "refresh");
            if (read && Refresh) arguments["refresh"] = true;
            var staleCheck = read && !Refresh && PublishedAt is not null && !ForgetKept();
            var result = Invoke(verb, tool, arguments, next);
            if (staleCheck && OldestAge(result) is { } age && age > (DateTime.UtcNow - PublishedAt!.Value).TotalSeconds)
            {
                var again = (JsonObject)arguments.DeepClone();   // the first request holds arguments (a node has one parent)
                again["refresh"] = true;
                result = Invoke(verb, tool, again, next);
            }
            return result;
        }

        // forgetKept before the newest publish, once per run: true when oml studio dropped what it kept from before it.
        bool ForgetKept()
        {
            if (forgot is { } done) return done;
            forgot = false;
            if (PublishedAt is not { } at || !ToolNames().Contains("forgetKept")) return false;
            try { Invoke("studio", "forgetKept", new JsonObject { ["before"] = at.ToString("o", System.Globalization.CultureInfo.InvariantCulture) }); forgot = true; }
            catch (BridgeError e) when (!e.NotRunning && e.MissingTool is null) { }
            return forgot.Value;
        }

        // The oldest CacheAgeSeconds anywhere in an answer (a list, a row's own list), null when it gives none.
        internal static int? OldestAge(JsonNode? node) => node switch
        {
            JsonObject o => o.Select(p => p.Key.Equals("CacheAgeSeconds", StringComparison.OrdinalIgnoreCase) ? Int(p.Value) : OldestAge(p.Value)).Max(),
            JsonArray a => a.Select(OldestAge).Max(),
            _ => null,
        };

        JsonNode? Invoke(string verb, string tool, JsonObject arguments, string? next = null)
        {
            JsonNode? result;
            try { result = Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }); }
            catch (RpcError e) when (e.Code is -32602 or -32601 && !ToolNames().Contains(tool))
            {
                throw new BridgeError($"oml studio in Service Studio has no tool {tool}, which oml studio {verb} needs: it is older than this oml. Close Service Studio and start it again with oml studio start.") { MissingTool = tool, Next = "oml studio start" };
            }
            catch (RpcError e) { throw new BridgeError($"oml studio refused {tool}: {UserWords(e.Message)}") { Next = next }; }
            var text = string.Join("\n", (Prop(result, "content") as JsonArray)?.Where(c => Text(c, "type") == "text").Select(c => Text(c, "text")) ?? []);
            if (Prop(result, "isError") is JsonValue v && v.TryGetValue<bool>(out var isError) && isError)
                throw new BridgeError(text.Length > 0 ? UserWords(text) : $"oml studio's {tool} failed without a message.") { Next = next };
            if (Prop(result, "structuredContent") is JsonObject structured && text.Length == 0) return structured;
            try { return JsonNode.Parse(text); }
            catch (JsonException) { return JsonValue.Create(text); }
        }

        // A tool that may answer "still running" with a job id (downloadModules, getConsumers and getElementConsumers of
        // several): called again with just the job until it has the result.
        public JsonNode? CallUntilDone(string verb, string tool, JsonObject arguments, string what)
        {
            var result = Call(verb, tool, arguments);
            while (Page.ResultOf(result) is JsonObject r && Text(r, "Job") is { Length: > 0 } job && Text(r, "Status") is "Downloading" or "Searching" or "Waiting")
            {
                TerminalProgress.Message($"{what}: {Text(r, "Done")} of {Text(r, "Of")} after {Text(r, "Seconds")} s...");
                result = Call(verb, tool, new JsonObject { ["job"] = job });
            }
            return result;
        }

        JsonNode? Rpc(string method, JsonObject parameters)
        {
            if (!initialized && method != "initialize")
            {
                initialized = true;
                Rpc("initialize", new JsonObject
                {
                    ["protocolVersion"] = "2025-06-18",
                    ["capabilities"] = new JsonObject(),
                    ["clientInfo"] = new JsonObject { ["name"] = "oml", ["version"] = typeof(StudioBridge).Assembly.GetName().Version?.ToString(3) ?? "0" },
                });
                try { Notify("notifications/initialized"); } catch (Exception e) when (e is HttpRequestException or TaskCanceledException) { }
            }
            var requestId = ++id;
            var body = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = requestId, ["method"] = method, ["params"] = parameters };
            using var response = Send(body);
            if (response.Headers.TryGetValues("Mcp-Session-Id", out var ids)) session ??= ids.FirstOrDefault();
            var text = response.Content.ReadAsStringAsync().GetAwaiter().GetResult();
            var message = Message(text, response.Content.Headers.ContentType?.MediaType, requestId);
            if (Prop(message, "error") is JsonObject error)
                throw new RpcError(Text(error, "message"), Int(Prop(error, "code")) ?? 0);
            return Prop(message, "result");
        }

        void Notify(string method)
        {
            using var _ = Send(new JsonObject { ["jsonrpc"] = "2.0", ["method"] = method });
        }

        HttpResponseMessage Send(JsonObject body)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, Url) { Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json") };
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
            request.Headers.Accept.ParseAdd("application/json");
            request.Headers.Accept.ParseAdd("text/event-stream");
            if (session is not null) request.Headers.Add("Mcp-Session-Id", session);
            HttpResponseMessage response;
            try { response = http.Send(request); }
            catch (Exception e) when (e is HttpRequestException or IOException)
            { throw new BridgeError($"oml studio does not answer on {Url}: Service Studio is not running with it. {StartIt}") { NotRunning = true, Next = "oml studio start" }; }
            catch (TaskCanceledException)
            { throw new BridgeError($"oml studio on {Url} did not answer within {http.Timeout.TotalMinutes:0} minutes. Check Service Studio (a dialog may be waiting), then try again."); }
            var code = (int)response.StatusCode;
            if (response.StatusCode == HttpStatusCode.Unauthorized)
            {
                response.Dispose();
                throw new BridgeError($"oml studio on {Url} refused the token in {Path.Combine(Home, "token")}: that Service Studio was started with another token (or another data folder). Close Service Studio and start it again with oml studio start.") { NotRunning = true, Next = "oml studio start" };
            }
            if (code is not (>= 200 and < 300))
            {
                response.Dispose();
                throw new BridgeError($"oml studio on {Url} answered HTTP {code}. Check that the port is oml studio's (oml studio) and see studio.log in {Home}.");
            }
            return response;
        }

        // A JSON body, or server-sent events: the "data:" message with our id (else the last one).
        static JsonNode? Message(string text, string? mediaType, int requestId)
        {
            if (mediaType == "text/event-stream" || text.TrimStart().StartsWith("event:", StringComparison.Ordinal) || text.TrimStart().StartsWith("data:", StringComparison.Ordinal))
            {
                JsonNode? last = null;
                var data = new StringBuilder();
                foreach (var raw in (text + "\n\n").Split('\n'))
                {
                    var line = raw.TrimEnd('\r');
                    if (line.StartsWith("data:", StringComparison.Ordinal)) { data.Append(line[5..].TrimStart()); continue; }
                    if (line.Length == 0 && data.Length > 0)
                    {
                        var node = JsonNode.Parse(data.ToString());
                        data.Clear();
                        if (Int(Prop(node, "id")) == requestId) return node;
                        if (Prop(node, "result") is not null || Prop(node, "error") is not null) last = node;
                    }
                }
                return last ?? throw new JsonException("no message");
            }
            return JsonNode.Parse(text);
        }
    }

    sealed class RpcError(string message, int code) : Exception(message)
    {
        public int Code { get; } = code;
    }
}
