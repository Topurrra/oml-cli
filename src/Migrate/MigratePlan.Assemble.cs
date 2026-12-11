using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Migrate;

static partial class Migrate
{
    internal sealed record Outcome(
        Result R,
        List<(string file, string text)> Files,
        JsonObject Output,
        ScreenTranslator.Context Context,
        List<Item> Items);

    static string Json(JsonNode n) => n.ToJsonString(Indented) + "\n";

    // run(args, stdin) starts oml and returns its JSON (a failure with an error message throws a Refusal). Order of the
    // work: the logic (tree) -> which copied actions use Session.X (describe) -> export -> a first translation to learn
    // the entity actions and session variables the screens use -> the final decisions (wrappers, client variables) ->
    // the translation with the full context.
    internal static Outcome Assemble(
        string old,
        string name,
        string outDir,
        JsonNode inspect,
        IReadOnlyDictionary<string, string> map,
        List<string> producerNotes,
        string? template,
            Func<string[], string?, JsonNode> run,
            Func<JsonObject, ScreenTranslator.Context, ScreenTranslator.Result>? translate = null,
            bool copyExposed = false,
        bool serverStore = true, bool mergeServerCalls = true, IReadOnlyDictionary<string, string>? reactive =
            null, IReadOnlyDictionary<string, string>? migrated = null) =>
        new PlanAssembler(
            old,
            name,
            outDir,
            inspect,
            map,
            producerNotes,
            template,
            run,
            translate ?? ScreenTranslator.Translate,
            copyExposed,
            serverStore,
            mergeServerCalls,
            reactive ?? new Dictionary<string, string>(), migrated ?? new Dictionary<string, string>()).Run();

    // The numbered steps of Assemble; the fields are what the steps share.
    sealed class PlanAssembler(
        string old,
        string name,
        string outDir,
        JsonNode inspect,
        IReadOnlyDictionary<string, string> map,
        List<string> producerNotes,
        string? template,
            Func<string[], string?, JsonNode> run,
            Func<JsonObject, ScreenTranslator.Context, ScreenTranslator.Result> translate,
            bool copyExposed,
        bool serverStore,
            bool mergeServerCalls,
            IReadOnlyDictionary<string, string> reactive,
            IReadOnlyDictionary<string, string> migrated)
    {
        Result r = Build(inspect, old, name, outDir, map, [], Extra.None with { CopyExposed = copyExposed });
        readonly List<string> notes = [];
        List<Call> calls = [];
        List<ActionCall> actionCalls = [];
        List<SessionWrite> sessionWrites = [];
        Dictionary<string, string[]> serverUse = new(StringComparer.OrdinalIgnoreCase);
        // copied action name -> its describe text
        readonly Dictionary<string, string> serverTexts = new(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, JsonObject> exports = [];
        string? layout;
        List<string> placeholders = [];
        JsonNode? ti;
        ScreenTranslator.Context context = null!;
        List<Item> items = [];
        List<JsonObject> handlers = [];
        List<JsonObject> fnCopies = [];
        ThemeCarry? theme;
        Dictionary<string, string> texts = [];
        List<(string file, string text)> css = [];

        internal Outcome Run()
        {
            FindEntityCalls();
            FindServerSessionUse();
            ExportScreens();
            LoadLayout();
            FirstPass();
            BuildContext();
            TranslateFinal();
            ReadHandlers();
            CopyClientFunctions();
            CopyShownImages();
            BuildScreensSpec();
            ReferenceLibraries();
            DescribeAndStyle();
            return Finish();
        }

        JsonNode? Try(string[] args, string? stdin, string what)
        {
            try { return run(args, stdin); }
            catch (Refusal e)
            {
                notes.Add(
                    $"{what} could not be read ({e.Message}); {(what.Contains("describe") ? "check by hand" : "plan again once it works")}.");
                return null;
            }
        }

        void FindEntityCalls()
        {
            if (r.Logic.Count == 0) return;
            var steps = new JsonObject
            {
                ["steps"] =
                    new JsonArray(
                        r.Logic.Select(l => (JsonNode?)Arr(["tree", old, l.query, "--depth", "99"])).ToArray())
            };
            var trees = run(["batch", "-", "--continue"], steps.ToJsonString());
            calls = FindCalls(trees, r.Logic, r.EntityNames, notes);
            actionCalls = FindActionCalls(trees, r.Logic);
            sessionWrites = FindSessionWrites(trees, r.Logic);
        }

        // Which copied server and service actions use Session.<Name>.
        void FindServerSessionUse()
        {
            var serverLogic =
                r.Logic.Where(
                    l =>
                        l.query.StartsWith("ServerAction:", StringComparison.Ordinal)
                        || l.query.StartsWith("ServiceAction:", StringComparison.Ordinal)).ToList();
            if (r.Sessions.Length == 0 || serverLogic.Count == 0) return;
            var described = Describe(run, old, serverLogic, notes, "--depth", "0");
            serverUse = SessionUse(described, r.Sessions);
            foreach (var (query, text) in described) serverTexts[query[(query.IndexOf(':') + 1)..]] = text;
        }

        void ExportScreens()
        {
            var chunks = ExportChunks(r.Screens);
            JsonNode? exportBatch = null;
            if (chunks.Count > 0)
                exportBatch =
                    run(
                        ["batch", "-", "--continue"],
                        new JsonObject
                        {
                            ["steps"] =
                                new JsonArray(
                                    chunks.Select(
                                        c => (JsonNode?)Arr(new[] { "export", old }.Concat(c.Select(s => s.Query))))
                                            .ToArray())
                        }.ToJsonString());
            exports = ParseExports(exportBatch, chunks);
        }

        void LoadLayout()
        {
            if (template is null)
            {
                notes.Add(
                    "No --template was given, so the screens are built without a layout block. Give --template <reactive-template.oml> (a template with a Layout block, see oml new --templates) and plan again to use one.");
                return;
            }
            ti = run(["inspect", template], null);
            if (IsTraditional(ti))
                throw new Refusal($"--template {template} is a {S(ti, "kind")} module: give a Reactive template.");
            layout = PickLayout(ti);
            if (layout is null)
            {
                notes.Add(
                    "The template has no layout block (a block named Layout...): the screens are built without a layout block.");
                return;
            }
            placeholders =
                Placeholders(Try(["export", template, "Block:" + layout], null, $"oml export of the layout {layout}"));
            if (placeholders.Count == 0)
                notes.Add(
                    $"No placeholder was read in the layout {layout}: check the placeholder names of the translated screens.");
        }

        // First pass with every entity action given a wrapper name, so none is refused; it only learns what the screens
        // use. Build then decides wrappers and client variables, and the real pass (BuildContext, TranslateFinal) runs
        // with the full context.
        void FirstPass()
        {
            var allWrappers =
                EntityActionMap(r.EntityNames).ToDictionary(kv => kv.Key, kv => kv.Value.entity + "_" + kv.Value.op);
            var first =
                TranslateAll(
                    r.Screens,
                    exports,
                    new ScreenTranslator.Context(
                        r.OldName,
                        allWrappers,
                        new HashSet<string>(),
                        new HashSet<string>(r.Screens.Where(s => s.Kind == "Block").Select(s => s.Name)),
                        layout,
                        placeholders),
                    translate);
            r =
                Build(
                    inspect,
                    old,
                    name,
                    outDir,
                    map,
                    calls,
                    ExtraFrom(first, r.EntityNames, serverUse) with
                    {
                        CopyExposed = copyExposed,
                        ServerTexts = serverTexts,
                        ActionCalls = actionCalls,
                        SessionWrites = sessionWrites,
                        ServerStore = serverStore
                    });
            r.Notes.AddRange(producerNotes); r.Notes.AddRange(notes);
            if (ti is not null) TemplateClashes(r, ti);
        }

        // Blocks of Traditional producers migrated earlier: their instances use the same block of the Reactive module,
        // which the new module references.
        void BuildContext()
        {
            var (producerBlocks, producerRefs) = MigratedProducerBlocks(inspect, reactive, migrated,
                file =>
                    Try(
                        ["inspect", file, "--only", "blocks"],
                        null,
                        $"oml inspect of {Path.GetFileName(file)}"), r.Notes);
            if (producerRefs.Count > 0)
            {
                var refs = r.NewModule["references"] as JsonArray ?? new JsonArray();
                foreach (var x in producerRefs) refs.Add(x);
                r.NewModule["references"] = refs;
            }
            context = MakeContext(r, layout, placeholders) with
            {
                LayoutParts = LayoutParts(ti),
                ProducerBlocks = producerBlocks.Count > 0 ? producerBlocks : null,
                ServerOutputs = mergeServerCalls ? ServerOutputs(inspect, r) : null,
                SessionInputs = r.SessionInputs,
                StaticRecords = StaticRecords(inspect),
                Entities = EntityInfos(inspect),
                SiteProperties =
                    Rows(inspect, "siteProperties").Where(p => S(p, "name") is not null)
                        .GroupBy(p => S(p, "name")!, StringComparer.OrdinalIgnoreCase)
                    .ToDictionary(g => g.Key, g => S(g.First(), "type") ?? "Text", StringComparer.OrdinalIgnoreCase),
                Roles =
                    Rows(inspect, "roles").Select(p => S(p, "name")).OfType<string>()
                        .ToHashSet(StringComparer.OrdinalIgnoreCase),
                ServerFunctions = ServerFunctionNames(inspect),
                StoreVariables =
                    r.SessionDecisions.Where(d => d.Decision == "store")
                        .ToDictionary(d => d.Name, d => d.Type, StringComparer.OrdinalIgnoreCase),
                ClientTypes =
                    r.ClientVariables.OfType<JsonObject>().Where(c => S(c, "name") is not null)
                        .ToDictionary(c => S(c, "name")!, c => S(c, "type") ?? "Text", StringComparer.OrdinalIgnoreCase)
            };
        }

        void TranslateFinal()
        {
            items = TranslateAll(r.Screens, exports, context, translate);
            foreach (var i in items.Where(i => i.Error is not null && i.Error != "no export"))
                r.Notes.Add($"{i.S.Kind} {i.S.Name} was not translated: {i.Error}.");
            foreach (var a in items.SelectMany(i => i.EntityActions).Distinct()
                .Where(a => EntityActionMap(r.EntityNames).ContainsKey(a) && !r.WrapperMap.ContainsKey(a)))
                r.Notes.Add(
                    $"A translation reported the entity action {a} without a wrapper for it: add the wrapper by hand.");
            var parts =
                items.Where(i => i.Spec?["_layoutParts"] is JsonArray)
                    .SelectMany(i => ((JsonArray)i.Spec!["_layoutParts"]!).Select(x => x!.ToString()))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
            foreach (var i in items) i.Spec?.Remove("_layoutParts");
            if (parts.Count > 0)
                r.Notes.Add(
                    $"The template's layout {layout} shows its own title, menu and user info, so the old layout placeholders it lacks that held only those blocks are left out of the screens ({string.Join("; ", parts)}).");
            if (ti is not null)
                items =
                    TemplateElements(
                        r,
                        items,
                        ti,
                        paths =>
                            ExportActions(
                                Try(["export", template!, .. paths], null, "oml export of the template's screens"),
                                paths));
            items = DropReplacedLayouts(r, items, exports, layout);
        }

        // The UI flows' OnException actions: the spec's onException, one per flow (OnExceptionHandlers).
        void ReadHandlers() =>
            handlers =
                OnExceptionHandlers(
                    r.Notes,
                    inspect,
                    ti,
                    items,
                    paths =>
                        ExportActions(
                            Try(["export", old, .. paths], null, "oml export of the UI flows' OnException actions"),
                            paths),
                    context);

        // Server functions the screens call in the browser: copied as client functions of the same name, or a Todo on
        // each screen that calls one.
        void CopyClientFunctions()
        {
            var usedBy =
                items.Where(i => i.Spec?["_serverFunctions"] is JsonArray)
                    .SelectMany(
                        i =>
                            ((JsonArray)i.Spec!["_serverFunctions"]!).Select(
                                x => (fn: x!.ToString(), item: (Item?)i, flow: (string?)null)))
                .Concat(
                    handlers.Where(h => h["_serverFunctions"] is JsonArray)
                        .SelectMany(
                            h =>
                                ((JsonArray)h["_serverFunctions"]!).Select(
                                    x => (fn: x!.ToString(), item: (Item?)null, flow: S(h, "flow"))))).ToList();
            foreach (var i in items) i.Spec?.Remove("_serverFunctions");
            foreach (var h in handlers) h.Remove("_serverFunctions");
            if (usedBy.Count == 0) return;
            var (copies, refused) =
                ClientFunctions(
                    usedBy.Select(u => u.fn),
                    names =>
                        ExportActions(
                            Try(
                                ["export", old, .. names.Select(n => "ServerAction:" + n)],
                                null,
                                "oml export of the server functions"),
                            names),
                ServerFunctionNames(inspect));
            fnCopies = copies;
            foreach (var (fn, item, flow) in usedBy.Where(u => refused.ContainsKey(u.fn)))
            {
                var why =
                    $"it calls the server function {fn} in the browser, which Reactive cannot, and {fn} was not copied as a client function ({refused[fn]}); return the value from a data action or server action, or write {fn} as a client function";
                if (item is null) { r.Notes.Add($"The OnException of the UI flow {flow}: {why}."); continue; }
                item.Todo.Add(why);
                var at = items.IndexOf(item);
                if (at >= 0 && items[at].Status == "translated") items[at] = items[at] with { Status = "partial" };
            }
            r.Notes.AddRange(notes.Where(n => !r.Notes.Contains(n)));
        }

        // The images the translated widgets show: copied with the logic (3-new-module.json), so 4-screens.json finds
        // them.
        void CopyShownImages()
        {
            var shown =
                items.Where(i => i.Spec?["_images"] is JsonArray)
                    .SelectMany(i => ((JsonArray)i.Spec!["_images"]!).Select(x => x!.ToString()))
                    .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
            foreach (var i in items) i.Spec?.Remove("_images");
            if (shown.Count > 0) CopyImages(shown);
        }

        void CopyImages(IEnumerable<string> images)
        {
            if (r.NewModule["copy"] is not JsonArray { Count: > 0 } cps)
                r.NewModule["copy"] = cps =
                    new JsonArray(
                        new JsonObject
                        {
                            ["from"] = r.Source is null ? r.Prepared : r.MigrateSource,
                            ["elements"] = new JsonArray()
                        });
            var els = (JsonArray)((JsonObject)cps[0]!)["elements"]!;
            foreach (var img in images) if (!els.Any(e => e?.ToString() == "Image:" + img)) els.Add("Image:" + img);
        }

        void BuildScreensSpec()
        {
            r.ScreensSpec = ScreensSpec(r, items);
            if (handlers.Count > 0)
            {
                r.ScreensSpec ??= new JsonObject();
                var merged = r.ScreensSpec["serverActions"] as JsonArray ?? new JsonArray();
                foreach (var h in handlers)
                    if (h["_serverActions"] is JsonArray sas)
                    {
                        h.Remove("_serverActions");
                        foreach (var x in sas.ToList()) { sas.Remove(x); merged.Add(x); }
                    }
                if (merged.Count > 0) r.ScreensSpec["serverActions"] = merged;
                r.ScreensSpec["onException"] =
                    handlers.Count == 1 ? handlers[0] : new JsonArray(handlers.Select(h => (JsonNode?)h).ToArray());
            }
            if (fnCopies.Count > 0 && r.ScreensSpec is not null)
            {
                var cas = r.ScreensSpec["clientActions"] as JsonArray ?? new JsonArray();
                foreach (var c in fnCopies)
                    if (!cas.OfType<JsonObject>()
                        .Any(x => string.Equals(S(x, "name"), S(c, "name"), StringComparison.OrdinalIgnoreCase)))
                        cas.Add(c);
                r.ScreensSpec["clientActions"] = cas;
            }
        }

        // Reactive library blocks the translation uses (from the Traditional UI library map): the new module must
        // reference them.
        void ReferenceLibraries()
        {
            if (r.ScreensSpec is null) return;
            var libs = new SortedDictionary<string, SortedSet<string>>(StringComparer.Ordinal);
            void Find(JsonNode? n)
            {
                if (n is JsonObject o)
                {
                    if (o["sourceBlock"] is JsonValue v && v.ToString() is var sb && sb.IndexOf('.') is > 0 and var dot
                        && sb[..dot] is "OutSystemsUI" or "OutSystemsCharts")
                        (libs.TryGetValue(sb[..dot], out var set) ? set : libs[sb[..dot]] =
                            new SortedSet<string>(StringComparer.Ordinal)).Add(sb[(dot + 1)..]);
                    foreach (var (_, c) in o) Find(c);
                }
                else if (n is JsonArray a) foreach (var c in a) Find(c);
            }
            Find(r.ScreensSpec);
            foreach (var (lib, blocks) in libs) r.Unresolved.Add($"{lib} ({string.Join(", ", blocks)})");
        }

        void DescribeAndStyle()
        {
            texts = Describe(run, old, r.Screens.Select(s => (s.Query, s.Name)).ToList(), r.Notes);
            // The old theme: what still applies goes into a theme of the new module, based on the template's default
            // theme (CarryThemes).
            theme = CarryThemes(inspect, ti, r.ScreensSpec);
            var carried = theme is { BaseTheme: not null } && theme.Css.Length > 0;
            if (carried) AddThemeToSpec(theme!);
            if (ti is not null) ImageClashes(r, ti, inspect);
            css =
                CssFiles(Try(["describe", old, "--css", "--all"], null, "oml describe --css --all"), r.OldName, theme);
            if (carried)
                r.Notes.Add(
                    $"The theme {string.Join(" > ", theme!.Chain)} is carried into the theme {theme.Name} of 4-screens.json (based on the template's theme {theme.BaseTheme}, and the default theme): its CSS variables, fonts and the rules for classes the translated widgets carry. {theme.LeftOut.Count} selector(s) for Traditional markup or whole elements are left out; css/README.md lists them.");
            else if (theme is not null && theme.Css.Length > 0)
                r.Notes.Add(
                    $"The theme {string.Join(" > ", theme.Chain)} is not carried without --template (its theme becomes the base); plan again with --template, or port it by hand from css/.");
            if (css.Count > 0)
                r.Notes.Add(
                    $"{css.Count - 1} style sheet(s) are in css/. Screen and block sheets travel with their translated element; css/README.md says what happens to the theme sheets.");
        }

        void AddThemeToSpec(ThemeCarry carry)
        {
            r.ScreensSpec ??= new JsonObject();
            r.ScreensSpec["themes"] =
                new JsonArray(
                    new JsonObject
                    {
                        ["name"] = carry.Name,
                        ["styleSheet"] = carry.Css,
                        ["baseTheme"] = carry.BaseTheme
                    });
            var moduleSettings = r.ScreensSpec["module"] as JsonObject ?? new JsonObject();
            moduleSettings["defaultTheme"] = carry.Name;
            r.ScreensSpec["module"] = moduleSettings;
            // The images its CSS shows: copied with the logic (3-new-module.json), like the images the widgets show.
            if (carry.Images.Count > 0) CopyImages(carry.Images);
        }

        Outcome Finish()
        {
            r.Plan["screens"] = ScreensPlan(items);
            r.Plan["layout"] = new JsonObject
            {
                ["template"] = template,
                ["block"] = layout,
                ["placeholders"] = Arr(placeholders)
            };
            r.Plan["coverage"] = Coverage(items);
            r.Plan["notes"] = Arr(r.Notes);
            var files = new List<(string file, string text)> { ("plan.json", Json(r.Plan)) };
            if (r.Prepare is not null) files.Add(("1-prepare-old.json", Json(r.Prepare)));
            if (r.Source is not null) files.Add(("2-source.json", Json(r.Source)));
            DropEmptyCopy(r.NewModule);
            files.Add(("3-new-module.json", Json(r.NewModule)));
            // the script files next to 4-screens.json, their text out of the spec
            if (r.ScreensSpec?["scripts"] is JsonArray scriptList)
                foreach (var sc in scriptList.OfType<JsonObject>())
                    if (sc["_text"] is JsonValue t) { files.Add((S(sc, "file")!, t.ToString())); sc.Remove("_text"); }
            if (r.ScreensSpec is not null) files.Add(("4-screens.json", Json(r.ScreensSpec)));
            files.Add(("4-screens.md", ScreensMd(r, items, r.ScreensSpec is not null)));
            files.AddRange(css);
            AddLibraryDoc(files);
            foreach (var s in r.Screens)
            {
                files.Add((s.File, texts.TryGetValue(s.Query, out var t) ? t : "(no description)\n"));
                if (exports.TryGetValue(s.File, out var ex) && ex["error"] is null) files.Add((s.Export, Json(ex)));
            }
            var output = new JsonObject
            {
                ["ok"] = true,
                ["source"] = old,
                ["target"] = name,
                ["out"] = outDir,
                ["counts"] = JsonSerializer.SerializeToNode(r.Counts),
                ["wrappers"] = new JsonObject { ["create"] = r.WrapperCreate, ["exists"] = r.WrapperExists },
                ["references"] = JsonSerializer.SerializeToNode(r.RefCounts),
                ["repointed"] = r.Calls.Count,
                ["screens"] = JsonSerializer.SerializeToNode(StatusCounts(items)),
                ["coverage"] = Coverage(items),
                ["clientVariables"] = Arr(r.SessionDecisions.Where(d => d.Decision == "client").Select(d => d.Name)),
                ["files"] = JsonSerializer.SerializeToNode(files.Select(f => f.file)),
                ["next"] = JsonSerializer.SerializeToNode(Next(r, old, name, outDir, template)),
                ["notes"] = JsonSerializer.SerializeToNode(r.Notes),
            };
            return new Outcome(r, files, output, context, items);
        }

        static string KindOf(string k) => k.Replace("Signature", "").TrimStart('I') switch
        {
            "WebBlock" => "block",
            "ServerAction" => "serverAction",
            "StaticEntity" => "staticEntity",
            "Structure" => "structure",
            "Image" => "image",
            "WebTheme" => "theme",
            var x => x
        };

        // The Traditional UI library elements the old module uses, and what each becomes (UiLibraryMap).
        void AddLibraryDoc(List<(string file, string text)> files)
        {
            var referenced =
                Rows(inspect, "references")
                    .Where(
                        rf =>
                            S(rf, "module") is { } m
                            && UiLibraryMap.Libraries.Contains(m, StringComparer.OrdinalIgnoreCase))
                .SelectMany(
                    rf =>
                        Rows(rf, "elements")
                            .Select(
                                e =>
                                    (
                                        module: S(rf, "module")!,
                                        kind: KindOf(S(e, "kind") ?? ""),
                                        name: S(e, "name") ?? ""))).ToList();
            var named = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Uses(JsonNode? n)
            {
                if (n is JsonObject o)
                {
                    foreach (var key in new[] { "sourceBlock", "action", "_ref" })
                        if (o[key] is JsonValue v && v.ToString() is { } t && UiLibraryMap.IsLibrary(t)) named.Add(t);
                    foreach (var (_, c) in o) Uses(c);
                }
                else if (n is JsonArray a) foreach (var c in a) Uses(c);
            }
            foreach (var ex in exports.Values) Uses(ex);
            var libUse =
                referenced.Where(
                    e => e.kind is "block" or "serverAction" ? named.Contains(e.module + "." + e.name) : false)
                        .Select(e => (e.module, e.kind, e.name));
            if (UiLibraryMap.Markdown(libUse) is not { Length: > 0 } libMd) return;
            files.Add(("ui-libraries.md", libMd));
            r.Notes.Add(
                "ui-libraries.md lists the Traditional UI library elements this module uses (OutSystemsUIWeb, RichWidgets, OutSystemsChartsWeb) and what each becomes in Reactive.");
        }
    }
}
