using System.Text.Json.Nodes;

namespace OmlCli.Studio;

static partial class StudioBridge
{
    // deps <App>: the applications it depends on, as the server lists them (getApplicationDependencies, which has no
    // limit:
    // --limit keeps the first N here and says how many more). The server leaves out system applications (Users, System
    // Components): the note says so, and the list stays as the server gives it.
    static (JsonObject, int) Deps(Client client, string app, int? limit)
    {
        JsonNode? result;
        try
        {
            result =
                client.Call("deps", "getApplicationDependencies", Args(("application", app)), next: "oml studio apps");
        }
        catch (BridgeError e) when (IsNoSuchApp(e))
        {
            throw UnknownAppFor(client, app, e, close => $"oml studio deps {Quote(close)}");
        }
        var page = Page.Of(result);
        // The pull list in next names every dependency, also those --limit leaves out of dependsOn (the server gives
        // them all).
        var everyName = page.Items.Select(x => Text(x, "Name")).Where(n => n.Length > 0).ToArray();
        if (limit is { } n) page.Items = page.Items.Take(n).ToArray();
        var name = AppName(client, app) ?? app;   // the environment's spelling
        var rows =
            page.Items.Select(
                x =>
                    (JsonNode)Row(
                        ("name", Text(x, "Name")),
                        ("kind", Text(x, "ApplicationKind")),
                        ("key", Text(x, "Key")))).ToArray();
        var o = page.Header(rows.Length);
        o["application"] = name;
        o["dependsOn"] = new JsonArray(rows);
        o["note"] =
            "The applications the server lists for it, as it gives them: it leaves out system applications (such as Users and System Components) "
            + "that its modules may reference, so the pull list in next misses those too. oml inspect <module.oml> lists every reference of a module; "
            + "oml studio pull --app <Name> pulls such an application by its name.";
        var pull =
            "oml studio pull --app " + Quote(string.Join(",", new[] { name }.Concat(everyName))) + " --out <folder>";
        o["next"] =
            page.More(
                limit,
                null,
                rows.Length < everyName.Length
                    ? $"{pull} (the application and all {everyName.Length} dependencies, also those --limit left out above)" : pull);
        return (o, 0);
    }

    // The add-on's refusal of an application name the environment does not have ("No application named X"), as deps and
    // api get it.
    static bool IsNoSuchApp(BridgeError e) =>
        !e.NotRunning && e.MissingTool is null && e.Message.Contains("No application named", StringComparison.Ordinal);

    // That refusal with what modules --app adds: the closest names, or every application when none is close; next runs
    // the same verb on the closest name (an --filter of the misspelt name finds nothing). The add-on's message stays
    // whole in front. When the application list cannot be read, or has the name after all, the add-on's error stands
    // with the list as the step.
    static BridgeError UnknownAppFor(Client client, string app, BridgeError e, Func<string, string> retry)
    {
        try
        {
            var (real, names) = FindApp(client, app);
            if (real is null)
            {
                var close = Closest(app, names);
                var message = e.Message.TrimEnd();
                message +=
                    (message.EndsWith('.') ? " " : ". ")
                    + (close.Length > 0 ? $"Closest: {string.Join(", ", close)}."
                    : $"Applications: {string.Join(", ", names.Order(StringComparer.OrdinalIgnoreCase))}.");
                return new BridgeError(message) { Next = close.Length > 0 ? retry(close[0]) : "oml studio apps" };
            }
        }
        catch (BridgeError other) when (!other.NotRunning) { }   // the application list cannot be read: the add-on's error stands
        return new BridgeError(e.Message) { Next = "oml studio apps lists the applications' names." };
    }

    // The add-on's refusal of a module name the environment does not have ("No module named X."), as versions and
    // consumers get it, with the closest names from the module list; next runs the same verb on the closest name, else
    // lists the modules (a
    // --filter of the misspelt name finds nothing). The add-on's message stays whole in front.
    static BridgeError UnknownModuleFor(Client client, string module, BridgeError e, Func<string, string> retry)
    {
        // Service Center's own module: the server's module list never has it (versions and consumers cannot find it),
        // oml knows why.
        if (IsServiceCenterModule(module))
            return new BridgeError(
                e.Message.TrimEnd() + (e.Message.TrimEnd().EndsWith('.') ? " " : ". ") + ServiceCenterNote)
            {
                Next = "oml studio api \"Service Center\""
            };
        string[] close = [];
        try
        {
            var page = Page.Of(client.Call("modules", "listModules", Args()));
            var names = NamesOf(page);
            if (!names.Contains(module, StringComparer.OrdinalIgnoreCase))
                names = NamesOf(FetchedNow(client, "modules", "listModules", page));
            close = Closest(module, names).Where(n => !n.Equals(module, StringComparison.OrdinalIgnoreCase)).ToArray();
        }
        catch (BridgeError other) when (!other.NotRunning) { }   // the module list cannot be read: no closest names, the next lists the modules
        var message = e.Message.TrimEnd();
        // The add-on's own "Close matches" (names that contain the word) gives way to the ranked list, so the message
        // and next agree.
        if (close.Length > 0) message = CloseMatches().Replace(message, "").TrimEnd();
        if (close.Length > 0 && !message.Contains("Closest", StringComparison.Ordinal))
            message += (message.EndsWith('.') ? " " : ". ") + $"Closest: {string.Join(", ", close)}.";
        return new BridgeError(message)
        {
            Next =
                close.Length > 0 ? retry(close[0])
                : "oml studio modules lists every module's name (--filter <text> keeps the names that contain the text)."
        };
    }

    // The names close to a word, every one of them, closest first: a near spelling (at most a third of the word's
    // letters changed, at least 2), by edit distance; then a name that contains the word; then a name the word
    // contains, each by how many letters they differ in length. So a short name inside a misspelt one (OML in
    // oml222thme) never comes before the near spelling (Oml222Theme), and a next that runs the first name asks about
    // the right one. Ties: the longer shared start, then the name. A name equal to the word (in any case) is first;
    // callers that look for another name leave it out.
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
                var tier =
                    d <= near ? 0 : l.Contains(w, StringComparison.Ordinal) ? 1
                    : w.Contains(l, StringComparison.Ordinal) ? 2 : 3;
                var shared = 0;
                while (shared < w.Length && shared < l.Length && w[shared] == l[shared]) shared++;
                return (Name: n, Tier: tier, Score: tier == 0 ? d : Math.Abs(l.Length - w.Length), Shared: shared);
            })
            .Where(x => x.Tier < 3)
            .OrderBy(x => x.Tier).ThenBy(x => x.Score).ThenByDescending(x => x.Shared)
                .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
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
    static readonly System.Text.RegularExpressions.Regex CloseMatchesSentence =
        new(@"\s*Close matches: ([^.]*)\.", System.Text.RegularExpressions.RegexOptions.CultureInvariant);
    static System.Text.RegularExpressions.Regex CloseMatches() => CloseMatchesSentence;

    // The add-on's messages are written for its MCP clients and name its tools; a person or agent at oml's command line
    // runs oml commands. Each sentence that names a tool is said as the oml command that does the same (the add-on's
    // own words for MCP clients stay as they are), and the add-on's "Close matches" list is put in the closest-first
    // order of Closest, so the first name is the likeliest one, as in oml's own messages.
    static readonly (string Tool, string Oml)[] AddinWords =
    [
        (
            "Service Studio's listOpenModules gives the current ones.",
            "the module's name works instead (oml studio tabs lists the open modules by name)."),
        ("Service Studio's listOpenModules lists it", "oml studio tabs lists it"),
        (" listModules lists the modules there.", " oml studio modules lists the modules there."),
        (" listModules lists them.", " oml studio modules lists them."),
        (
            "check its application (listModules) and moveModule it there",
            "check its application (oml studio modules) and move it there in Service Studio"),
        ("Call closeModule on ", "Run oml studio close "),
        // An element no module exposes (the add-on words it for each caller, its MCP tools by name): oml's commands
        // instead. oml has no way to ask about a part, so that clause goes.
        (
            "searchPublicElements (oml studio search) finds names that are close.",
            "oml studio search finds names that are close."),
        ("searchPublicElements finds names that are close.", "oml studio search finds names that are close."),
        ("; getElementConsumers takes the entity as element and the record, attribute or action as part).", ")."),
        (
            "the server's module-level consumer list (getConsumers) has none",
            "the server's module-level consumer list (oml studio consumers <Module>) has none"),
        (
            "Call getElementConsumers with element (and part) to search again.",
            "Run the same oml studio command again to search again."),
        (
            "as getElementConsumers gives them for one element",
            "as oml studio consumers <Producer> --element <Name> gives them for one element"),
        ("as getConsumers gives them for one module", "as oml studio consumers <Module> gives them for one module"),
        // layout (an add-on before 2.4.0): its refusal of a --flows name and its sizeNote named its tools.
        ("as getFlowLayout's Path gives them (\"/Customer_CreateOrUpdate\")", "as each flow's path gives them"),
        ("the way layoutFlows places it", "the way a layout places it"),
    ];

    internal static string UserWords(string message)
    {
        foreach (var (tool, oml) in AddinWords) message = message.Replace(tool, oml, StringComparison.Ordinal);
        if (System.Text.RegularExpressions.Regex.Match(
            message, @"No module named (.+?)(?: on [^:]+)?[.:]") is { Success: true } named)
            message = CloseMatches().Replace(message, m =>
            {
                var listed =
                    m.Groups[1].Value.Split(
                        ',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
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
        if (!names.Contains(app, StringComparer.OrdinalIgnoreCase))
            names = NamesOf(FetchedNow(client, "apps", "listApplications", page));
        return (names.FirstOrDefault(n => n.Equals(app, StringComparison.OrdinalIgnoreCase)), names);
    }

    static string[] NamesOf(Page page) => page.Items.Select(x => Text(x, "Name")).Where(n => n.Length > 0).ToArray();

    // A whole list (limit MaxLimit) that oml studio answered from what it keeps (CacheAge above 0) may predate a module
    // or application created since: before a name is called missing, it is read again, fetched now. The same page when
    // it was fetched just now, or when this oml studio takes no refresh.
    static Page FetchedNow(Client client, string verb, string tool, Page kept) =>
        kept.CacheAge is > 0 && client.Takes(tool, "refresh")
            ? Page.Of(client.Call(verb, tool, Args(("refresh", true)))) : kept;

    // The same, or null when it cannot be read (an answer that only echoes the name).
    static string? AppName(Client client, string app)
    {
        try { return FindApp(client, app).Name; }
        catch (BridgeError e) when (!e.NotRunning) { return null; }
    }

    // api <App>: what the application exposes (the public elements of each module), who uses it (consumedBy), what it
    // uses (consumes) and its live address, as the server describes them (getApplicationApi). A part the server did not
    // answer is named under problems. notes says once what the elements lack (descriptions the environment has none of,
    // kinds not known). An older oml studio's Consumes (no ConsumedBy, no ConsumesSource) lists who uses the
    // application, not what it uses: it is left out with a Consumes problem, never shown as consumes.
    static (JsonObject, int) Api(Client client, string app)
    {
        JsonNode? result;
        try { result = client.Call("api", "getApplicationApi", Args(("application", app)), next: "oml studio apps"); }
        catch (BridgeError e) when (IsNoSuchApp(e))
        {
            throw UnknownAppFor(client, app, e, close => $"oml studio api {Quote(close)}");
        }
        var r = Page.ResultOf(result);
        static JsonArray Elements(JsonNode? elements) => new(((elements as JsonArray) ?? []).Select(e => (JsonNode)Row(
            ("name", Text(e, "Name")), ("kind", Text(e, "Kind")), ("description", Text(e, "Description")))).ToArray());
        // consumingModules: how many of the server's rows (one per consuming module) were merged into this one;
        // shownAs: the name the platform shows for it ((System) for ServiceCenter).
        static JsonArray Modules(JsonNode? api) =>
            new(((Prop(api, "Modules") as JsonArray) ?? []).Select(m => (JsonNode)Row(
            ("module", Text(m, "Module")), ("key", Text(m, "Key")), ("kind", Text(m, "Kind")), (
                "shownAs", Text(m, "ShownAs")),
            ("consumingModules", Int(Prop(m, "ConsumingModules"))), ("elements", Elements(Prop(m, "PublicElements")))))
                .ToArray());
        static JsonNode? True(JsonNode? api, string field) =>
            Prop(api, field) is JsonValue v && v.TryGetValue<bool>(out var b) && b ? true : null;
        // A row only the dependency graph (fromDependencies) or Studio's module consumers (fromModuleConsumers, for a
        // system application) name has no modules: elementDetail says why, and an empty list would read as "uses
        // nothing". listed: false marks a consumer the environment's application list lacks.
        static JsonNode? ModulesOf(JsonNode? api) =>
            Prop(api, "Modules") is null
            && (True(api, "FromDependencies") ?? True(api, "FromModuleConsumers")) is not null ? null : Modules(api);
        static JsonNode? Unlisted(JsonNode? api) =>
            Prop(api, "Listed") is JsonValue v && v.TryGetValue<bool>(out var b) && !b ? false : null;
        static JsonNode Contract(JsonNode? api) =>
            Row(
                ("application", Text(api, "Name")),
                ("kind", Text(api, "ApplicationKind")),
                ("apiHash", Text(api, "APIHash")),
            ("hasLocalChanges", True(api, "HasLocalChanges")), ("modules", Modules(api)));
        // consumedBy: each application that uses this one (its name, kind and API hash), with this application's
        // modules and the elements it uses.
        static JsonNode User(JsonNode? api) =>
            Row(
                ("consumer", Text(api, "Consumer") is { Length: > 0 } c ? c : Text(api, "Name")),
                ("kind", Text(api, "ApplicationKind")),
            ("apiHash", Text(api, "APIHash")), ("inApplication", True(api, "InApplication")), ("listed", Unlisted(api)),
            ("fromDependencies", True(api, "FromDependencies")), (
                "fromModuleConsumers",
                True(api, "FromModuleConsumers")), ("elementDetail", Text(api, "ElementDetail")), (
                    "modules", ModulesOf(api)));
        // consumes: each application this one uses, with its modules and the elements of them this one uses.
        static JsonNode Used(JsonNode? api) =>
            Row(
                ("producer", Text(api, "Producer") is { Length: > 0 } p ? p : Text(api, "Name")),
                ("kind", Text(api, "ApplicationKind")),
            ("fromDependencies", True(api, "FromDependencies")), ("elementDetail", Text(api, "ElementDetail")), (
                "modules", ModulesOf(api)));
        var details = Prop(r, "Details");
        var name = Text(r, "Application") is { Length: > 0 } real ? real : app;   // the environment's spelling
        var o = new JsonObject { ["environment"] = Page.HostOf(result), ["application"] = name };
        var problems =
            new JsonArray(
                ((Prop(r, "Problems") as JsonArray) ?? [])
                    .Select(p => (JsonNode)Row(("part", Text(p, "Part")), ("reason", Text(p, "Reason")))).ToArray());
        // The live address as oml studio builds it (Service Studio's Open in Browser: the application's prefix, else
        // its front-office module), with where it came from; else the note why there is none; else oml studio's Url
        // problem.
        var url =
            Text(r, "Url") is { Length: > 0 } u ? u : Text(details, "ApplicationUrl") is { Length: > 0 } du ? du : null;
        if (url is not null)
        {
            o["url"] = url;
            o["urlSource"] =
                Text(r, "UrlSource") is { Length: > 0 } source ? source : Text(r, "Url").Length > 0 ? null
                : "the details' ApplicationUrl";
        }
        else if (Text(r, "UrlNote") is { Length: > 0 } note) o["urlNote"] = note;
        else if (!problems.Any(p => Text(p, "part").Equals("Url", StringComparison.OrdinalIgnoreCase)))
            problems.Add(
                Row(
                    ("part", "Url"),
                    (
                        "reason",
                        "The answer gives no address and no reason why: this oml studio is older than this oml (oml studio start runs the one this oml ships).")));
        if (details is not null)
            o["details"] =
                Row(
                    ("kind", Text(details, "ApplicationKind")),
                    ("description", Text(details, "Description")),
                    ("revision", Int(Prop(details, "Revision"))),
                ("isolated", True(details, "IsIsolated")),
                ("url", Text(details, "ApplicationUrl")), (
                    "frontOfficeModule",
                    Text(details, "FrontOfficeESpaceName")), (
                        "backOfficeModule", Text(details, "BackOfficeESpaceName")),
                (
                    "modules",
                    new JsonArray(
                        ((Prop(details, "Modules") as JsonArray) ?? []).Select(x => (JsonNode)ModuleRow(x))
                            .ToArray())));
        // A part that was not answered is left out (it is under problems): an empty list would read as "none".
        if (Prop(r, "Exposes") is JsonObject exposes) o["exposes"] = Contract(exposes);
        if (Prop(r, "ConsumedBy") is JsonArray users)
        {
            o["consumedBy"] = new JsonArray(users.Select(User).ToArray());
            if (Text(r, "ConsumedBySource") is { Length: > 0 } from) o["consumedBySource"] = from;
        }
        if (Prop(r, "Consumes") is JsonArray consumed && Prop(r, "ConsumedBy") is null
            && Text(r, "ConsumesSource").Length == 0)
            problems.Add(
                Row(
                    ("part", "Consumes"),
                    ("reason",
                        "oml studio is older than this oml: restart Service Studio with oml studio start. Its Consumes lists the applications "
                + $"that use {name}, not the ones it uses, so it is left out here.")));
        else if (Prop(r, "Consumes") is JsonArray used)
        {
            o["consumes"] = new JsonArray(used.Select(Used).ToArray());
            if (Text(r, "ConsumesSource") is { Length: > 0 } how) o["consumesSource"] = how;
        }
        var notes =
            ((Prop(r, "Notes") as JsonArray) ?? [])
                .Select(n => n is JsonValue v && v.TryGetValue<string>(out var t) ? t : "").Where(t => t.Length > 0)
                .ToArray();
        if (notes.Length > 0) o["notes"] = new JsonArray(notes.Select(t => (JsonNode)JsonValue.Create(t)!).ToArray());
        if (problems.Count > 0) o["problems"] = problems;
        o["next"] =
            problems.Count > 0 ? ApiProblemsNext(o, problems)
            : $"oml studio deps {Quote(name)}; oml studio consumers <Module> --element <Name>; oml studio changes --app {Quote(name)}";
        return (o, problems.Count > 0 ? 1 : 0);
    }

    // What api's problems mean for the answer: a part not answered is left out (never an empty list); a part present
    // under a problem (consumedBy whose graph asks failed, say) may lack what the reason names; names and descriptions
    // say so too.
    internal static string ApiProblemsNext(JsonObject answer, JsonArray problems)
    {
        string[] shown = ["url", "details", "exposes", "consumedBy", "consumes"];
        var parts =
            problems.Select(p => Text(p, "part")).Where(p => p.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        static string Key(string part) => char.ToLowerInvariant(part[0]) + part[1..];
        var leftOut = parts.Where(p => shown.Contains(Key(p)) && answer[Key(p)] is null).Select(Key).ToList();
        var partial = parts.Where(p => shown.Contains(Key(p)) && answer[Key(p)] is not null).Select(Key).ToList();
        var other = parts.Where(p => !shown.Contains(Key(p))).ToList();
        var said = new List<string>();
        if (leftOut.Count > 0)
            said.Add(
                $"{string.Join(", ", leftOut)} {(leftOut.Count == 1 ? "was" : "were")} not answered and {(leftOut.Count == 1 ? "is" : "are")} left out of this answer (never an empty list)");
        if (partial.Count > 0)
            said.Add(
                $"{string.Join(", ", partial)} {(partial.Count == 1 ? "is" : "are")} here but may lack what the reason names");
        if (other.Count > 0)
            said.Add($"{string.Join(", ", other)}: the reason says which names or descriptions are missing");
        return $"Under problems: {string.Join("; ", said)}. Each reason says why and how to ask again; every part no problem names is complete.";
    }

    // changes [--since <date>] [--app <Name>] [--limit N]: what was published since the date (default: the last 7
    // days), newest first, as the server lists commits; --app keeps one application's modules. --limit keeps the newest
    // N and says so. appChecked: the caller checked app already (watch, on the module list it just fetched), so the
    // kept application list, which can predate an application created since, does not check it again.
    // The server's commits (ListCommits) carry no application: each row's application comes from the module list (by
    // module key, else name), the one the caller just fetched (moduleList, watch) or listModules (what oml studio
    // keeps). A row that has an application of its own keeps it. A row whose module the list does not have (deleted
    // since, or past a list cut short) has no application: --app cannot place it, and the answer says how many there
    // are, never "in other applications". A module list that could not be read (listModules here; oml studio's own
    // ApplicationsNote, or an older one's Applications problem, only says why it left rows without an application,
    // which are placed here) leaves rows without an application: without --app that is applicationNote (the changes are
    // whole, exit 0); with --app it is an Applications problem (exit 1), since --app may leave some of the
    // application's changes out.
    static (JsonObject, int) Changes(
        Client client,
        string? since,
        string? app,
        int? limit,
        bool appChecked = false,
        JsonNode[]? moduleList = null,
        bool moduleListWhole = true)
    {
        var date = since is null ? DateTime.Now.Date.AddDays(-7) : ParseSince(since);
        var text = date.ToString("s", System.Globalization.CultureInfo.InvariantCulture);
        // --app: an application the environment does not have is an error (exit 2, as modules --app), not an empty
        // window.
        string? appName = appChecked ? app : null;
        if (app is not null && !appChecked)
        {
            var (real, names) = FindApp(client, app);
            appName =
                real
                ?? throw UnknownApp(
                    names,
                    app,
                    c =>
                        $"oml studio changes --app {Quote(c)}" + (since is not null ? $" --since {Quote(since)}" : "")
                        + (limit is not null ? $" --limit {limit}" : ""));
        }
        var result = client.Call("changes", "listChanges", Args(("since", text)), next: "oml studio modules");
        var r = Page.ResultOf(result);
        var every = Page.Of(Prop(r, "Changes")).Items.OfType<JsonNode>().ToArray();
        var ops = (Prop(r, "DeveloperOperations") as JsonArray)?.OfType<JsonNode>().ToArray() ?? [];
        // The add-on's word that its module list could not be read (ApplicationsNote; an older one's Applications
        // problem) is not passed on: each row it left without an application is placed here, from the caller's module
        // list or listModules, and what that read could not place is said below.
        var problems =
            new JsonArray(
                ((Prop(r, "Problems") as JsonArray) ?? []).OfType<JsonNode>()
                    .Where(p => !Text(p, "Part").Equals("Applications", StringComparison.OrdinalIgnoreCase))
            .Select(p => (JsonNode)Row(("part", Text(p, "Part")), ("reason", Text(p, "Reason")))).ToArray());
        // The application of each module the rows name, when a row has none of its own (or --app filters the
        // operations).
        var asked =
            every.Where(x => Text(x, "ApplicationName").Length == 0)
                .Select(x => (Key: Text(x, "Key"), Name: Text(x, "Name"))).ToList();
        if (appName is not null)
            asked.AddRange(
                ops.Where(x => Text(x, "ApplicationName").Length == 0)
                    .Select(x => (Key: "", Name: Text(x, "ESpaceName"))));
        var places = ModuleApplications(client, asked.ToArray(), moduleList, moduleListWhole, out var listProblem);
        string ApplicationOf(JsonNode x, string keyField, string nameField) =>
            Text(x, "ApplicationName") is { Length: > 0 } own ? own
            : places.GetValueOrDefault("key:" + Text(x, keyField))
                ?? places.GetValueOrDefault("name:" + Text(x, nameField)) ?? "";
        var applications =
            every.ToDictionary<JsonNode, JsonNode, string>(
                x => x, x => ApplicationOf(x, "Key", "Name"), ReferenceEqualityComparer.Instance);
        var all =
            every.Where(x => appName is null || applications[x].Equals(appName, StringComparison.OrdinalIgnoreCase))
                .ToArray();
        var unplaced = every.Where(x => applications[x].Length == 0).ToArray();
        var elsewhere = every.Length - all.Length - (appName is null ? 0 : unplaced.Length);
        var shown = limit is { } n ? all.Take(n).ToArray() : all;
        var rows =
            shown.Select(
                x =>
                    (JsonNode)Row(
                        ("module", Text(x, "Name")),
                        ("application", applications[x]),
                        ("version", Int(Prop(x, "Version"))),
            ("by", Text(x, "UploaderUsername")), ("byName", Text(x, "UploaderName")), ("at", Text(x, "UploadDate")), (
                "comment", Text(x, "CommitMessage")))).ToArray();
        var o = new JsonObject { ["environment"] = Page.HostOf(result), ["since"] = text };
        if (appName is not null) o["application"] = appName;
        o["source"] = Text(r, "Source");
        o["total"] = all.Length;
        o["returned"] = rows.Length;
        if (rows.Length < all.Length)
            o["note"] = $"The newest {rows.Length} of {all.Length}: raise --limit, or leave it out for all.";
        // Rows whose application is not known: listed (without --app) or left out (with it), named either way.
        var unplacedNames =
            unplaced.Select(x => Text(x, "Name")).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase).ToArray();
        // The module list could not be read: a note without --app (the changes are whole), a problem with it (below).
        var changesCount = $"{unplaced.Length} change{(unplaced.Length == 1 ? "" : "s")}";
        var unreadList =
            listProblem is null ? null
            : $"{listProblem} so the application of {changesCount} is not known (the changes themselves are whole).";
        if (unplaced.Length > 0 && unreadList is not null && appName is null)
            o["applicationNote"] = unreadList;
        else if (unplaced.Length > 0 && unreadList is null)
            o["applicationNote"] =
                $"{unplaced.Length} change{(unplaced.Length == 1 ? " has" : "s have")} no application: {(unplacedNames.Length == 0 ? "the rows name no module" : $"the environment's module list has no module {string.Join(", ", unplacedNames)}")} "
                + (moduleListWhole ? "(deleted or renamed since)"
                    : "(deleted or renamed since, or past the module list, which was cut short)")
                + (appName is null ? "."
                    : $", so --app {Quote(appName)} cannot say whether {(unplaced.Length == 1 ? "it was" : "they were")} in it; {(unplaced.Length == 1 ? "it is" : "they are")} left out (oml studio changes without --app lists {(unplaced.Length == 1 ? "it" : "them")}).");
        o["changes"] = new JsonArray(rows);
        // The operations of the application's modules only, with --app (the operation's own ApplicationName, else
        // ESpaceName against the module list).
        var shownOps =
            appName is null ? ops
            : ops.Where(
                x =>
                    (Text(x, "ApplicationName") is { Length: > 0 } own ? own
                    : places.GetValueOrDefault("name:" + Text(x, "ESpaceName")) ?? "")
                        .Equals(appName, StringComparison.OrdinalIgnoreCase)).ToArray();
        if (shownOps.Length > 0)
            o["operations"] =
                new JsonArray(
                    shownOps.Select(
                        x =>
                            (JsonNode)Row(
                                ("developer", Text(x, "DeveloperUsername")),
                                ("module", Text(x, "ESpaceName")))).ToArray());
        // The module list could not be read and --app filters by application: a part not answered (exit 1). Without
        // --app it is applicationNote above.
        if (unreadList is not null && unplaced.Length > 0 && appName is not null)
            problems.Add(
                Row(
                    ("part", "Applications"),
                    (
                        "reason",
                        $"{unreadList.TrimEnd()} --app {Quote(appName)} leaves out the {changesCount} without an application, and some of them may be its.")));
        if (problems.Count > 0) o["problems"] = problems;
        var counts = new List<string>();
        if (elsewhere > 0) counts.Add($"{elsewhere} change{(elsewhere == 1 ? "" : "s")} in other applications");
        if (unplaced.Length > 0) counts.Add($"{unplaced.Length} whose application is not known");
        var then =
            all.Length > 0
            ? "oml studio versions <Module>; oml studio pull <Module> --out <file.oml>; oml watch (download what changed, then check and review it)"
            : appName is null ? "Nothing was published since then: try an earlier --since."
            : $"Nothing in application '{appName}' was published since then"
                + (counts.Count > 0 ? $" ({string.Join("; ", counts)})" : "") + ": try an earlier --since"
                + (unplaced.Length > 0
                    ? ", or oml studio changes without --app to see the changes whose application is not known." : ".");
        // As api: a part under problems was not answered (exit 1), and next says so first.
        o["next"] =
            problems.Count > 0
            ? $"A part under problems was not answered: the reason says why, and source says where the list of changes comes from. Then: {then}" : then;
        return (o, problems.Count > 0 ? 1 : 0);
    }

    // The application of each module asked about, by "key:<key>" and "name:<name>" (names in any case): from moduleList
    // when the caller has one, else listModules (what oml studio keeps; fetched now when a name is missing from a kept
    // list). Problem: why the list could not be read (null when it was, or nothing was asked).
    static Dictionary<string, string> ModuleApplications(
        Client client,
        (string Key, string Name)[] wanted,
        JsonNode[]? moduleList,
        bool moduleListWhole,
        out string? problem)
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
        bool Placed() =>
            wanted.All(
                w =>
                    w.Key.Length > 0 && map.ContainsKey("key:" + w.Key) || w.Name.Length > 0
                    && map.ContainsKey("name:" + w.Name) || w.Key.Length == 0 && w.Name.Length == 0);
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
        catch (BridgeError e) when (!e.NotRunning)
        {
            if (moduleList is null)
                problem = $"The module list, which gives each change's application, could not be read ({e.Message}),";
        }
        return map;
    }

    internal static DateTime ParseSince(string since) =>
        DateTime.TryParse(
            since,
            System.Globalization.CultureInfo.InvariantCulture,
            System.Globalization.DateTimeStyles.AssumeLocal,
            out var d) ? d
            : throw new BridgeError("--since takes a date such as 2026-12-01 or 2026-12-01T08:00.");
}
