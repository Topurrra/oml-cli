using System.Text.Json.Nodes;
using OmlCli.Shared.Terminal;

namespace OmlCli.Studio;

static partial class StudioBridge
{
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
        o["next"] =
            page.More(
                limit,
                "narrow with --filter <text>",
                "oml studio modules --app <Name>; oml studio deps <Name>; oml studio pull --app <Name> --out <folder>");
        return (o, 0);
    }

    static (JsonObject, int) Modules(Client client, string? app, string? filter, int? limit)
    {
        var page =
            Page.Of(
                client.Call(
                    "modules", "listModules", Args(("application", app), ("filter", filter), ("limit", limit))));
        var rows = page.Items.Select(x => (JsonNode)ModuleRow(x)).ToArray();
        string? appName = null;
        if (rows.Length == 0 && app is not null)
        {
            // Nothing listed: an application the environment does not have is an error (exit 2), and so is one with no
            // module at all; one whose modules --filter left out is an empty answer that says so.
            var (real, names) = FindApp(client, app);
            if (real is null)
                throw UnknownApp(
                    names,
                    app,
                    c =>
                        $"oml studio modules --app {Quote(c)}"
                        + (filter is not null ? $" --filter {Quote(filter)}" : ""));
            if (filter is null
                || Page.Of(client.Call("modules", "listModules", Args(("application", real), ("limit", 1)))).Items
                    .Length == 0)
                throw new BridgeError(
                    $"Application '{real}' has no modules{(IsServiceCenter(real) ? " in Service Studio's module list. " + ServiceCenterNote : ".")}")
                { Next = "oml studio apps --filter " + Quote(real) };
            appName = real;
        }
        var o = page.Header(rows.Length);
        if (appName is not null) o["application"] = appName;
        o["modules"] = new JsonArray(rows);
        if (IsServiceCenter(app) || rows.Any(r => IsServiceCenter(Text(r, "application")))
            || (app is null && FilterMatchesServiceCenter(filter))) o["serviceCenterNote"] = ServiceCenterNote;
        o["next"] = appName is not null
            ? $"No module of application '{appName}' matches '{filter}': oml studio modules --app {Quote(appName)} lists them all."
            : page.More(
                limit,
                "narrow with --app <Name> or --filter <text>",
                "oml studio versions <Module>; oml studio consumers <Module>; oml studio pull <Module> --out <file.oml>");
        return (o, 0);
    }

    // Service Studio's module list (GetModules, passed on unfiltered) comes from the server without Service Center's
    // own ServiceCenter module, the platform's (System) producer: apps and modules say so where Service Center is in
    // the answer.
    const string ServiceCenterNote =
        "Service Studio's module list (GetModules) comes from the server without Service Center's own ServiceCenter module (the platform's (System) producer), "
        + "so Service Center's modules here leave it out: oml studio api \"Service Center\" shows it.";

    static bool IsServiceCenter(string? application) =>
        string.Equals(application?.Trim(), "Service Center", StringComparison.OrdinalIgnoreCase);
    // Service Center's own module by name, or as oml inspect names the platform's producer.
    static bool IsServiceCenterModule(string? module) =>
        module?.Trim() is { } m
        && (m.Equals("ServiceCenter", StringComparison.OrdinalIgnoreCase)
        || m.Equals("(System)", StringComparison.OrdinalIgnoreCase));
    // A --filter that is after ServiceCenter (or names it): the list cannot have it, so the answer says why. A real
    // match: the name itself ("ServiceCenter", "(System)", "Service Center"), a filter that holds it, or a piece of it
    // that crosses from Service into Center ("viceCen", "ServiceC"); never a short or one-word filter ("e", "er",
    // "Service", "Center") that many other module names match too.
    internal static bool FilterMatchesServiceCenter(string? filter) => filter?.Trim() is { Length: > 0 } f
        && (IsServiceCenterModule(f) || IsServiceCenter(f)
            || f.Contains("ServiceCenter", StringComparison.OrdinalIgnoreCase)
            || f.Contains("Service Center", StringComparison.OrdinalIgnoreCase)
            || (f.Length >= 4 && "ServiceCenter".Contains(f, StringComparison.OrdinalIgnoreCase)
                && f.Contains("eC", StringComparison.OrdinalIgnoreCase)));

    // An extension's row has Kind "Extension" and a default ESpaceKind, so Kind decides for it.
    static bool IsExtension(JsonNode? module) =>
        Text(module, "Kind").Equals("Extension", StringComparison.OrdinalIgnoreCase);

    static JsonObject ModuleRow(JsonNode? x) => Row(
        ("name", Text(x, "Name")), (
            "kind",
            IsExtension(x) ? "Extension" : Text(x, "ESpaceKind") is { Length: > 0 } k ? k : Text(x, "Kind")), (
                "application", Text(x, "ApplicationName")),
        ("version", Int(Prop(x, "Version"))), ("uploadedBy", Text(x, "UploaderUsername")), (
            "uploadedDate", Text(x, "UploadDate")),
        ("active", Prop(x, "IsActive") is JsonValue v && v.TryGetValue<bool>(out var b) && !b ? false : null));

    static (JsonObject, int) Versions(Client client, string module, int? limit)
    {
        JsonNode? result;
        try
        {
            result =
                client.Call(
                    "versions",
                    "getModuleVersions",
                    Args(("module", module), ("limit", limit)),
                    next: "oml studio modules");
        }
        catch (BridgeError e) when (IsNoSuchModule(e))
        {
            throw UnknownModuleFor(client, module, e, close => $"oml studio versions {Quote(close)}");
        }
        var page = Page.Of(result);
        // A kept list misses a version published since (in Service Studio, outside oml). The module list knows the
        // latest version too (kept as well, but fetched separately): a higher one there means this list is stale, so it
        // is read again.
        if (page.CacheAge is > 0 && client.Takes("getModuleVersions", "refresh")
            && LatestListed(
                client,
                Text(Page.ResultOf(result), "Module") is { Length: > 0 } listedName ? listedName : module) is { } latest
            && latest > page.Items.Select(x => Int(Prop(x, "Version")) ?? 0).DefaultIfEmpty(0).Max())
            page =
                Page.Of(
                    result =
                        client.Call(
                            "versions",
                            "getModuleVersions",
                            Args(("module", module), ("limit", limit), ("refresh", true)),
                            next: "oml studio modules"));
        var published = Int(Prop(Page.ResultOf(result), "PublishedVersion"));
        var rows = page.Items.Select(x => (JsonNode)Row(
            ("version", Int(Prop(x, "Version"))), (
                "published", Prop(x, "Published") is JsonValue v && v.TryGetValue<bool>(out var b) && b ? true : null),
            ("uploadedBy", Text(x, "UploaderUsername")), ("uploadedDate", Text(x, "UploadDate")), (
                "comment", Text(x, "CommitMessage")))).ToArray();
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
                .Where(x => Text(x, "Name").Equals(module, StringComparison.OrdinalIgnoreCase))
                    .Select(x => Int(Prop(x, "Version"))).Max();
        }
        catch (BridgeError e) when (!e.NotRunning) { return null; }
    }

    // consumers = the modules that reference the module (or one public element of it): Service Studio's references, as
    // the server has them from the consumers' published versions. Where in them the element is used is oml map uses.
    static (JsonObject, int) Consumers(Client client, string module, string? element, string? kind, int? limit)
    {
        JsonNode? result;
        try
        {
            result = element is null
            ? client.Call(
                "consumers", "getConsumers", Args(("module", module), ("limit", limit)), next: "oml studio modules")
            : client.Call(
                "consumers",
                "getElementConsumers",
                Args(("element", element), ("producer", module), ("kind", kind), ("limit", limit)),
                next: $"oml studio search {Quote(element)} --producer {Quote(module)}");
        }
        catch (BridgeError e) when (element is null && IsNoSuchModule(e))
        {
            throw UnknownModuleFor(client, module, e, close => $"oml studio consumers {Quote(close)}");
        }
        var page = Page.Of(result);
        var rows =
            page.Items.Select(
                x =>
                    (JsonNode)Row(
                        ("name", Text(x, "Name")),
                        ("application", Text(x, "Application")),
                        ("key", Text(x, "Key")))).ToArray();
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
                o["next"] =
                    $"Run oml studio consumers {Quote(module)} again; oml studio modules --filter {Quote(module)} shows its kind.";
                return (o, 1);
            }
        }
        o["note"] =
            "References from the consumers' published versions, not uses: oml map uses <element> says where a flow calls it.";
        o["next"] =
            page.More(
                limit,
                null,
                "oml studio pull --app <Name> --out <folder>, then oml map build <project> --in <folder> and oml map uses <element>");
        return (o, 0);
    }

    static string NotCovered(string module) =>
        $"{module} is an extension: the server keeps no consumer list for extensions, so an empty list here does not mean that nothing references it; oml studio can't cover it.";
    const string NotCoveredNext =
        "Find its consumers in the module files: oml studio pull --all --out <folder>, then oml map build <project> --in <folder> and oml map uses <element>.";

    // A module's row in the environment's module list (names match in any case), or null when there is none or the list
    // could not be read.
    static JsonNode? ModuleRowOf(Client client, string module) => FindModuleRow(client, module).Row;

    // The same, and whether the list answered for it: Read is false when the list could not be read or was cut short
    // without the module, so a missing row there says nothing.
    // fresh: the list fetched from the server now, not the one oml studio keeps (up to minutes old), when oml studio
    // takes refresh.
    static (JsonNode? Row, bool Read) FindModuleRow(Client client, string module, bool fresh = false)
    {
        try
        {
            var page = Page.Of(client.Call("modules", "listModules", Args(("filter", module),
                ("refresh", fresh && client.Takes("listModules", "refresh") ? true : null))));
            var row =
                page.Items.FirstOrDefault(x => Text(x, "Name").Equals(module, StringComparison.OrdinalIgnoreCase));
            return (row, row is not null || (page.Total ?? page.Items.Length) <= page.Items.Length);
        }
        catch (BridgeError e) when (!e.NotRunning) { return (null, false); }
    }

    static string ExtensionUnknown(string module) =>
        $"No consumers, but whether {module} is an extension could not be checked (the module list could not be read): the server keeps no consumer list for an extension, so this empty list may not mean that nothing references it.";

    // The add-on's refusal for a module that is not open ("X isn't open in Service Studio ... Open it first"), and a
    // module given by name (not a tabId with '/', not a module key), as the add-on's own NotOpenOrMissing tells them
    // apart.
    static bool IsNotOpen(string message) =>
        message.Contains("isn't open", StringComparison.OrdinalIgnoreCase)
            || message.Contains("is not open", StringComparison.OrdinalIgnoreCase);
    static bool IsPlainName(string module) =>
        module.Trim() is { Length: > 0 } name && !name.Contains('/') && !Guid.TryParse(name, out _);

    // The add-on's refusal for a module name or key the environment has none of ("No module named X on host: there is
    // nothing to open"), and its error with the step to find the name: never to open a module that does not exist.
    static bool IsNoSuchModule(BridgeError e) =>
        !e.NotRunning && e.MissingTool is null && e.Message.Contains("No module named", StringComparison.Ordinal);
    // --filter matches names only: for a module key, the whole list (each row has its key with --details in pull's
    // listing).
    static BridgeError FindNameInstead(BridgeError e, string module) => new(e.Message)
    {
        Next =
            Guid.TryParse(module.Trim(), out _)
            ? "oml studio modules lists the modules' names; use the name instead of the key."
            : $"oml studio modules --filter {Quote(module)} finds the module's name."
    };

    // check of a module that is not open: when the environment has no module by that name either, the error says
    // so with the closest names, and the next step is to find the name, not to open it. Null when the module exists
    // (the add-on's own "isn't open" and its open step stand), or when the whole list could not be read (nothing to say
    // for sure).
    static BridgeError? NoSuchModule(Client client, string module)
    {
        Page page;
        string[] names;
        try
        {
            page = Page.Of(client.Call("modules", "listModules", Args()));
            if (!NamesOf(page).Contains(module, StringComparer.OrdinalIgnoreCase))
                page = FetchedNow(client, "modules", "listModules", page);
            names = NamesOf(page);
        }
        catch (BridgeError e) when (!e.NotRunning) { return null; }
        if (names.Contains(module, StringComparer.OrdinalIgnoreCase)
            || (page.Total ?? names.Length) > page.Items.Length) return null;
        var close = Closest(module, names);
        return new BridgeError(
            $"{module} isn't open in Service Studio, and {page.Host ?? "this environment"} has no module named {module}."
            + (close.Length > 0 ? $" Closest: {string.Join(", ", close)}." : ""))
        {
            Next =
                $"oml studio modules --filter {Quote(module)} finds the module's name. A module that is only a .oml file (never uploaded): open that file in Service Studio, then run this again."
        };
    }

    // consumers A,B,C (each module's consumers) or consumers <Producer> --element X,Y (each element's): one call to oml
    // studio (getConsumers modules / getElementConsumers elements, a few at a time inside Studio); an older one without
    // those arguments gets one call per name. A name that fails is a row with its reason (exit 1), the rest still
    // answer.
    static (JsonObject, int) ConsumersMany(Client client, string module, string? element, string? kind, int? limit)
    {
        static string[] Split(string list) =>
            list.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        var byElement = element is not null;
        if (byElement && module.Contains(','))
            throw new BridgeError(
                "With --element, name one producer module: oml studio consumers <Producer> --element <Name>[,<Name>...].");
        var names = Split(byElement ? element! : module);
        var (tool, many) = byElement ? ("getElementConsumers", "elements") : ("getConsumers", "modules");
        var rows = new List<JsonNode>();
        int? age = null;
        if (client.Takes(tool, many))
        {
            var a = Args((many, string.Join(",", names)), ("limit", limit));
            if (byElement) { a["producer"] = module; if (kind is not null) a["kind"] = kind; }
            TerminalProgress.Message(
                $"Reading the consumers of {names.Length} {(byElement ? "elements" : "modules")}...");
            var result = Page.ResultOf(client.CallUntilDone("consumers", tool, a, "Reading consumers"));
            foreach (var x in Page.Of(Prop(result, byElement ? "Elements" : "Modules")).Items)
            {
                var consumers = Page.Of(Prop(x, "Consumers"));
                if (consumers.CacheAge is { } c) age = Math.Max(age ?? 0, c);
                rows.Add(
                    ManyRow(
                        byElement,
                        ElementName(Text(x, byElement ? "Element" : "Name")),
                        Text(x, byElement ? "Producer" : "Application"),
                        Text(x, "Kind"),
                    Text(x, "Status"), UserWords(Text(x, "Reason")), Prop(x, "Consumers") is null ? null : consumers));
            }
            if (Int(Prop(result, "Unreached")) is { } unreached and > 0)
                rows.Add(
                    Row(
                        ("status", "unreached"),
                        ("reason", $"{unreached} of {names.Length} were not reached in time: ask again for those.")));
        }
        else
            foreach (var name in names)
            {
                try
                {
                    var a =
                        byElement ? Args(("element", name), ("producer", module), ("kind", kind), ("limit", limit))
                        : Args(("module", name), ("limit", limit));
                    var page = Page.Of(client.Call("consumers", tool, a));
                    if (page.CacheAge is { } c) age = Math.Max(age ?? 0, c);
                    rows.Add(ManyRow(byElement, name, byElement ? module : "", "", "", "", page));
                }
                catch (BridgeError e) when (e.MissingTool is null && !e.NotRunning)
                {
                    rows.Add(ManyRow(byElement, name, byElement ? module : "", "", "failed", e.Message, null));
                }
            }
        // A module with no consumer that is an extension: the server keeps no consumer list for it (status notCovered).
        JsonObject[] empty =
            byElement ? []
            : rows.OfType<JsonObject>().Where(r => Prop(r, "status") is null && Int(Prop(r, "total")) == 0).ToArray();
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
                if (m is not null && IsExtension(m))
                {
                    row["status"] = "notCovered";
                    row["reason"] = NotCovered(Text(m, "Name"));
                }
                else if (!read)
                {
                    row["status"] = "extensionUnknown";
                    row["reason"] = ExtensionUnknown(Text(row, "module"));
                }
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
        o["note"] =
            "References from the consumers' published versions, not uses: oml map uses <element> says where a flow calls it.";
        o["next"] = string.Join(" ", new[]
        {
            failed > 0
                ? "A row with status failed or unreached says why it has no consumers; fix the name (oml studio search, oml studio modules --filter) and ask again." : null,
            notCovered > 0
                ? "A row with status notCovered is an extension, which the server keeps no consumer list for. "
                + NotCoveredNext : null,
            extensionUnknown > 0
                ? "A row with status extensionUnknown has no consumers, but the module list that says whether it is an extension could not be read: ask again." : null,
            failed + notCovered + extensionUnknown == 0
                ? "oml studio pull --app <Name> --out <folder>, then oml map build <project> --in <folder> and oml map uses <element>" : null,
        }.Where(s => s is not null));
        return (o, failed + notCovered + extensionUnknown > 0 ? 1 : 0);
    }

    // oml studio names an element of a bulk answer "Name (Kind) in Producer": the name alone (kind and producer have
    // their own fields).
    static string ElementName(string described) =>
        described.IndexOf(" (", StringComparison.Ordinal) is var i and > 0 ? described[..i] : described;

    static JsonObject ManyRow(
        bool byElement, string name, string owner, string kind, string status, string reason, Page? consumers)
    {
        var row =
            byElement ? Row(("element", name), ("producer", owner), ("kind", kind))
            : Row(("module", name), ("application", owner));
        if (status.Length > 0) { row["status"] = status; row["reason"] = reason; }
        if (consumers is not null)
        {
            row["total"] = consumers.Total ?? consumers.Items.Length;
            row["returned"] = consumers.Items.Length;
            row["consumers"] =
                new JsonArray(
                    consumers.Items.Select(
                        x =>
                            (JsonNode)Row(
                                ("name", Text(x, "Name")),
                                ("application", Text(x, "Application")),
                                ("key", Text(x, "Key")))).ToArray());
        }
        return row;
    }

    static (JsonObject, int) Search(Client client, string? text, string? producer, string? kind, int? limit)
    {
        var page =
            Page.Of(
                client.Call(
                    "search",
                    "searchPublicElements",
                    Args(("text", text), ("producer", producer), ("kind", kind), ("limit", limit))));
        var rows =
            page.Items.Select(
                x =>
                    (JsonNode)Row(
                        ("name", Text(x, "Name")),
                        ("kind", Text(x, "Kind")),
                        ("producer", Text(x, "Producer")),
            ("description", Text(x, "Description")))).ToArray();
        var o = page.Header(rows.Length);
        o["elements"] = new JsonArray(rows);
        o["next"] =
            rows.Length == 0 && (kind is not null || producer is not null) ? EmptySearch(client, text, producer, kind)
            : rows.Length == 0
                ? $"No public element's name matches '{text}': try a shorter text, or narrow by --producer <Module> or --kind <Kind> alone."
            : page.More(limit, SearchNarrow(producer, kind), "oml studio consumers <Producer> --element <Name>");
        return (o, 0);
    }

    // How to narrow a search: by the filters it does not have yet (never --kind <Kind> to a search that already has
    // --kind).
    static string? SearchNarrow(string? producer, string? kind) => (producer, kind) switch
    {
        (null, null) => "narrow with --producer <Module> or --kind <Kind>",
        (null, _) => "narrow with --producer <Module> or a text",
        (_, null) => "narrow with --kind <Kind> or a text",
        _ => "narrow with a text",
    };

    // No element with --kind or --producer: a kind no public element has, or a module the environment does not have, is
    // an error (exit 2) that names the right ones; valid filters that leave nothing together say which to drop.
    static string EmptySearch(Client client, string? text, string? producer, string? kind)
    {
        static int Hits(Page p) => p.Total ?? p.Items.Length;
        if (kind is not null
            && Hits(Page.Of(client.Call("search", "searchPublicElements", Args(("kind", kind), ("limit", 1))))) == 0)
        {
            var every = Page.Of(client.Call("search", "searchPublicElements", Args()));
            var kinds =
                every.Items.Select(x => Text(x, "Kind")).Where(k => k.Length > 0)
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var near = Closest(kind, kinds);
            // The kinds of every public element (the whole list is asked for); an older oml studio that still cut it is
            // said.
            var of =
                Hits(every) > every.Items.Length
                ? $" (of the {every.Items.Length} of {Hits(every)} public elements an older oml studio answered: close Service Studio and start it again with oml studio start for all)" : "";
            throw new BridgeError(
                $"No public element in this environment has kind '{kind}'."
                    + (near.Length > 0 ? $" Closest: {string.Join(", ", near)}." : "")
                + (kinds.Length > 0 ? $" Kinds the public elements have{of}: {string.Join(", ", kinds)}." : ""))
            {
                Next =
                    text is null ? "oml studio search --kind <Kind>" : $"oml studio search {Quote(text)} --kind <Kind>"
            };
        }
        if (producer is not null
            && Hits(
                Page.Of(client.Call("search", "searchPublicElements", Args(("producer", producer), ("limit", 1)))))
                    == 0)
        {
            if (ModuleRowOf(client, producer) is { } module)
                return $"{Text(module, "Name")} exposes no public element: oml studio search {(text is null ? "" : Quote(text) + " ")}without --producer looks in every module.";
            var listing = Page.Of(client.Call("search", "listModules", Args()));
            var near = Closest(producer, listing.Items.Select(x => Text(x, "Name")).Where(n => n.Length > 0));
            throw new BridgeError(
                $"No module named '{producer}' in this environment."
                    + (near.Length > 0 ? $" Closest: {string.Join(", ", near)}." : ""))
            { Next = "oml studio modules --filter " + Quote(producer) };
        }
        return "No public element matches " + string.Join(
            " and ",
            new[]
            {
                text is null ? null : $"'{text}'",
                kind is null ? null : $"--kind {kind}",
                producer is null ? null : $"--producer {producer}"
            }.Where(s => s is not null))
            + " together: drop a filter or change the text.";
    }
}
