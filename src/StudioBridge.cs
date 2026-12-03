using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli;

// `oml studio apps|modules|versions|consumers|search|deps|pull|check`: the environment read through oml's part inside Service
// Studio (studio/ in this repo; it started from o11-mcp, MIT), a startup hook `oml studio start` loads into the one
// Service Studio process it starts, serving MCP on 127.0.0.1. It uses Studio's signed-in session, so it needs no login
// and none of the API permissions `oml server` needs. oml finds it from its data folder: OML_STUDIO_HOME, else
// %LOCALAPPDATA%\oml-cli\studio, with the bearer token in `token` and the port in config.json ("port", default 48720).
// Only its read tools are called (status, listApplications, listModules, getModuleVersions, getConsumers,
// getElementConsumers, searchPublicElements, getApplicationDependencies, downloadModule, downloadModules, getTrueChange), by name: a
// field it adds is ignored, a field it drops reads as empty, a tool or argument it lacks (an older one) is named or
// worked around. Its own write tools refuse a module or application of OutSystems (Studio.Guard.cs, the refusal
// PlatformApps.Refusal). Bare `oml studio` also reports Service Studio's own MCP server (Core); the other `oml studio`
// forms (tabs, focus, open, close) talk to that server only. `start` and `setup` are in StudioStart.cs.
static partial class StudioBridge
{
    internal static readonly string[] Verbs = ["start", "setup", "status", "apps", "modules", "versions", "consumers", "uses", "search", "deps", "layout", "api", "changes", "check", "pull"];
    internal const string Usage = "oml studio | start | setup [--remove] | status | apps [--filter <text>] | modules [--app <Name>] [--filter <text>] | versions <Module> | consumers <Module>[,<Module>...] [--element <Name>[,<Name>...] [--kind <Kind>]] "
        + "| uses <Element>[,<Element>...] [--producer <Module>] [--kind <Kind>] [--project <name>] [--no-count] | search \"<text>\" [--producer <Module>] [--kind <Kind>] | deps <App> | layout <Module> [--flows <path>[,<path>...]] | api <App> | changes [--since <date>] [--app <Name>] | check <Module> [--keys <key>[,<key>...]] [--cached] | pull <Module> [--version N|published|latest] --out <file.oml> | pull --app <Name>[,<Name>...] | --all --out <folder> [--version published|latest]; lists return every row (--limit N, 1 to 2000, keeps the first N) and take --refresh";
    internal static string OmlVersion => typeof(StudioBridge).Assembly.GetName().Version?.ToString(3) ?? "0.0.0";
    // In a folder that pull --app or --all filled: which module version each file is, and the folder of each application.
    internal const string ManifestName = "oml-studio.json";
    // The application of each pulled file, by its path in the folder; oml map build, architecture and check read it
    // (Architecture.ApplicationHint), so a loose .oml gets its application.
    internal const string ApplicationsName = "oml-applications.json";
    internal const string NoApplication = "(no application)";
    // A list asks for every row (the most oml studio answers in one call); --limit N asks for fewer.
    const int MaxLimit = 2000;

    public static int Run(string[] args)
    {
        // commands.studio off: refused here too, whichever route called (ProjectConfig.Gate).
        if (ProjectConfig.Refuse(["studio", .. args]) is { } refused) return refused;
        if (args.Length == 0) return Overview();
        if (args[0] == "start") return Start(args[1..]);
        if (args[0] == "setup") return Setup(args[1..]);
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
            var limit = One("--limit") is { } l ? int.TryParse(l, out var n) && n is >= 1 and <= MaxLimit ? n : throw new BridgeError($"--limit takes a number from 1 to {MaxLimit}.") : MaxLimit;
            using var client = Client.Find();
            // pull always reads the module list fresh: a module's latest upload decides whether its file is up to date.
            client.Refresh = flags.Contains("--refresh") || verb == "pull";
            var status = client.Status();
            var result = verb switch
            {
                "apps" => Apps(client, One("--filter"), limit),
                "modules" => Modules(client, One("--app"), One("--filter"), limit),
                "versions" => Versions(client, positional!, limit),
                "consumers" when positional!.Contains(',') || One("--element") is { } e && e.Contains(',') => ConsumersMany(client, positional, One("--element"), One("--kind"), limit),
                "consumers" => Consumers(client, positional!, One("--element"), One("--kind"), limit),
                "search" => Search(client, positional, One("--producer"), One("--kind"), limit),
                "deps" => Deps(client, positional!),
                "layout" => Layout(client, positional!, One("--flows")),
                "check" => CheckModule(client, positional!, One("--keys"), flags.Contains("--cached")),
                "api" => Api(client, positional!),
                "changes" => Changes(client, One("--since"), One("--app"), One("--limit") is null ? null : limit),
                "pull" when positional is not null => PullOne(client, positional, One("--version"), One("--out")!),
                _ => PullMany(client, flags.Contains("--all") ? null : One("--app")!.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries), One("--version") ?? "published", One("--out")!),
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
            if (e.NotRunning && ServerInstead(args) is { } server) o["server"] = server;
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
                ["ready"] = true, ["version"] = status.Version, ["oml"] = OmlVersion, ["serviceStudio"] = status.ServiceStudio, ["url"] = client.Url, ["home"] = client.Home,
                ["environment"] = status.Host, ["user"] = status.User, ["tools"] = tools.Length,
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

    static (JsonObject, int) Apps(Client client, string? filter, int limit)
    {
        var a = Args(("filter", filter), ("limit", limit));
        var page = Page.Of(client.Call("apps", "listApplications", a));
        var rows = page.Items.Select(x => (JsonNode)Row(
            ("name", Text(x, "Name")), ("kind", Text(x, "ApplicationKind")), ("key", Text(x, "Key")),
            ("modules", Prop(x, "Modules") is JsonArray m ? m.DeepClone() : null))).ToArray();
        var o = page.Header(rows.Length);
        o["applications"] = new JsonArray(rows);
        o["next"] = page.More(limit, "narrow with --filter <text>", "oml studio modules --app <Name>; oml studio deps <Name>; oml studio pull --app <Name> --out <folder>");
        return (o, 0);
    }

    static (JsonObject, int) Modules(Client client, string? app, string? filter, int limit)
    {
        var page = Page.Of(client.Call("modules", "listModules", Args(("application", app), ("filter", filter), ("limit", limit))));
        var rows = page.Items.Select(x => (JsonNode)ModuleRow(x)).ToArray();
        if (rows.Length == 0 && app is not null) throw UnknownApp(client, app);
        var o = page.Header(rows.Length);
        o["modules"] = new JsonArray(rows);
        o["next"] = page.More(limit, "narrow with --app <Name> or --filter <text>", "oml studio versions <Module>; oml studio consumers <Module>; oml studio pull <Module> --out <file.oml>");
        return (o, 0);
    }

    static JsonObject ModuleRow(JsonNode? x) => Row(
        ("name", Text(x, "Name")), ("kind", Text(x, "ESpaceKind") is { Length: > 0 } k ? k : Text(x, "Kind")), ("application", Text(x, "ApplicationName")),
        ("version", Int(Prop(x, "Version"))), ("uploadedBy", Text(x, "UploaderUsername")), ("uploadedDate", Text(x, "UploadDate")),
        ("active", Prop(x, "IsActive") is JsonValue v && v.TryGetValue<bool>(out var b) && !b ? false : null));

    static (JsonObject, int) Versions(Client client, string module, int limit)
    {
        var result = client.Call("versions", "getModuleVersions", Args(("module", module), ("limit", limit)), next: "oml studio modules --filter " + Quote(module));
        var page = Page.Of(result);
        var published = Int(Prop(Page.ResultOf(result), "PublishedVersion"));
        var rows = page.Items.Select(x => (JsonNode)Row(
            ("version", Int(Prop(x, "Version"))), ("published", Prop(x, "Published") is JsonValue v && v.TryGetValue<bool>(out var b) && b ? true : null),
            ("uploadedBy", Text(x, "UploaderUsername")), ("uploadedDate", Text(x, "UploadDate")), ("comment", Text(x, "CommitMessage")))).ToArray();
        var o = page.Header(rows.Length);
        o["module"] = Text(Page.ResultOf(result), "Module") is { Length: > 0 } name ? name : module;
        o["publishedVersion"] = published;
        o["versions"] = new JsonArray(rows);
        o["next"] = page.More(limit, null, $"oml studio pull {Quote(module)} --version <version> --out <file.oml>");
        return (o, 0);
    }

    // consumers = the modules that reference the module (or one public element of it): Service Studio's references, as the
    // server has them from the consumers' published versions. Where in them the element is used is oml map uses.
    static (JsonObject, int) Consumers(Client client, string module, string? element, string? kind, int limit)
    {
        var result = element is null
            ? client.Call("consumers", "getConsumers", Args(("module", module), ("limit", limit)), next: "oml studio modules --filter " + Quote(module))
            : client.Call("consumers", "getElementConsumers", Args(("element", element), ("producer", module), ("kind", kind), ("limit", limit)), next: $"oml studio search {Quote(element)} --producer {Quote(module)}");
        var page = Page.Of(result);
        var rows = page.Items.Select(x => (JsonNode)Row(("name", Text(x, "Name")), ("application", Text(x, "Application")), ("key", Text(x, "Key")))).ToArray();
        var o = page.Header(rows.Length);
        o["module"] = module;
        if (element is not null) o["element"] = element;
        o["consumers"] = new JsonArray(rows);
        o["note"] = "References from the consumers' published versions, not uses: oml map uses <element> says where a flow calls it.";
        o["next"] = page.More(limit, null, "oml studio pull --app <Name> --out <folder>, then oml map build <project> --in <folder> and oml map uses <element>");
        return (o, 0);
    }

    // consumers A,B,C (each module's consumers) or consumers <Producer> --element X,Y (each element's): one call to oml studio
    // (getConsumers modules / getElementConsumers elements, a few at a time inside Studio); an older one without those
    // arguments gets one call per name. A name that fails is a row with its reason (exit 1), the rest still answer.
    static (JsonObject, int) ConsumersMany(Client client, string module, string? element, string? kind, int limit)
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
                    Text(x, "Status"), Text(x, "Reason"), Prop(x, "Consumers") is null ? null : consumers));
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
        var failed = rows.Count(r => Prop(r, "status") is not null);
        var o = new JsonObject { ["total"] = names.Length, ["failed"] = failed };
        if (age is { } ageSeconds) o["cacheAgeSeconds"] = ageSeconds;
        if (byElement) o["module"] = module;
        o[byElement ? "elements" : "modules"] = new JsonArray(rows.ToArray());
        o["note"] = "References from the consumers' published versions, not uses: oml map uses <element> says where a flow calls it.";
        o["next"] = failed > 0 ? "A row with a status says why it has no consumers; fix the name (oml studio search, oml studio modules --filter) and ask again."
            : "oml studio pull --app <Name> --out <folder>, then oml map build <project> --in <folder> and oml map uses <element>";
        return (o, failed > 0 ? 1 : 0);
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

    static (JsonObject, int) Search(Client client, string? text, string? producer, string? kind, int limit)
    {
        var page = Page.Of(client.Call("search", "searchPublicElements", Args(("text", text), ("producer", producer), ("kind", kind), ("limit", limit))));
        var rows = page.Items.Select(x => (JsonNode)Row(("name", Text(x, "Name")), ("kind", Text(x, "Kind")), ("producer", Text(x, "Producer")),
            ("description", Text(x, "Description")))).ToArray();
        var o = page.Header(rows.Length);
        o["elements"] = new JsonArray(rows);
        o["next"] = page.More(limit, "narrow with --producer <Module> or --kind <Kind>", "oml studio consumers <Producer> --element <Name>");
        return (o, 0);
    }

    // check <Module>: Service Studio's own TrueChange messages of the module open in it (getTrueChange), every one, as
    // its TrueChange tab lists them; --keys keeps those on these elements or inside them (the keys apply and describe
    // report); --cached reads Studio's verify caches as they are instead of bringing them up to date. Exit 1 with errors or missing keys, 2 when Studio could not verify.
    static (JsonObject, int) CheckModule(Client client, string module, string? keys, bool cached)
    {
        var result = client.Call("check", "getTrueChange", Args(("module", module), ("keys", keys), ("cachedOnly", cached ? true : null)),
            next: $"Open {module} in Service Studio first (oml studio open {Quote(module)} asks the user), then run oml studio check {Quote(module)} again.");
        var o = TrueChange.Shape(result);
        var errors = Int(Prop(o, "errors")) ?? 0;
        var unverified = TrueChange.CouldNotVerify(o);
        var keysMissing = Prop(o, "keysMissing") is JsonArray { Count: > 0 };
        o["next"] = unverified
            ? $"Service Studio could not verify {Quote(module)} just now: the messages above come from its caches and may be empty or out of date, so this is not a clean result. Run oml studio check {Quote(module)} again shortly."
            : keysMissing
            ? $"Some keys are not in the copy open in Service Studio: it is another version. Open the changed module file in Service Studio, then run oml studio check {Quote(module)} again."
            : errors > 0
                ? "Fix each error at its element (elementKey and path say where; oml describe <module.oml> <Element> shows it), apply, open the changed module in Service Studio again, then check again."
                : "Service Studio reports no errors on this module.";
        // Exit 1 with errors or with keys the open copy lacks (nothing verified for them); 2 when Studio could not verify.
        return (o, unverified ? 2 : errors > 0 || keysMissing ? 1 : 0);
    }

    static (JsonObject, int) Deps(Client client, string app)
    {
        var result = client.Call("deps", "getApplicationDependencies", Args(("application", app)), next: "oml studio apps --filter " + Quote(app));
        var page = Page.Of(result);
        var rows = page.Items.Select(x => (JsonNode)Row(("name", Text(x, "Name")), ("kind", Text(x, "ApplicationKind")), ("key", Text(x, "Key")))).ToArray();
        var o = page.Header(rows.Length);
        o["application"] = app;
        o["dependsOn"] = new JsonArray(rows);
        o["next"] = "oml studio pull --app " + Quote(string.Join(",", new[] { app }.Concat(rows.Select(r => Text(r, "name"))))) + " --out <folder>";
        return (o, 0);
    }

    // api <App>: what the application exposes (the public elements of each module), what it consumes and its live address,
    // as the server describes them (getApplicationApi). A part the server did not answer is named under problems.
    static (JsonObject, int) Api(Client client, string app)
    {
        var result = client.Call("api", "getApplicationApi", Args(("application", app)), next: "oml studio apps --filter " + Quote(app));
        var r = Page.ResultOf(result);
        static JsonArray Elements(JsonNode? elements) => new(((elements as JsonArray) ?? []).Select(e => (JsonNode)Row(
            ("name", Text(e, "Name")), ("kind", Text(e, "Kind")), ("description", Text(e, "Description")))).ToArray());
        static JsonArray Modules(JsonNode? api) => new(((Prop(api, "Modules") as JsonArray) ?? []).Select(m => (JsonNode)Row(
            ("module", Text(m, "Module")), ("kind", Text(m, "Kind")), ("elements", Elements(Prop(m, "PublicElements"))))).ToArray());
        static JsonNode Contract(JsonNode? api) => Row(("application", Text(api, "Name")), ("kind", Text(api, "ApplicationKind")), ("apiHash", Text(api, "APIHash")),
            ("hasLocalChanges", Prop(api, "HasLocalChanges") is JsonValue v && v.TryGetValue<bool>(out var b) && b ? true : null), ("modules", Modules(api)));
        var details = Prop(r, "Details");
        var o = new JsonObject { ["environment"] = Page.HostOf(result), ["application"] = Text(r, "Application") is { Length: > 0 } name ? name : app };
        if (Text(r, "Url") is { Length: > 0 } url) o["url"] = url;
        if (details is not null)
            o["details"] = Row(("kind", Text(details, "ApplicationKind")), ("description", Text(details, "Description")), ("revision", Int(Prop(details, "Revision"))),
                ("isolated", Prop(details, "IsIsolated") is JsonValue v && v.TryGetValue<bool>(out var iso) && iso ? true : null),
                ("modules", new JsonArray(((Prop(details, "Modules") as JsonArray) ?? []).Select(x => (JsonNode)ModuleRow(x)).ToArray())));
        if (Prop(r, "Exposes") is { } exposes) o["exposes"] = Contract(exposes);
        o["consumes"] = new JsonArray(((Prop(r, "Consumes") as JsonArray) ?? []).Select(Contract).ToArray());
        var problems = new JsonArray(((Prop(r, "Problems") as JsonArray) ?? []).Select(p => (JsonNode)Row(("part", Text(p, "Part")), ("reason", Text(p, "Reason")))).ToArray());
        if (problems.Count > 0) o["problems"] = problems;
        o["next"] = problems.Count > 0 ? "A part under problems was not answered: the reason says why; the other parts are complete."
            : $"oml studio deps {Quote(app)}; oml studio consumers <Module> --element <Name>; oml studio changes --app {Quote(app)}";
        return (o, problems.Count > 0 ? 1 : 0);
    }

    // changes [--since <date>] [--app <Name>] [--limit N]: what was published since the date (default: the last 7 days), newest
    // first, as the server lists commits; --app keeps one application's modules. --limit keeps the newest N and says so.
    static (JsonObject, int) Changes(Client client, string? since, string? app, int? limit)
    {
        var date = since is null ? DateTime.Now.Date.AddDays(-7) : ParseSince(since);
        var text = date.ToString("s", System.Globalization.CultureInfo.InvariantCulture);
        var result = client.Call("changes", "listChanges", Args(("since", text)), next: "oml studio modules");
        var r = Page.ResultOf(result);
        var all = Page.Of(Prop(r, "Changes")).Items.OfType<JsonNode>().Where(x => app is null || Text(x, "ApplicationName").Equals(app, StringComparison.OrdinalIgnoreCase)).ToArray();
        var shown = limit is { } n ? all.Take(n).ToArray() : all;
        var rows = shown.Select(x => (JsonNode)Row(("module", Text(x, "Name")), ("application", Text(x, "ApplicationName")), ("version", Int(Prop(x, "Version"))),
            ("by", Text(x, "UploaderUsername")), ("byName", Text(x, "UploaderName")), ("at", Text(x, "UploadDate")), ("comment", Text(x, "CommitMessage")))).ToArray();
        var o = new JsonObject { ["environment"] = Page.HostOf(result), ["since"] = text, ["source"] = Text(r, "Source"), ["total"] = all.Length, ["returned"] = rows.Length };
        if (rows.Length < all.Length) o["note"] = $"The newest {rows.Length} of {all.Length}: raise --limit, or leave it out for all.";
        o["changes"] = new JsonArray(rows);
        if (Prop(r, "DeveloperOperations") is JsonArray ops && ops.Count > 0)
            o["operations"] = new JsonArray(ops.Select(x => (JsonNode)Row(("developer", Text(x, "DeveloperUsername")), ("module", Text(x, "ESpaceName")))).ToArray());
        var problems = new JsonArray(((Prop(r, "Problems") as JsonArray) ?? []).Select(p => (JsonNode)Row(("part", Text(p, "Part")), ("reason", Text(p, "Reason")))).ToArray());
        if (problems.Count > 0) o["problems"] = problems;
        o["next"] = all.Length == 0 ? "Nothing was published since then: try an earlier --since."
            : "oml studio versions <Module>; oml studio pull <Module> --out <file.oml>; oml watch (download what changed, then check and review it)";
        return (o, 0);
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
                ["module"] = got.Module ?? module, ["version"] = got.Version, ["published"] = got.Published, ["uploadedBy"] = got.UploadedBy,
                ["file"] = outFile, ["bytes"] = new FileInfo(outFile).Length, ["sha256"] = got.Sha256,
                ["next"] = $"oml inspect --header \"{outFile}\"", ["publish"] = ServerApi.PublishNote(got.Module ?? module, null),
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
    static (JsonObject, int) PullMany(Client client, string[]? apps, string version, string outArg, Action<string, string, string>? beforeReplace = null, List<string>? unchangedNames = null)
    {
        var folder = Path.GetFullPath(outArg);
        if (File.Exists(folder) || folder.EndsWith(".oml", StringComparison.OrdinalIgnoreCase))
            throw new BridgeError("With --app or --all, --out is a folder: each module goes to <folder>/<App>/<Module>.oml.");
        var wanted = VersionArg(version, allowNumber: false);
        if (apps is { Length: 0 }) throw new BridgeError("--app needs at least one application name. " + Usage);
        var listing = client.Call("pull", "listModules", Args(("details", true), ("limit", MaxLimit)));
        var page = Page.Of(listing);
        var all = page.Items.OfType<JsonNode>().ToArray();
        var warnings = new JsonArray();
        if (page.Total is { } total && total > all.Length) warnings.Add($"The environment has {total} modules; oml studio returned {all.Length}, so the rest were not pulled.");
        JsonNode[] selected;
        if (apps is null) selected = all;
        else
        {
            var names = all.Select(AppOf).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
            foreach (var app in apps)
                if (!names.Contains(app, StringComparer.OrdinalIgnoreCase)) throw UnknownApp(names, app);
            selected = all.Where(m => apps.Contains(AppOf(m), StringComparer.OrdinalIgnoreCase)).ToArray();
        }
        // OutSystems applications (PlatformApps): --all leaves them out; --app names them, so they are pulled (read only)
        // and marked protected in the manifest and the applications file.
        var appRows = AppRows(client);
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

            // 3. Each file into place: unchanged (same version and bytes), moved, or the new version.
            foreach (var w in needs)
            {
                var (file, why, nothing) = got.GetValueOrDefault(w);
                try
                {
                    if (nothing is not null) { nothingToPull.Add(Row(("name", w.Name), ("application", w.App), ("reason", nothing))); continue; }
                    if (file is null) { failed.Add(Row(("name", w.Name), ("reason", why ?? "oml studio did not download it (no answer for this module)."))); continue; }
                    var entry = w.Entry;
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
                    // oml watch keeps the file this one replaces (the module's last version), to review the change against.
                    if (w.Ours && w.OldRel is not null && File.Exists(Path.Combine(folder, w.OldRel))) beforeReplace?.Invoke(w.Name, w.OldRel, Path.Combine(folder, w.OldRel));
                    File.Move(file.Path, w.Target, overwrite: w.Ours && SamePath(w.OldRel!, w.Rel));
                    if (w.Ours && !SamePath(w.OldRel!, w.Rel))
                    {
                        File.Delete(Path.Combine(folder, w.OldRel!));
                        DeleteIfEmpty(Path.GetDirectoryName(Path.Combine(folder, w.OldRel!))!, folder);
                        moved.Add(Row(("name", w.Name), ("from", w.OldRel), ("to", w.Rel), ("application", w.App)));
                    }
                    manifest.Modules[w.Key] = new JsonObject
                    {
                        ["name"] = w.Name, ["key"] = w.Key, ["application"] = w.App, ["file"] = w.Rel, ["mode"] = wanted, ["version"] = file.Version,
                        ["versionId"] = file.VersionId, ["latestSeen"] = w.Latest, ["published"] = file.Published, ["bytes"] = new FileInfo(w.Target).Length,
                        ["sha256"] = file.Sha256, ["pulledAt"] = DateTime.UtcNow.ToString("o"), ["mtimeTicks"] = new FileInfo(w.Target).LastWriteTimeUtc.Ticks,
                    };
                    if (w.Protected) manifest.Modules[w.Key]!["protected"] = true;
                    downloaded.Add(Row(("name", w.Name), ("application", w.App), ("version", file.Version), ("file", w.Rel)));
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException) { failed.Add(Row(("name", w.Name), ("reason", $"Could not put the file in place: {e.Message}"))); }
                finally { manifest.Write(folder); }
            }
        }
        finally { TryDeleteFolder(staging); }
        manifest.Write(folder);
        WriteApplications(folder, manifest);
        // Listed: also the protected modules --all left out, so a file an earlier --app pulled is not "notListed".
        var listed = new HashSet<string>(selected.Select(m => Text(m, "Key") is { Length: > 0 } k ? k : "name:" + Text(m, "Name")));
        var gone = manifest.Modules.Where(p => !listed.Contains(p.Key) && (apps is null || apps.Contains(p.Value?["application"]?.GetValue<string>() ?? "", StringComparer.OrdinalIgnoreCase)))
            .Select(p => (JsonNode)(p.Value?["file"]?.GetValue<string>() ?? p.Key)).ToArray();
        var o = new JsonObject
        {
            ["environment"] = host, ["folder"] = folder, ["version"] = wanted, ["modules"] = mine.Length,
            ["applications"] = new JsonArray(mine.GroupBy(AppOf, StringComparer.OrdinalIgnoreCase).Select(g => (JsonNode)Row(("name", g.Key), ("folder", manifest.FolderOf(g.Key)),
                ("protected", g.Any(m => protectedApp[m] is not null) ? true : null))).ToArray()),
            ["downloaded"] = downloaded.Count, ["unchanged"] = unchanged,
        };
        if (downloaded.Count > 0) o["files"] = downloaded;
        if (moved.Count > 0) o["moved"] = moved;
        var problems = skipped.Count + failed.Count;   // the protected applications --all leaves out are no problem (exit 0)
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
            foreach (var x in Page.Of(client.Call("pull", "listApplications", Args(("limit", MaxLimit)))).Items.OfType<JsonNode>())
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
        WriteAtomic(Path.Combine(folder, ApplicationsName), doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
    }

    static string AppOf(JsonNode? m) => Text(m, "ApplicationName") is { Length: > 0 } a ? a : NoApplication;

    // "published", "latest" or (for one module) a version number.
    static string VersionArg(string? version, bool allowNumber)
    {
        if (version is null) return "published";
        var v = version.ToLowerInvariant();
        if (v is "published" or "latest") return v;
        if (allowNumber && int.TryParse(version, out var n) && n > 0) return n.ToString();
        throw new BridgeError(allowNumber
            ? "--version takes a version number (oml studio versions <Module> lists them), published or latest."
            : "--version with --app or --all takes published or latest; a version number is for one module (pull <Module> --version N).");
    }

    sealed record Downloaded(string Path, string? Module, int? Version, bool? Published, string? UploadedBy, string Sha256, int? VersionId = null);

    // A module pull --app or --all downloads: where it goes, and what the manifest had of it.
    sealed record Wanted(string Name, string Key, string App, int? Latest, string Rel, string Target, JsonObject? Entry, string? OldRel, bool Ours, bool Protected);

    // downloadModules for every module that needs it, into the staging folder (oml studio's own layout there: a subfolder
    // per application; its manifest in staging goes with the folder, so the folder the user sees has one manifest, oml's).
    // Each module by name (module names are unique in an environment). A file must be under staging and match its SHA-256.
    static Dictionary<Wanted, (Downloaded? File, string? Failed, string? Nothing)> DownloadMany(Client client, List<Wanted> needs, string version, string staging)
    {
        var got = new Dictionary<Wanted, (Downloaded?, string?, string?)>();
        TerminalProgress.Message($"Downloading {needs.Count} module{(needs.Count == 1 ? "" : "s")} (four at a time)...");
        var result = Page.ResultOf(client.CallUntilDone("pull", "downloadModules", Args(("modules", string.Join(",", needs.Select(w => w.Name))), ("version", version),
            ("outputDir", staging.Replace('\\', '/')), ("changedOnly", false), ("workers", 4), ("limit", MaxLimit)), "Downloading"));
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

    static BridgeError UnknownApp(Client client, string app)
    {
        var names = Page.Of(client.Call("modules", "listApplications", Args(("limit", MaxLimit)))).Items.Select(x => Text(x, "Name")).ToArray();
        return names.Contains(app, StringComparer.OrdinalIgnoreCase) ? new BridgeError($"Application '{app}' has no modules.") : UnknownApp(names, app);
    }

    static BridgeError UnknownApp(string[] names, string app)
    {
        var close = ServerApi.ClosestNames(app, names);
        return new BridgeError($"No application '{app}' in this environment (by exact name). "
            + (close.Length > 0 ? $"Closest: {string.Join(", ", close)}." : $"Applications: {string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase))}."))
        { Next = "oml studio apps" };
    }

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
        if (stem is "CON" or "PRN" or "AUX" or "NUL" || stem.Length == 4 && (stem.StartsWith("COM") || stem.StartsWith("LPT")) && stem[3] is >= '0' and <= '9')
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
                if (!File.Exists(path) || JsonNode.Parse(File.ReadAllText(path)) is not JsonObject o) return m;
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
            WriteAtomic(Path.Combine(folder, ManifestName), doc.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        }
    }

    static void WriteAtomic(string path, string text)
    {
        try
        {
            File.WriteAllText(path + ".tmp", text);
            File.Move(path + ".tmp", path, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        { throw new BridgeError($"Could not write {path}. Check that the folder is writable."); }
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
        if (args.Length == 0 || !Verbs.Contains(args[0])) throw new BridgeError(Usage);
        var verb = args[0];
        // search takes no text when --producer or --kind narrows it (every public element of a producer).
        var takesName = verb is "versions" or "consumers" or "deps" or "uses" or "layout" or "check" or "api" || verb is "pull" or "search" && args.Length > 1 && !args[1].StartsWith("--");
        string[] allowed = verb switch
        {
            "apps" => ["--filter", "--limit"],
            "modules" => ["--app", "--filter", "--limit"],
            "versions" => ["--limit"],
            "consumers" => ["--element", "--kind", "--limit"],
            "search" => ["--producer", "--kind", "--limit"],
            "deps" or "api" => [],
            "status" => [],
            "uses" => ["--producer", "--kind", "--project"],
            "layout" => ["--flows"],
            "check" => ["--keys"],
            "changes" => ["--since", "--app", "--limit"],
            _ => takesName ? ["--version", "--out"] : ["--app", "--out", "--version"],
        };
        var i = 1;
        string? positional = null;
        if (takesName)
        {
            if (i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--"))
                throw new BridgeError($"{verb} needs {(verb is "deps" or "api" ? "the application's name" : verb == "uses" ? "an element's name (several: comma-separated)" : "the module's name")}. " + Usage);
            positional = args[i++];
        }
        var options = new Dictionary<string, string>();
        var flags = new HashSet<string>();
        while (i < args.Length)
        {
            var option = args[i++];
            if (verb == "pull" && !takesName && option == "--all" && flags.Add(option)) continue;
            // --refresh: the lists fetched again now, not what oml studio keeps (up to 5 minutes old).
            if (verb != "pull" && option == "--refresh" && flags.Add(option)) continue;
            // uses: references only, no usage count (the quick answer).
            if (verb == "uses" && option == "--no-count" && flags.Add(option)) continue;
            if (verb == "check" && option == "--cached" && flags.Add(option)) continue;
            if (!allowed.Contains(option) || options.ContainsKey(option)) throw new BridgeError($"Unknown or repeated option {option}.{(allowed.Contains(option) ? "" : CliUsage.ClosestIn(allowed, option) is { } near ? $" Did you mean {near}?" : $" {verb} takes {(allowed.Length == 0 ? "no option" : string.Join(", ", allowed))}.")} " + Usage);
            if (i == args.Length || string.IsNullOrWhiteSpace(args[i]) || args[i].StartsWith("--")) throw new BridgeError($"{option} needs a value. " + Usage);
            options[option] = args[i++];
        }
        if (verb == "consumers" && options.ContainsKey("--kind") && !options.ContainsKey("--element")) throw new BridgeError("--kind goes with --element <Name>. " + Usage);
        if (verb == "search" && positional is null && !options.ContainsKey("--producer") && !options.ContainsKey("--kind"))
            throw new BridgeError("search needs the text to search for, --producer <Module> or --kind <Kind>. " + Usage);
        if (verb == "pull")
        {
            if (!takesName && flags.Contains("--all") == options.ContainsKey("--app")) throw new BridgeError("pull takes a module name, --app <Name>[,<Name>...] or --all. " + Usage);
            if (!options.ContainsKey("--out")) throw new BridgeError((takesName ? "pull needs --out <file.oml>. " : "pull --app or --all needs --out <folder>. ") + Usage);
            // Refused before any call to oml studio.
            var isFile = options["--out"].EndsWith(".oml", StringComparison.OrdinalIgnoreCase);
            if (takesName && !isFile) throw new BridgeError("--out must be an .oml file (pull --app or --all takes a folder).");
            if (!takesName && isFile) throw new BridgeError("With --app or --all, --out is a folder: each module goes to <folder>/<App>/<Module>.oml.");
            VersionArg(options.GetValueOrDefault("--version"), allowNumber: takesName);
        }
        if (options.GetValueOrDefault("--limit") is { } limit && !(int.TryParse(limit, out var n) && n is >= 1 and <= MaxLimit))
            throw new BridgeError($"--limit takes a number from 1 to {MaxLimit}.");
        return (verb, positional, options, flags);
    }

    // The matching oml server command when oml studio is not there, commands.server is on and its settings are set.
    static string? ServerInstead(string[] args)
    {
        if (!ProjectConfig.ConcernOf(["studio", .. args]).AllOn("commands.server")) return null;
        if (ProjectConfig.ServerHostHere() is not { Length: > 0 } || ServerApi.Variable("OML_SERVER_USER") is null || ServerApi.Variable("OML_SERVER_PASSWORD") is null) return null;
        return args.FirstOrDefault() switch
        {
            "modules" => "oml server modules" + (Array.IndexOf(args, "--app") is var a and >= 0 && a + 1 < args.Length ? $" --app {Quote(args[a + 1])}" : ""),
            "versions" when args.Length > 1 => $"oml server versions {Quote(args[1])}",
            "pull" when args.Length > 1 && !args[1].StartsWith("--") => "oml server " + string.Join(" ", args.Where(x => x != "latest" && x != "published").Select(Quote)),
            "pull" => "oml server pull --app <Name> --out <folder> (one application at a time)",
            _ => null,
        };
    }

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
          : value.TryGetValue<string>(out var s) && int.TryParse(s, out var p) ? p : null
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
            // How old the list oml studio answered from is (null there: fetched by this call, so 0).
            if (holder is JsonObject h && h.Any(p => p.Key.Equals("CacheAgeSeconds", StringComparison.OrdinalIgnoreCase))) page.CacheAge = Int(Prop(h, "CacheAgeSeconds")) ?? 0;
            return page;
        }

        public int? CacheAge;

        public JsonObject Header(int returned)
        {
            var o = new JsonObject { ["environment"] = Host, ["total"] = Total ?? returned, ["returned"] = returned };
            if (CacheAge is { } age) o["cacheAgeSeconds"] = age;
            return o;
        }

        // The next command: more to see (raise --limit, or narrow), else what to do with the list.
        public string More(int limit, string? narrow, string then)
        {
            if (Total is not { } t || t <= Items.Length) return then;
            var how = new List<string>();
            if (limit < MaxLimit) how.Add($"raise --limit (up to {MaxLimit})");
            if (narrow is not null) how.Add(narrow);
            return $"{t - Items.Length} more: " + (how.Count > 0 ? string.Join(", or ", how) : "oml studio answers at most " + MaxLimit + " rows") + ". Then: " + then;
        }
    }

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

        Client(string home, string url, string token)
        {
            Home = home;
            Url = url;
            this.token = token;
            http = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseProxy = false }) { Timeout = TimeSpan.FromSeconds(600) };
        }

        public void Dispose() => http.Dispose();

        // oml's data folder for oml studio: OML_STUDIO_HOME, else %LOCALAPPDATA%\oml-cli\studio (token, config.json, studio.log, downloads).
        public static string HomeFolder() => Environment.GetEnvironmentVariable("OML_STUDIO_HOME") is { Length: > 0 } h ? Path.GetFullPath(h)
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "oml-cli", "studio");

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
            return new Client(home, $"http://127.0.0.1:{port}/mcp", token);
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
        // named. With --refresh, refresh: true goes to a tool that takes it.
        public JsonNode? Call(string verb, string tool, JsonObject arguments, string? next = null)
        {
            if (Refresh && tool != "status" && !arguments.ContainsKey("refresh") && !arguments.ContainsKey("job") && Takes(tool, "refresh")) arguments["refresh"] = true;
            JsonNode? result;
            try { result = Rpc("tools/call", new JsonObject { ["name"] = tool, ["arguments"] = arguments }); }
            catch (RpcError e) when (e.Code is -32602 or -32601 && !ToolNames().Contains(tool))
            {
                throw new BridgeError($"oml studio in Service Studio has no tool {tool}, which oml studio {verb} needs: it is older than this oml. Close Service Studio and start it again with oml studio start.") { MissingTool = tool, Next = "oml studio start" };
            }
            catch (RpcError e) { throw new BridgeError($"oml studio refused {tool}: {e.Message}") { Next = next }; }
            var text = string.Join("\n", (Prop(result, "content") as JsonArray)?.Where(c => Text(c, "type") == "text").Select(c => Text(c, "text")) ?? []);
            if (Prop(result, "isError") is JsonValue v && v.TryGetValue<bool>(out var isError) && isError)
                throw new BridgeError(text.Length > 0 ? text : $"oml studio's {tool} failed without a message.") { Next = next };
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
                    ["protocolVersion"] = "2025-06-18", ["capabilities"] = new JsonObject(),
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
                throw new BridgeError($"oml studio on {Url} refused the token in {Path.Combine(Home, "token")}: that Service Studio was started with another token (or another data folder, OML_STUDIO_HOME). Close Service Studio and start it again with oml studio start.") { NotRunning = true, Next = "oml studio start" };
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
            if (mediaType == "text/event-stream" || text.TrimStart().StartsWith("event:") || text.TrimStart().StartsWith("data:"))
            {
                JsonNode? last = null;
                var data = new StringBuilder();
                foreach (var raw in (text + "\n\n").Split('\n'))
                {
                    var line = raw.TrimEnd('\r');
                    if (line.StartsWith("data:")) { data.Append(line[5..].TrimStart()); continue; }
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
