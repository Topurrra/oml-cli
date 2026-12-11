using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class Migrate
{
    internal sealed record Item(
        Screen S,
        string Status,
        List<string> Todo,
        JsonObject? Spec,
        List<string> EntityActions,
        List<string> Sessions,
        string? Error);

    // At most 25 elements per `oml export` step, so no single command line or output grows without limit.
    internal static List<List<Screen>> ExportChunks(IEnumerable<Screen> screens) =>
        screens.Chunk(25).Select(c => c.ToList()).ToList();

    // The element or error entry for every screen, by its describe file name. One name prints an object, several an
    // array in the order asked; a name that fails is {element, error}; a step that failed as a whole (no array of the
    // right size) gives every name its error.
    internal static Dictionary<string, JsonObject> ParseExports(JsonNode? batch, List<List<Screen>> chunks)
    {
        var results = (P(batch, "results") as JsonArray)?.ToArray() ?? [];
        var map = new Dictionary<string, JsonObject>();
        for (var i = 0; i < chunks.Count; i++)
        {
            var output = i < results.Length ? P(results[i], "output") : null;
            JsonNode?[]? entries =
                output is JsonArray arr && arr.Count == chunks[i].Count ? arr.ToArray() : chunks[i].Count == 1
                && output is JsonObject ? [output] : null;
            var why = (output as JsonObject) is { } o && S(o, "error") is { } e ? e : "no result from oml export";
            for (var j = 0; j < chunks[i].Count; j++)
                map[chunks[i][j].File] = entries?[j] as JsonObject ?? new JsonObject
                {
                    ["element"] = chunks[i][j].Query,
                    ["error"] = why
                };
        }
        return map;
    }

    // The translator on every exported element. A failed export, an answer that does not make sense or a translator
    // that throws becomes a worklist item with the reason, so one bad element never stops the plan.
    internal static List<Item> TranslateAll(
        IEnumerable<Screen> screens,
        IReadOnlyDictionary<string, JsonObject> exports,
        ScreenTranslator.Context ctx,
        Func<JsonObject, ScreenTranslator.Context, ScreenTranslator.Result> translate)
    {
        var items = new List<Item>();
        if (ctx.NotifyingBlocks is null)
            ctx = ctx with { NotifyingBlocks = ScreenTranslator.NotifyingBlocks(exports.Values) };
        foreach (var s in screens)
        {
            if (!exports.TryGetValue(s.File, out var exp) || exp["error"] is not null || exp["kind"] is null)
            {
                var why = exports.TryGetValue(s.File, out var x) && S(x, "error") is { } m ? m : "no export";
                items.Add(
                    new Item(
                        s,
                        "worklist",
                        [$"oml export could not read it ({why}): rebuild it from {s.File}."],
                        null,
                        [],
                        [],
                        why));
                continue;
            }
            try
            {
                var res = translate(exp, ctx);
                var status = res.Status is "translated" or "partial" or "worklist" ? res.Status : "worklist";
                var todo = res.Todo.ToList();
                if (status != "worklist" && res.Spec is null)
                {
                    status = "worklist";
                    todo.Add("the translator built nothing: rebuild it from its description.");
                }
                items.Add(
                    new Item(
                        s,
                        status,
                        todo,
                        status == "worklist" ? null : res.Spec,
                        res.EntityActions.ToList(),
                        res.SessionVariables.ToList(),
                        null));
            }
            catch (Exception e) when (e is not OutOfMemoryException)
            {
                items.Add(
                    new Item(
                        s,
                        "worklist",
                        [$"the translator failed on it ({e.Message}): rebuild it from {s.File}."],
                        null,
                        [],
                        [],
                        e.Message));
            }
        }
        return items;
    }

    static Dictionary<string, (string entity, string op)> EntityActionMap(IEnumerable<string> entities)
    {
        var map = new Dictionary<string, (string, string)>(StringComparer.Ordinal);
        foreach (var e in entities) foreach (var op in EntityOps) map.TryAdd(op + e, (e, op));
        return map;
    }

    // From a first translation pass: the entity actions the screens call (wrappers to make) and the session variables
    // they use.
    internal static Extra ExtraFrom(
        IEnumerable<Item> items, string[] entities, IReadOnlyDictionary<string, string[]> serverSession)
    {
        var map = EntityActionMap(entities);
        var writes = new List<Call>(); var sessions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var it in items)
        {
            foreach (var a in it.EntityActions.Distinct()) if (map.TryGetValue(a, out var hit))
                writes.Add(new Call(it.S.Name, "", "", hit.entity, hit.op));
            foreach (var v in it.Sessions)
                sessions.Add(v.StartsWith("Session.", StringComparison.OrdinalIgnoreCase) ? v[8..] : v);
        }
        return new Extra(writes, serverSession, sessions);
    }

    // The translator's context: what it must know about the migration as a whole.
    internal static ScreenTranslator.Context MakeContext(
        Result r, string? layout, IReadOnlyList<string> placeholders) =>
        new(
            r.OldName,
            new Dictionary<string, string>(r.WrapperMap),
            new HashSet<string>(
                r.SessionDecisions.Where(d => d.Decision == "client").Select(d => d.Name),
                StringComparer.OrdinalIgnoreCase),
            new HashSet<string>(
                r.Screens.Where(s => s.Kind == "Block").Select(s => s.Name),
                StringComparer.OrdinalIgnoreCase), layout, placeholders);

    // The blocks the old module uses from a Traditional producer that was migrated earlier: "Old.Block" -> the public
    // block of the same name in the Reactive module it became (its inputs and events), and the references the new
    // module needs for them. The Reactive module is the one
    // --migrated names, else the one Reactive module under --in whose public blocks include every block used (several:
    // a note asks for
    // --migrated). blocksOf(file) is `oml inspect <file> --only blocks`.
    internal static (Dictionary<string, ScreenTranslator.ProducerBlock> map, List<JsonObject> refs)
        MigratedProducerBlocks(JsonNode inspect, IReadOnlyDictionary<string, string> reactive,
        IReadOnlyDictionary<string, string> migrated, Func<string, JsonNode?> blocksOf, List<string> notes)
    {
        var map = new Dictionary<string, ScreenTranslator.ProducerBlock>(StringComparer.OrdinalIgnoreCase);
        var refs = new List<JsonObject>();
        var cache = new Dictionary<string, Dictionary<string, JsonObject>>(StringComparer.OrdinalIgnoreCase);
        Dictionary<string, JsonObject> Public(string module)
        {
            if (!cache.TryGetValue(module, out var b))
                cache[module] = b =
                    Rows(blocksOf(reactive[module]), "blocks")
                        .Where(x => B(x, "public") == true && S(x, "name") is not null)
                    .GroupBy(x => S(x, "name")!, StringComparer.OrdinalIgnoreCase)
                        .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            return b;
        }
        static HashSet<string> Names(JsonNode? n) =>
            (n as JsonArray ?? []).Select(x => x?.ToString()).OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var rf in Rows(inspect, "references"))
        {
            // a UI library keeps its map
            if (S(rf, "module") is not { } module || reactive.ContainsKey(module)
                || UiLibraryMap.IsLibrary(module + ".x")) continue;
            var used =
                Rows(rf, "elements")
                    .Where(e => (S(e, "kind") ?? "").Contains("Block", StringComparison.OrdinalIgnoreCase))
                    .Select(e => S(e, "name")).OfType<string>()
                .Distinct(StringComparer.OrdinalIgnoreCase).Order(StringComparer.Ordinal).ToList();
            if (used.Count == 0) continue;
            var to = migrated.GetValueOrDefault(module);
            var how = "--migrated";
            if (to is null)
            {
                var fits =
                    reactive.Keys.Where(k => used.All(Public(k).ContainsKey)).Order(StringComparer.Ordinal).ToList();
                if (fits.Count > 1)
                    notes.Add(
                        $"The blocks of {module} ({string.Join(", ", used)}) are public blocks of several Reactive modules under --in ({string.Join(", ", fits)}): plan again with --migrated {module}=<the module it was migrated to>.");
                if (fits.Count != 1) continue;
                to = fits[0]; how = "found by its block names";
            }
            var have = Public(to);
            var found = used.Where(have.ContainsKey).ToList();
            var missing = used.Except(found, StringComparer.OrdinalIgnoreCase).ToList();
            foreach (var b in found)
                map[$"{module}.{b}"] =
                    new ScreenTranslator.ProducerBlock(
                        $"{to}.{S(have[b], "name")}", Names(have[b]["inputs"]), Names(have[b]["events"]));
            if (found.Count > 0)
                refs.Add(
                    new JsonObject
                    {
                        ["producer"] = Path.GetFullPath(reactive[to]),
                        ["elements"] = Arr(found.Select(b => S(have[b], "name")!))
                    });
            notes.Add(
                (found.Count > 0
                    ? $"The blocks {string.Join(", ", found)} of {module} come from {to}, the Reactive module it was migrated to ({how}): 3-new-module.json references them, so {to} must be published before the new module." : "")
                + (missing.Count > 0
                    ? $"{(found.Count > 0 ? " " : "")}{to} has no public block {string.Join(", ", missing)} (used from {module}): those instances stay Todos." : ""));
        }
        return (map, refs);
    }

    // The old module's layout blocks and the blocks only they hold (Layout_Normal, its Menu, Footer, LoginInfo): the
    // template's layout replaces them in every translated screen, so a block that the old screens reached and that no
    // translated screen or kept block reaches any more is left out (with a note), instead of being built and failing on
    // Traditional-only parts. A block no old screen used (perhaps public for other modules) is kept.
    internal static List<Item> DropReplacedLayouts(
        Result r, List<Item> items, IReadOnlyDictionary<string, JsonObject> exports, string? layout = null)
    {
        var blocks =
            r.Screens.Where(s => s.Kind == "Block").Select(s => s.Name).ToHashSet(StringComparer.OrdinalIgnoreCase);
        static IEnumerable<string> Uses(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                if (o["sourceBlock"] is JsonValue v && v.ToString() is { } sb)
                    yield return sb[(sb.LastIndexOf('.') + 1)..];
                foreach (var (_, c) in o) foreach (var u in Uses(c)) yield return u;
            }
            else if (n is JsonArray a) foreach (var c in a) foreach (var u in Uses(c)) yield return u;
        }
        HashSet<string> Reach(IEnumerable<JsonNode?> roots, Func<string, JsonNode?> body)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var todo = new Stack<string>(roots.SelectMany(Uses).Where(blocks.Contains));
            while (todo.Count > 0)
            {
                var b = todo.Pop();
                if (!seen.Add(b)) continue;
                foreach (var u in Uses(body(b)).Where(blocks.Contains)) todo.Push(u);
            }
            return seen;
        }
        JsonNode? Export(Screen s) => exports.TryGetValue(s.File, out var e) ? e : null;
        var oldReached =
            Reach(
                r.Screens.Where(s => s.Kind == "Screen").Select(Export),
                b =>
                    r.Screens.FirstOrDefault(
                        s => s.Kind == "Block" && s.Name.Equals(b, StringComparison.OrdinalIgnoreCase)) is { } bs
                            ? Export(bs) : null);
        var newReached =
            Reach(
                items.Where(i => i.S.Kind == "Screen").Select(i => (JsonNode?)i.Spec),
                b =>
                    items.FirstOrDefault(
                        i => i.S.Kind == "Block" && i.S.Name.Equals(b, StringComparison.OrdinalIgnoreCase))?.Spec);
        // the template's own layout name too: building it would replace the template's layout
        var dropped =
            items.Where(
                i =>
                    i.S.Kind == "Block"
                    && (oldReached.Contains(i.S.Name) && !newReached.Contains(i.S.Name)
                    || i.S.Name.Equals(layout, StringComparison.OrdinalIgnoreCase))).ToList();
        if (dropped.Count == 0) return items;
        r.Notes.Add(
            $"Blocks that the translated screens no longer use are not built (the template's layout or a native replacement such as OutSystems UI Pagination took their place): {string.Join(", ", dropped.Select(d => d.S.Name).Order(StringComparer.Ordinal))}. Rebuild one in the new module only if you still need it.");
        return items.Except(dropped).ToList();
    }

    // Screens and blocks the Reactive template has already (its Login and InvalidPermissions, its ApplicationTitle,
    // Menu and layouts): building one would change the template's (a refused flow, a clashing local, a block of a
    // module the template references), so the translated one is left out with a note and the template's stays. Screens
    // that show or go to one by name use the template's; a navigation to such a screen loses the arguments the
    // template's screen has no input for (exportScreens gives the template's screen exports).
    internal static List<Item> TemplateElements(
        Result r,
        List<Item> items,
        JsonNode template,
        Func<IReadOnlyList<string>, Dictionary<string, JsonObject>>? exportScreens = null)
    {
        HashSet<string> Names(string key) =>
            Rows(template, key).Select(x => S(x, "name")).OfType<string>().ToHashSet(StringComparer.OrdinalIgnoreCase);
        var (screens, blocks) = (Names("screens"), Names("blocks"));
        var dropped =
            items.Where(i => (i.S.Kind == "Screen" ? screens : i.S.Kind == "Block" ? blocks : []).Contains(i.S.Name))
                .ToList();
        if (dropped.Count == 0) return items;
        r.Notes.Add(
            $"The template has {string.Join(", ", dropped.Select(d => d.S.Name).Order(StringComparer.Ordinal))} already, so the translated ones are not built: the template's stay. If an old one did more (screens/<Name>.txt), add that by hand.");
        var kept = items.Except(dropped).ToList();
        var gone = dropped.Where(d => d.S.Kind == "Screen").Select(d => d.S.Name).ToList();
        if (gone.Count == 0 || exportScreens is null) return kept;
        var inputs =
            exportScreens(gone.Select(g => "Screen:" + g).ToList()).Where(kv => kv.Value["error"] is null)
                .ToDictionary(kv => kv.Key[(kv.Key.IndexOf(':') + 1)..],
            kv =>
                Rows(kv.Value, "inputs").Select(x => S(x, "name")).OfType<string>()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        var lost = new SortedSet<string>(StringComparer.Ordinal);
        void Walk(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                var to = S(o, "kind") == "destination" ? S(o, "screen") : S(o, "destination");
                if (to is not null && inputs.TryGetValue(to, out var has) && o["args"] is JsonObject args)
                {
                    foreach (var (k, _) in args.ToList().Where(kv => !has.Contains(kv.Key)))
                    {
                        args.Remove(k);
                        lost.Add($"{to}.{k}");
                    }
                    if (args.Count == 0) o.Remove("args");
                }
                foreach (var (_, c) in o.ToList()) Walk(c);
            }
            else if (n is JsonArray a) foreach (var c in a.ToList()) Walk(c);
        }
        foreach (var i in kept) Walk(i.Spec);
        if (lost.Count > 0)
            r.Notes.Add(
                $"The template's screens have no input for {string.Join(", ", lost)}: the navigations to them no longer pass it.");
        return kept;
    }

    // A copy left with nothing (its only elements were the template's site properties) is refused by apply: it goes.
    internal static void DropEmptyCopy(JsonObject newModule)
    {
        if (newModule["copy"] is JsonArray copies
            && copies.OfType<JsonObject>().All(c => c["elements"] is JsonArray { Count: 0 })) newModule.Remove("copy");
    }

    // The blocks the template's layout shows itself, for ScreenTranslator.Context.LayoutParts: the template's blocks,
    // and LoginInfo (the Traditional templates' name) when the template has UserInfo.
    internal static HashSet<string>? LayoutParts(JsonNode? template)
    {
        if (template is null) return null;
        var names =
            Rows(template, "blocks").Select(x => S(x, "name")).OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (names.Contains("UserInfo")) names.Add("LoginInfo");
        return names;
    }

    // Names the copy brings that the Reactive template has already: the paste would rename them and refuse the step. A
    // site property of the same name (TenantId, TenantName of a template) is the template's own: it is left out of the
    // copy. Any other clash is a note that comes first in `next`, because only a person can say which one stays.
    internal static void TemplateClashes(Result r, JsonNode template)
    {
        if (r.NewModule["copy"] is not JsonArray { Count: > 0 } copies || copies[0] is not JsonObject copy
            || copy["elements"] is not JsonArray elements) return;
        static HashSet<string> Own(JsonNode t, params string[] keys) =>
            keys.SelectMany(
                k => (t[k] as JsonArray ?? []).OfType<JsonObject>().Select(e => S(e, "name")).Where(n => n is not null))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)!;
        var siteProperties = Own(template, "siteProperties");
        var others =
            Own(
                template,
                "entities",
                "structures",
                "serverActions",
                "serviceActions",
                "clientActions",
                "exceptions",
                "timers",
                "processes",
                "staticEntities");
        var dropped = new List<string>(); var clashes = new List<string>();
        foreach (var e in elements.ToList())
        {
            var path = e?.ToString() ?? "";
            var leaf = path[(path.LastIndexOf(':') + 1)..];
            if (siteProperties.Contains(leaf)) { elements.Remove(e); dropped.Add(leaf); }
            else if (others.Contains(leaf)) clashes.Add(leaf);
        }
        if (dropped.Count > 0)
            r.Notes.Add(
                $"The template has the site properties {string.Join(", ", dropped)} already, so they are not copied: the new module uses the template's (set their values in Service Center).");
        if (clashes.Count > 0)
            r.Notes.Insert(
                0,
                $"The template already has {string.Join(", ", clashes)}: the copy in 3-new-module.json would rename them and refuse. Before that step, rename them in the old module or delete them from the new module, as the person decides.");
    }

    // Images the copy brings that the template has already (a Logo of both): the paste would refuse. Each one is
    // renamed in the working copy (a rename edit in 2-source.json, made when there was none) to <Image>_<OldModule>,
    // copied under that name, and the translated widgets (image), style sheets and the carried theme
    // (url(img/<Image>.png)) use the new name; the template's image stays as it is.
    internal static void ImageClashes(Result r, JsonNode template, JsonNode inspect)
    {
        if (r.NewModule["copy"] is not JsonArray { Count: > 0 } copies || copies[0] is not JsonObject copy
            || copy["elements"] is not JsonArray elements) return;
        static HashSet<string> Images(JsonNode? m) =>
            Rows(P(m, "content"), "images").Select(x => S(x, "name")).OfType<string>()
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var taken = Images(template);
        var own = Images(inspect);
        var renames = new SortedDictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        for (var i = 0; i < elements.Count; i++)
        {
            if (elements[i]?.ToString() is not { } path
                || !path.StartsWith("Image:", StringComparison.OrdinalIgnoreCase) || !taken.Contains(path[6..]))
                continue;
            var image = path[6..];
            var to = $"{image}_{r.OldName}";
            for (var n =
                2; taken.Contains(to) || own.Contains(to)
                || renames.Values.Contains(to, StringComparer.OrdinalIgnoreCase); n++) to = $"{image}_{r.OldName}{n}";
            renames[image] = to;
            elements[i] = "Image:" + to;
        }
        if (renames.Count == 0) return;
        r.Source ??= new JsonObject();
        var edits = r.Source["edits"] as JsonArray ?? new JsonArray();
        foreach (var (from, to) in renames) edits.Add(
            new JsonObject { ["op"] = "rename", ["element"] = "Image:" + from, ["to"] = to });
        r.Source["edits"] = edits;
        copy["from"] = r.MigrateSource;
        r.Plan["migrateSource"] = r.MigrateSource;
        string Css(string css) =>
            Regex.Replace(
                css,
                @"(url\(\s*[""']?/?img/)([^""')/]+?)(\.\w+)",
                m =>
                    renames.TryGetValue(m.Groups[2].Value, out var to) ? m.Groups[1].Value + to + m.Groups[3].Value
                    : m.Value,
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        void Walk(JsonNode? n)
        {
            if (n is JsonObject o)
                foreach (var (k, v) in o.ToList())
                {
                    if (v is JsonValue sv && sv.GetValueKind() == System.Text.Json.JsonValueKind.String)
                    {
                        if (k == "image" && renames.TryGetValue(sv.ToString(), out var to)) o[k] = to;
                        else if (k == "styleSheet") o[k] = Css(sv.ToString());
                    }
                    else Walk(v);
                }
            else if (n is JsonArray a) foreach (var x in a) Walk(x);
        }
        Walk(r.ScreensSpec);
        r.Notes.Add(
            $"The template has images of the same name already: 2-source.json renames the old module's in the working copy ({string.Join(", ", renames.Select(kv => kv.Key + " -> " + kv.Value))}), so they are copied under the new name, and the translated screens, blocks and theme show them by it; the template's images stay.");
    }
}
