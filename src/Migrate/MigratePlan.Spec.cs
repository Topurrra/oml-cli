using System.Globalization;
using System.Text;
using System.Text.Json.Nodes;

namespace OmlCli.Migrate;

static partial class Migrate
{
    // 4-screens.json: client variables, then emails, blocks and screens (the non-null specs), applied to the new module
    // after 3-new-module.json.
    internal static JsonObject? ScreensSpec(Result r, IEnumerable<Item> items)
    {
        var spec = new JsonObject();
        if (r.ClientVariables.Count > 0) spec["clientVariables"] = r.ClientVariables.DeepClone();
        var scripts = new JsonArray();
        var merged = new JsonArray();
        var clientActions = new JsonArray();
        foreach (var (kind, key) in new[] { ("Email", "emails"), ("Block", "blocks"), ("Screen", "screens") })
        {
            var list =
                items.Where(i => i.S.Kind == kind && i.Spec is not null).Select(i => (JsonObject)i.Spec!.DeepClone())
                    .ToArray();
            // A screen's or block's own JavaScript (the translator leaves it in _javaScript): a script of the new
            // module, required by the element. server actions the translator made of consecutive server calls:
            // top-level serverActions
            foreach (var e in list)
                if (e["_serverActions"] is JsonArray sas)
                {
                    e.Remove("_serverActions"); foreach (var x in sas.ToList())
                    {
                        sas.Remove(x);
                        merged.Add(x);
                    }
                }
            foreach (var e in list)   // client functions the translator made (static entity reads): once per name
                if (e["_clientActions"] is JsonArray cas)
                {
                    e.Remove("_clientActions");
                    foreach (var x in cas.ToList())
                    {
                        cas.Remove(x);
                        if (!clientActions.OfType<JsonObject>().Any(c => S(c, "name") == S(x, "name")))
                            clientActions.Add(x);
                    }
                }
            foreach (var e in list)
                if (e["_javaScript"] is JsonValue js && S(e, "name") is { } en)
                {
                    e.Remove("_javaScript");
                    var script = $"{en}Script";
                    scripts.Add(
                        new JsonObject
                        {
                            ["name"] = script,
                            ["file"] = $"scripts/{script}.js",
                            ["_text"] = js.ToString()
                        });
                    e["requiredScripts"] = new JsonArray(script);
                }
            if (list.Length > 0) spec[key] = new JsonArray(list.Select(x => (JsonNode?)x).ToArray());
        }
        if (scripts.Count > 0) spec["scripts"] = scripts;
        if (merged.Count > 0) spec["serverActions"] = merged;
        // The session key of the server store: made once per browser when the app starts (a random UUID), kept in the
        // client variable SessionKey.
        if (r.Store is not null)
        {
            clientActions.Add(new JsonObject
            {
                ["name"] = "InitSessionKey",
                ["description"] = "Makes the key of the server-side session store once per browser (oml migrate).",
                ["flow"] = new JsonArray(
                    new JsonObject
                    {
                        ["kind"] = "if",
                        ["name"] = "HasKey",
                        ["condition"] = $"Client.{SessionKey} <> \"\"",
                        ["true"] = "End",
                        ["false"] = "NewKey"
                    },
                    new JsonObject
                    {
                        ["kind"] = "javaScript",
                        ["name"] = "NewKey",
                        ["outputs"] = new JsonArray(new JsonObject { ["name"] = "Key", ["type"] = "Text" }),
                        ["javaScript"] =
                            // The key is what separates one browser's stored values from another's, so the fallback for a page
                            // without randomUUID (a plain-HTTP page) still draws from the browser's secure generator.
                            "$parameters.Key = (window.crypto && crypto.randomUUID) ? crypto.randomUUID() : Array.from(crypto.getRandomValues(new Uint8Array(16)), function (b) { return ('0' + b.toString(16)).slice(-2); }).join('');",
                        ["next"] = "Keep"
                    },
                    new JsonObject
                    {
                        ["kind"] = "assign",
                        ["name"] = "Keep",
                        ["assign"] = new JsonObject { [$"Client.{SessionKey}"] = "NewKey.Key" },
                        ["next"] = "End"
                    }),
            });
            spec["systemEvents"] = new JsonObject { ["onApplicationReady"] = "InitSessionKey" };
        }
        if (clientActions.Count > 0) spec["clientActions"] = clientActions;
        // raised by the role checks of merged server actions
        if (merged.ToJsonString().Contains($"\"{ScreenTranslator.AccessDenied}\"", StringComparison.Ordinal))
            spec["exceptions"] = new JsonArray(ScreenTranslator.AccessDenied);
        return spec.Count == 0 ? null : spec;
    }

    static readonly string[] Statuses = ["translated", "partial", "worklist"];
    internal static SortedDictionary<string, int> StatusCounts(IEnumerable<Item> items)
    {
        var c = new SortedDictionary<string, int>(StringComparer.Ordinal);
        foreach (var s in Statuses) c[s] = items.Count(i => i.Status == s);
        return c;
    }
    internal static string Coverage(IReadOnlyList<Item> items) =>
        items.Count == 0 ? "screens: none to translate"
            : "screens: " + string.Join(
                ", ", Statuses.Select(s => $"{items.Count(i => i.Status == s)} {s}")) + $" of {items.Count}";

    internal static JsonArray ScreensPlan(IEnumerable<Item> items) =>
        new(
            items.Select(
                i => (JsonNode?)new JsonObject
                {
                    ["kind"] = i.S.Kind,
                    ["name"] = i.S.Name,
                    ["status"] = i.Status,
                    ["todo"] = i.Todo.Count
                }).ToArray());

    // 4-screens.md: a summary table, then a section per element that is partial or not built, with its todo as
    // checkboxes.
    internal static string ScreensMd(Result r, IReadOnlyList<Item> items, bool spec)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"# Screens, blocks and emails of {r.OldName} in the new module\n\n");
        sb.Append(
            "Read `oml doc traditional-to-reactive` first. "
                + (spec
                ? "`4-screens.json` holds what the translator built; apply it to the new module after `3-new-module.json`. " : "Nothing could be translated by code, so every element is a worklist item. ") + "A `partial` element is built with TODO stubs; a `worklist` element is not built: rebuild it from its description (`oml describe` of the original) and its raw export. Tick each item when it is built and checked.\n\n");
        sb.Append(
            CultureInfo.InvariantCulture,
            $"The entities stay in {r.OldName} and are read only for the new module. A write goes through a wrapper server action of {r.OldName} (public, with the inputs and outputs of the entity action), never through CreateX, UpdateX or DeleteX directly. Wrappers: {(r.WrapperNames.Count > 0 ? string.Join(", ", r.WrapperNames) : "none")}. If an element needs another one, add it to {r.OldName} the same way and reference it from the new module.\n\n");
        sb.Append("## Summary\n\n| Element | Kind | Status |\n|---|---|---|\n");
        foreach (var i in items) sb.Append(CultureInfo.InvariantCulture, $"| {i.S.Name} | {i.S.Kind} | {i.Status} |\n");
        if (items.Count == 0) sb.Append("| (the old module has no screens, blocks or emails) | | |\n");
        sb.Append(CultureInfo.InvariantCulture, $"\n{Coverage(items)}\n");
        foreach (var i in items.Where(i => i.Status != "translated"))
        {
            sb.Append(CultureInfo.InvariantCulture, $"\n## {i.S.Name} ({i.S.Kind.ToLowerInvariant()}, {i.Status})\n\n");
            if (i.S.Kind != "Email")
                sb.Append(
                    CultureInfo.InvariantCulture,
                    $"Flow {(i.S.Flow.Length > 0 ? i.S.Flow : "?")}; inputs: {(i.S.Inputs.Length > 0 ? string.Join(", ", i.S.Inputs) : "none")}; roles: {(i.S.Roles.Length > 0 ? string.Join(", ", i.S.Roles) : "none")}.\n\n");
            foreach (var t in i.Todo) sb.Append(CultureInfo.InvariantCulture, $"- [ ] {t}\n");
            if (i.Todo.Count == 0) sb.Append("- [ ] rebuild it\n");
            sb.Append($"\nDescription: `{i.S.File}`" + (i.Error is null ? $"; raw export: `{i.S.Export}`" : "") + "\n");
        }
        return sb.ToString();
    }
    // The Reactive layout block of a template: a block whose name starts with Layout; LayoutTopMenu, then
    // LayoutSideMenu, then the first.
    internal static string? PickLayout(JsonNode templateInspect)
    {
        var layouts =
            Names(templateInspect, "blocks").Where(n => n.StartsWith("Layout", StringComparison.Ordinal)).ToArray();
        return layouts.FirstOrDefault(n => n == "LayoutTopMenu") ?? layouts.FirstOrDefault(n => n == "LayoutSideMenu")
            ?? layouts.FirstOrDefault();
    }

    // The placeholder names in the export of a layout block: its Placeholder widgets (type Placeholder, with a name)
    // anywhere in the tree: in children, an If's true and false, a table's header and row, and the slots of a block
    // instance.
    internal static List<string> Placeholders(JsonNode? export)
    {
        var names = new List<string>();
        void Walk(JsonNode? n)
        {
            if (n is JsonObject o)
            {
                if (ScreenTranslator.IsPlaceholder(o) && S(o, "name") is { } name && !names.Contains(name))
                    names.Add(name);
                foreach (var kv in o) Walk(kv.Value);
            }
            else if (n is JsonArray a) foreach (var x in a) Walk(x);
        }
        Walk(export);
        return names;
    }
    internal static JsonObject ScreenProgress(JsonNode plan, JsonNode newInspect)
    {
        var have = new Dictionary<string, HashSet<string>>
        {
            ["Screen"] = Set(Names(newInspect, "screens")),
            ["Block"] = Set(Names(newInspect, "blocks")),
            ["Email"] = Set(Names(newInspect, "emails").Concat(Names(newInspect, "otherContent"))),
        };
        var rows = Rows(plan, "screens");
        var by = new JsonObject(); var parts = new List<string>();
        foreach (var st in Statuses)
        {
            var of = rows.Where(x => S(x, "status") == st).ToArray();
            var missing =
                of.Where(x => !(have.TryGetValue(S(x, "kind") ?? "", out var h) && h.Contains(S(x, "name") ?? "")))
                    .Select(x => S(x, "name")!).ToArray();
            by[st] = new JsonObject
            {
                ["total"] = of.Length,
                ["exist"] = of.Length - missing.Length,
                ["missing"] = Arr(missing)
            };
            parts.Add($"{st} {of.Length - missing.Length} of {of.Length}");
        }
        return new JsonObject
        {
            ["byStatus"] = by,
            ["line"] = "screens in the new module: " + string.Join("; ", parts)
        };
    }
}
