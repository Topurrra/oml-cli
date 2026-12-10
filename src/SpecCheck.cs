using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli;

// The key and type knowledge comes from the Spec record types in OmlCli.Core (src/Core/Apply.cs, Builder.cs, ...),
// read by reflection. Loading Core and reading those types needs no Service Studio assembly: the records only use
// System types. Only the parts that apply keeps as raw JsonElement (flow nodes, widgets, edits, platform elements)
// get a small hand-written shape check below; they hold no key lists except the edit operations.
sealed record SpecProp(string Name, string Json, Type Type, bool Required);

static class SpecModel
{
    static Assembly? core;
    static Assembly Core => core ??= Assembly.LoadFrom(Path.Combine(AppContext.BaseDirectory, "OmlCli.Core.dll"));

    public static Type Root => Type("Spec");
    public static Type Type(string name) => Core.GetType("OmlCli." + name, throwOnError: true)!;

    public static Type Unwrap(Type t) => Nullable.GetUnderlyingType(t) ?? t;
    public static bool IsList(Type t) => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(List<>);
    public static bool IsMap(Type t) => t.IsGenericType && t.GetGenericTypeDefinition() == typeof(Dictionary<,>);
    public static bool IsRecord(Type t) => t.GetMethod("<Clone>$") is not null;

    // A constructor parameter without a default value is a required key.
    public static List<SpecProp> Props(Type record) =>
        record.GetConstructors().Single().GetParameters()
            .Select(p => new SpecProp(p.Name!, char.ToLowerInvariant(p.Name![0]) + p.Name[1..], Unwrap(p.ParameterType), !p.HasDefaultValue))
            .ToList();
}

enum RawKind { Any, Flow, ProcessList, Named, Widgets, Edits, Object, Elements, OnException }

static class SpecShapes
{
    // How a JsonElement-typed spec member is read. Keyed by the member name, so a new typed record that
    // reuses a member name (Flow, Widgets, ...) is checked the same way with no change here.
    public static RawKind Kind(string member) => member switch
    {
        "Flow" or "Nodes" or "Preparation" => RawKind.Flow,
        "Processes" => RawKind.ProcessList,
        "Timers" or "Roles" or "SiteProperties" or "Aggregates" => RawKind.Named,
        "Widgets" or "Placeholders" => RawKind.Widgets,
        "Edits" => RawKind.Edits,
        "Module" => RawKind.Object,
        "Elements" => RawKind.Elements,
        "OnException" => RawKind.OnException,   // one OnExceptionSpec, or an array of them (one per UI flow)
        _ => RawKind.Any,
    };

    // The record of one onException entry (it lives in the Core assembly, reached like every spec record: from the root's assembly).
    public static Type OnExceptionType => SpecModel.Root.Assembly.GetType("OmlCli.OnExceptionSpec") ?? throw new InvalidOperationException("OnExceptionSpec is missing");

    public static readonly string[] NodeKinds =
    {
        "assign", "if", "forEach", "switch", "aggregate", "sql", "execute", "refreshData", "destination", "raiseException",
        "end", "jsonDeserialize", "jsonSerialize", "javaScript", "exceptionHandler", "comment", "message", "download",
        "excelToRecordList", "recordListToExcel", "sendEmail", "triggerEvent", "ajaxRefresh", "attachFile", "assert",
    };

    public static readonly string[] ProcessKinds = { "humanActivity", "automaticActivity", "decision", "end", "start", "wait", "conditionalStart", "executeProcess", "sendEmail", "comment" };

    // Keys a node of this kind cannot be built without (spec.md, "Logic and flows").
    public static readonly Dictionary<string, string[]> NodeRequired = new(StringComparer.OrdinalIgnoreCase)
    {
        ["execute"] = new[] { "action" },
        ["if"] = new[] { "condition", "true", "false" },
        ["destination"] = new[] { "screen" },
        ["raiseException"] = new[] { "exception" },
        ["triggerEvent"] = new[] { "event" },
        ["sendEmail"] = new[] { "email", "from", "to" },
    };

    // Edit operations (spec.md, "Edits"; the switch in src/Core/Edits.cs). Typed: the rest of the keys follow that record.
    public sealed record EditOp(string[] Required, string[] Optional, string? Typed = null);

    public static readonly Dictionary<string, EditOp> EditOps = new()
    {
        ["addExceptionHandler"] = new(new[] { "action", "flow" }, new string[0]),
        ["setAccess"] = new(new[] { "screen" }, new string[0], "AccessSpec"),
        ["insertNodes"] = new(new[] { "action", "after", "flow" }, new[] { "connector", "ifMissing", "branch" }),
        ["replaceNode"] = new(new[] { "element", "node" }, new string[0]),
        ["addWidgets"] = new(new[] { "screen", "widgets" }, new[] { "parent", "area", "index" }),
        ["replaceWidgets"] = new(new[] { "at", "widgets" }, new[] { "area" }),
        ["addVariables"] = new(new[] { "action" }, new string[0], "ActionSpec"),
        ["addParts"] = new(new[] { "screen" }, new string[0], "ScreenSpec"),
        ["set"] = new(new[] { "element", "properties" }, new[] { "type" }),
        ["add"] = new(new string[0], new[] { "parent", "type", "factory", "name", "args", "properties", "before", "after", "first", "last" }),
        ["remove"] = new(new[] { "element" }, new string[0]),
        ["move"] = new(new[] { "element" }, new[] { "before", "after", "first", "last", "index" }),
        ["rename"] = new(new[] { "element", "to" }, new string[0]),
        ["delete"] = new(new[] { "element" }, new[] { "allowDataLoss" }),
        ["addToAggregate"] = new(new[] { "aggregate" }, new[] { "sources", "joins", "filters", "sorts", "groupBy", "aggregates", "calculated", "groupFilters", "groupSorts", "groupCalculated" }),
        ["setArgs"] = new(new[] { "element", "args" }, new string[0]),
        ["repoint"] = new(new[] { "element", "action" }, new string[0]),
        ["rewrite"] = new(new[] { "element", "from", "to" }, new string[0]),
        ["connect"] = new(new[] { "element" }, new[] { "to", "connector" }),
    };

    // Value type of the non-string keys of an edit.
    public static readonly Dictionary<string, JsonValueKind> EditValueKinds = new()
    {
        ["flow"] = JsonValueKind.Array,
        ["widgets"] = JsonValueKind.Array,
        ["properties"] = JsonValueKind.Object,
        ["index"] = JsonValueKind.Number,
        ["first"] = JsonValueKind.True,
        ["last"] = JsonValueKind.True,
        ["allowDataLoss"] = JsonValueKind.True,
        ["ifMissing"] = JsonValueKind.True,
        ["node"] = JsonValueKind.Object,
        ["args"] = JsonValueKind.Object,
        ["sources"] = JsonValueKind.Array,
        ["joins"] = JsonValueKind.Array,
        ["filters"] = JsonValueKind.Array,
        ["sorts"] = JsonValueKind.Array,
        ["groupBy"] = JsonValueKind.Array,
        ["aggregates"] = JsonValueKind.Array,
        ["calculated"] = JsonValueKind.Array,
        ["groupFilters"] = JsonValueKind.Array,
        ["groupSorts"] = JsonValueKind.Array,
        ["groupCalculated"] = JsonValueKind.Array,
    };
}

sealed class SpecChecker
{
    readonly List<(string path, string message)> problems = new();
    public IReadOnlyList<(string path, string message)> Problems => problems;

    void Add(string path, string message) => problems.Add((path, message));
    static string Key(string path, string key) => path.Length == 0 ? key : $"{path}.{key}";
    static string Item(string path, int i) => $"{path}[{i}]";

    static string Describe(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => "a string",
        JsonValueKind.Number => "a number",
        JsonValueKind.True or JsonValueKind.False => "a boolean",
        JsonValueKind.Array => "an array",
        JsonValueKind.Object => "an object",
        _ => "null",
    };

    void Expect(string path, string what, JsonElement v) => Add(path, $"expected {what}, got {Describe(v)}");

    // A field that holds an expression string (a condition, an assignment value, an argument value, a widget value...):
    // check it parses. A non-string value is left to the shape check above.
    void Expression(string path, JsonElement v)
    {
        if (v.ValueKind != JsonValueKind.String) return;
        var parsed = Expressions.TryParse(v.GetString()!);
        if (!parsed.Ok) { Add(path, $"invalid expression: {parsed.Error?.Message}"); return; }
        // A list or record literal: Service Studio refuses it when it is set (ParserUnexpectedElement), in every place
        // (an assignment, an argument of any action, ListAppend's Element and an entity action's Source included), so
        // say so before.
        if (Expressions.FirstLiteral(v.GetString()!) is { } literal)
            literalsFound.Add((path, $"a {literal.Kind} literal ({(literal.Kind == "list" ? "[...]" : "{...}")}, at character {literal.Start + 1}) is refused by Service Studio (ParserUnexpectedElement): build a list with ListAppend{(literal.Kind == "record" ? ", a record by assigning its attributes" : "")}"));
    }

    // List and record literals found (path, message): problems.
    readonly List<(string path, string message)> literalsFound = new();

    static IEnumerable<(int i, JsonElement v)> ArrayItems(JsonElement spec, string key) =>
        spec.TryGetProperty(key, out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select((v, i) => (i, v)) : Enumerable.Empty<(int, JsonElement)>();

    static string Suggest(string wrong, IEnumerable<string> candidates, string noun = "key")
    {
        var best = candidates.Select(c => (c, d: SpecDocs.Distance(c.ToLowerInvariant(), wrong.ToLowerInvariant())))
            .OrderBy(x => x.d).FirstOrDefault();
        return best.c is not null && best.d <= Math.Max(1, wrong.Length / 3) ? $"; did you mean '{best.c}'?" : "";
    }

    public static IReadOnlyList<(string path, string message)> Check(string text)
    {
        var checker = new SpecChecker();
        JsonDocument doc;
        try { doc = JsonDocument.Parse(text, new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip }); }
        catch (JsonException e) { return new[] { ("$", $"Invalid spec JSON: {e.Message}") }; }
        if (JsonOutput.UnpairedSurrogatePath(System.Text.Json.Nodes.JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })) is { } bad) // the same check as apply
        { doc.Dispose(); return new[] { (bad, JsonOutput.UnpairedSurrogate) }; }
        using (doc)
        {
            checker.Record(doc.RootElement, SpecModel.Root, "", root: true);
            foreach (var (path, message) in checker.literalsFound) checker.Add(path, message);
            checker.Lint(doc.RootElement, "");
            checker.Indexes(doc.RootElement);
            if (checker.problems.Count == 0) checker.CallOutputs(doc.RootElement);
        }
        return checker.Problems;
    }

    // Values the shape check accepts but apply or the platform refuses, with the fix: a flow node named Start or End
    // (the flow's own nodes have those names), and "id" among a widget's HTML attributes (a reserved keyword).
    void Lint(JsonElement v, string path)
    {
        if (v.ValueKind == JsonValueKind.Array) { var i = 0; foreach (var e in v.EnumerateArray()) Lint(e, Item(path, i++)); return; }
        if (v.ValueKind != JsonValueKind.Object) return;
        if (v.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String && v.TryGetProperty("name", out var name)
            && name.ValueKind == JsonValueKind.String && name.GetString() is { } n && (n.Equals("Start", StringComparison.OrdinalIgnoreCase) || n.Equals("End", StringComparison.OrdinalIgnoreCase))
            && !kind.GetString()!.Equals(n, StringComparison.OrdinalIgnoreCase))
            Add(Key(path, "name"), $"'{n}' is the name of the flow's own {n} node; give this {kind.GetString()} node another name (for example '{n}Work')");
        foreach (var p in v.EnumerateObject())
        {
            if (p.Name.Equals("attributes", StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.Object && v.TryGetProperty("type", out _))
                foreach (var a in p.Value.EnumerateObject().Where(a => a.Name.Equals("id", StringComparison.OrdinalIgnoreCase)))
                    Add(Key(Key(path, p.Name), a.Name), "'id' is reserved (error InvalidHTMLAttribute_Id): the platform sets a widget's id. Give the widget a name and use Name.Id in expressions, or use a data- attribute");
            Lint(p.Value, Key(path, p.Name));
        }
    }

    // An index whose first column is a single reference attribute repeats the index the platform makes for every
    // foreign key: apply then saves nothing (error InvalidEntityIndex_DupIndexes).
    void Indexes(JsonElement root)
    {
        foreach (var (i, entity) in ArrayItems(root, "entities"))
        {
            var references = ArrayItems(entity, "attributes")
                .Where(a => a.v.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String && t.GetString()!.Trim().EndsWith(" Identifier", StringComparison.OrdinalIgnoreCase)
                            && a.v.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                .Select(a => a.v.GetProperty("name").GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (j, index) in ArrayItems(entity, "indexes"))
                if (index.TryGetProperty("attributes", out var cols) && cols.ValueKind == JsonValueKind.Array && cols.GetArrayLength() == 1
                    && cols[0].ValueKind == JsonValueKind.String && references.Contains(cols[0].GetString()!)
                    && !(index.TryGetProperty("unique", out var u) && u.ValueKind == JsonValueKind.True))
                    Add($"entities[{i}].indexes[{j}]", $"'{cols[0].GetString()}' is a reference: the platform already indexes it, and a second index on it alone is refused (InvalidEntityIndex_DupIndexes). Remove this index, or add more attributes to it");
        }
    }

    // Outputs of action calls that the spec itself can judge, so a check without --module catches them: an output
    // name the called action does not have (GetSupplier gives Record, not Supplier), and an assignment to a call's
    // output. Known outputs: the actions this spec defines, and the entity actions of the entities it defines.
    void CallOutputs(JsonElement root)
    {
        var outputs = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in new[] { "serverActions", "clientActions", "serviceActions" })
            foreach (var (_, action) in ArrayItems(root, key))
                if (Text(action, "name") is { } name)
                    outputs[name] = ArrayItems(action, "outputs").Select(o => Text(o.v, "name")).OfType<string>().ToArray();
        foreach (var key in new[] { "entities", "staticEntities" })
            foreach (var (_, entity) in ArrayItems(root, key))
                if (Text(entity, "name") is { } e)
                {
                    outputs.TryAdd("Create" + e, ["Id"]); outputs.TryAdd("CreateOrUpdate" + e, ["Id"]);
                    outputs.TryAdd("Get" + e, ["Record"]); outputs.TryAdd("Get" + e + "ForUpdate", ["Record"]);
                    outputs.TryAdd("Update" + e, []); outputs.TryAdd("Delete" + e, []);
                }
        if (outputs.Count > 0) Flows(root, "", outputs);
    }

    static string? Text(JsonElement o, string key) =>
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    // Every "flow" array in the spec (actions, screen and block actions, data actions).
    void Flows(JsonElement v, string path, Dictionary<string, string[]> outputs)
    {
        if (v.ValueKind == JsonValueKind.Array) { var i = 0; foreach (var e in v.EnumerateArray()) Flows(e, Item(path, i++), outputs); return; }
        if (v.ValueKind != JsonValueKind.Object) return;
        foreach (var p in v.EnumerateObject())
            if (p.Name == "flow" && p.Value.ValueKind == JsonValueKind.Array) Flow(p.Value, Key(path, p.Name), outputs);
            else Flows(p.Value, Key(path, p.Name), outputs);
    }

    static readonly HashSet<string> NotExpressions = new(StringComparer.OrdinalIgnoreCase) { "kind", "name", "next", "true", "false", "cycle", "action", "exception", "screen", "dataSource", "event", "type", "label", "comment", "text" };
    static readonly System.Text.RegularExpressions.Regex TextLiteral = new("\"(?:[^\"]|\"\")*\"");
    static readonly System.Text.RegularExpressions.Regex Member = new(@"(?<![\w.])([A-Za-z_]\w*)\.([A-Za-z_]\w*)");

    void Flow(JsonElement flow, string path, Dictionary<string, string[]> outputs)
    {
        var calls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // node name -> called action
        foreach (var node in flow.EnumerateArray())
            if (Text(node, "kind") == "execute" && Text(node, "name") is { } n && Text(node, "action") is { } a && outputs.ContainsKey(a.Split('.')[^1])) calls[n] = a.Split('.')[^1];
        if (calls.Count == 0) return;
        void Scan(string expression, string where)
        {
            foreach (System.Text.RegularExpressions.Match m in Member.Matches(TextLiteral.Replace(expression, "\"\"")))
            {
                if (!calls.TryGetValue(m.Groups[1].Value, out var action)) continue;
                var have = outputs[action];
                var wrong = m.Groups[2].Value;
                if (have.Contains(wrong, StringComparer.OrdinalIgnoreCase)) continue;
                Add(where, have.Length == 0 ? $"{m.Groups[1].Value} calls {action}, which has no outputs: '{m.Value}' does not exist"
                    : $"{m.Groups[1].Value} calls {action}, whose output{(have.Length > 1 ? "s are" : " is")} {string.Join(", ", have)}: write {m.Groups[1].Value}.{have[0]}{(have.Length > 1 ? " (or another output)" : "")}, not {m.Value}");
            }
        }
        var i = 0;
        foreach (var node in flow.EnumerateArray())
        {
            var at = Item(path, i++);
            if (node.ValueKind != JsonValueKind.Object) continue;
            foreach (var p in node.EnumerateObject())
            {
                if (NotExpressions.Contains(p.Name)) continue;
                if (p.Value.ValueKind == JsonValueKind.String) Scan(p.Value.GetString()!, Key(at, p.Name));
                else if (p.Value.ValueKind == JsonValueKind.Object)
                    foreach (var q in p.Value.EnumerateObject())
                    {
                        if (p.Name == "assign" && Member.Match(q.Name) is { Success: true } target && target.Index == 0 && calls.TryGetValue(target.Groups[1].Value, out var called))
                            Add(Key(Key(at, p.Name), q.Name), $"'{q.Name}' is an output of the {called} call, and outputs of a call are read-only: assign to a local variable or to an output of this action");
                        else if (p.Name == "assign") Scan(q.Name, Key(Key(at, p.Name), q.Name));
                        if (q.Value.ValueKind == JsonValueKind.String) Scan(q.Value.GetString()!, Key(Key(at, p.Name), q.Name));
                    }
            }
        }
    }


    // ---- typed values ----

    void Value(JsonElement v, Type type, string path, string member)
    {
        type = SpecModel.Unwrap(type);
        if (v.ValueKind == JsonValueKind.Null)
        {
            if (type.IsValueType && type != typeof(JsonElement)) Add(path, "must not be null");
            return;
        }
        if (type == typeof(string)) { if (v.ValueKind != JsonValueKind.String) Expect(path, "a string", v); }
        else if (type == typeof(bool)) { if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) Expect(path, "true or false", v); }
        else if (type == typeof(int)) { if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out _)) Expect(path, "a whole number", v); }
        else if (type == typeof(JsonElement)) Raw(v, member, path);
        else if (SpecModel.IsList(type))
        {
            var item = type.GetGenericArguments()[0];
            if (v.ValueKind != JsonValueKind.Array) { Expect(path, "an array", v); return; }
            if (item == typeof(JsonElement)) RawList(v, member, path);
            else { var i = 0; foreach (var e in v.EnumerateArray()) Value(e, item, Item(path, i++), member); }
        }
        else if (SpecModel.IsMap(type))
        {
            if (v.ValueKind != JsonValueKind.Object) { Expect(path, "an object", v); return; }
            foreach (var p in v.EnumerateObject()) Value(p.Value, type.GetGenericArguments()[1], Key(path, p.Name), member);
        }
        else if (SpecModel.IsRecord(type)) Record(v, type, path);
    }

    void Record(JsonElement v, Type type, string path, bool root = false, IEnumerable<string>? extra = null, bool requireAll = true)
    {
        if (v.ValueKind != JsonValueKind.Object) { Expect(path, "an object", v); return; }
        var props = SpecModel.Props(type);
        var known = props.Select(p => p.Json).Concat(extra ?? Enumerable.Empty<string>()).ToList();
        foreach (var p in v.EnumerateObject())
        {
            var prop = props.FirstOrDefault(x => x.Json.Equals(p.Name, StringComparison.OrdinalIgnoreCase));
            if (prop is null)
            {
                // Same rule as apply: keys starting with "_" or "$" are notes ("$schema" included).
                if (p.Name.StartsWith('_') || p.Name.StartsWith('$') || extra?.Contains(p.Name) == true) continue;
                if (type.Name == "VarSpec" && p.Name.ToLowerInvariant() is "length" or "maxlength")
                    Add(Key(path, p.Name), $"unknown key '{p.Name}'. An input, output or local has no length in OutSystems (only an entity or structure attribute has). Drop it, or set \"length\" on the entity or structure attribute that holds the value");
                else Add(Key(path, p.Name), $"unknown key '{p.Name}'{Suggest(p.Name, known)}");
            }
            else Value(p.Value, prop.Type, Key(path, p.Name), prop.Name);
        }
        if (!requireAll) return;
        foreach (var prop in props.Where(x => x.Required))
            if (!v.EnumerateObject().Any(p => p.Name.Equals(prop.Json, StringComparison.OrdinalIgnoreCase)))
                Add(path, $"missing required key '{prop.Json}'");
    }

    // ---- raw JSON members ----

    void Raw(JsonElement v, string member, string path)
    {
        switch (SpecShapes.Kind(member))
        {
            case RawKind.Object when v.ValueKind != JsonValueKind.Object: Expect(path, "an object", v); break;
            case RawKind.Elements when v.ValueKind == JsonValueKind.String && v.GetString() != "*":
                Add(path, "a string value must be \"*\" (all supported public elements); use an array of names otherwise"); break;
            case RawKind.Elements when v.ValueKind is not (JsonValueKind.String or JsonValueKind.Array): Expect(path, "\"*\" or an array of names", v); break;
            case RawKind.OnException when v.ValueKind == JsonValueKind.Array:
                var h = 0;
                foreach (var e in v.EnumerateArray()) Record(e, SpecShapes.OnExceptionType, Item(path, h++));
                break;
            case RawKind.OnException: Record(v, SpecShapes.OnExceptionType, path); break;
            case RawKind.Elements when v.ValueKind == JsonValueKind.Array:
                var i = 0;
                foreach (var e in v.EnumerateArray()) { if (e.ValueKind != JsonValueKind.String) Expect(Item(path, i), "a string", e); i++; }
                break;
        }
    }

    void RawList(JsonElement list, string member, string path)
    {
        switch (SpecShapes.Kind(member))
        {
            case RawKind.Flow: Flow(list, path, process: false, targets: true); break;
            case RawKind.ProcessList:
                var i = 0;
                foreach (var p in list.EnumerateArray())
                {
                    var at = Item(path, i++);
                    if (!Named(p, at)) continue;
                    if (p.TryGetProperty("flow", out var flow))
                    {
                        if (flow.ValueKind != JsonValueKind.Array) Expect(Key(at, "flow"), "an array", flow);
                        else Flow(flow, Key(at, "flow"), process: true, targets: true);
                    }
                }
                break;
            case RawKind.Named:
                var n = 0;
                foreach (var p in list.EnumerateArray())
                {
                    var at = Item(path, n++);
                    if (Named(p, at) && member == "Aggregates") Query(p, at);
                }
                break;
            case RawKind.Widgets: Widgets(list, path); break;
            case RawKind.Edits: Edits(list, path); break;
        }
    }

    bool Named(JsonElement item, string path)
    {
        if (item.ValueKind != JsonValueKind.Object) { Expect(path, "an object", item); return false; }
        if (!item.TryGetProperty("name", out var name)) { Add(path, "missing required key 'name'"); return false; }
        if (name.ValueKind != JsonValueKind.String) { Expect(Key(path, "name"), "a string", name); return false; }
        return true;
    }

    // The objects inside an aggregate's lists (sorts, groupBy, joins, ...): the same check apply runs, read from Core.
    void Query(JsonElement aggregate, string path)
    {
        var found = (List<string>)SpecModel.Type("QueryShapes").GetMethod("Problems", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new object[] { aggregate })!;
        foreach (var problem in found) Add(path, problem);
        // A sort on a grouped attribute: apply stores it as a group sort and says so; the check names the direct form.
        var grouped = SpecModel.Type("QueryShapes").GetMethod("GroupedSorts", BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, new object[] { aggregate })!;
        var moves = (System.Collections.IDictionary)grouped.GetType().GetField("Item1")!.GetValue(grouped)!;
        foreach (System.Collections.DictionaryEntry move in moves)
        {
            var (column, written) = ((string, string))move.Value!;
            Add(path, $"sorts[{move.Key}]: '{written}' names the column {column} of this grouped aggregate, so it is stored as a group sort. Write \"groupSorts\": [{{ \"attribute\": \"{column}\" }}] instead of it in \"sorts\"");
        }
        // Expressions inside an aggregate: filters and group filters are flat expression strings; joins carry a
        // condition; calculated aggregates carry an expression.
        foreach (var (i, f) in ArrayItems(aggregate, "filters")) Expression($"{path}.filters[{i}]", f);
        foreach (var (i, g) in ArrayItems(aggregate, "groupFilters")) Expression($"{path}.groupFilters[{i}]", g);
        foreach (var (i, j) in ArrayItems(aggregate, "joins"))
            if (j.ValueKind == JsonValueKind.Object && j.TryGetProperty("condition", out var cond))
                Expression($"{path}.joins[{i}].condition", cond);
        foreach (var key in new[] { "calculated", "groupCalculated" })
            foreach (var (i, c) in ArrayItems(aggregate, key))
                if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("expression", out var expr))
                    Expression($"{path}.{key}[{i}].expression", expr);
        QualifiedUse(aggregate, path);
    }

    // A source written "JWT.Supplier" is named Supplier in expressions: "JWT.Supplier.Name" is unknown to OutSystems.
    void QualifiedUse(JsonElement aggregate, string path)
    {
        var qualified = ArrayItems(aggregate, "sources").Where(s => s.v.ValueKind == JsonValueKind.String && s.v.GetString()!.Split(' ')[0].Contains('.'))
            .Select(s => s.v.GetString()!.Split(' ')[0]).ToList();
        if (qualified.Count == 0) return;
        void Look(string at, JsonElement v)
        {
            if (v.ValueKind != JsonValueKind.String) return;
            foreach (var q in qualified)
                if (System.Text.RegularExpressions.Regex.IsMatch(v.GetString()!, $@"(?<![\w.]){System.Text.RegularExpressions.Regex.Escape(q)}\."))
                    Add(at, $"'{q}.' in an expression: an expression names the entity without its module. Write '{q[(q.LastIndexOf('.') + 1)..]}.<Attribute>', not '{q}.<Attribute>'");
        }
        foreach (var key in new[] { "filters", "groupFilters", "groupBy" })
            foreach (var (i, f) in ArrayItems(aggregate, key))
            {
                Look($"{path}.{key}[{i}]", f);
                if (f.ValueKind == JsonValueKind.Object && f.TryGetProperty("attribute", out var a)) Look($"{path}.{key}[{i}].attribute", a);
            }
        foreach (var key in new[] { "sorts", "groupSorts", "aggregates" })
            foreach (var (i, s) in ArrayItems(aggregate, key))
                if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("attribute", out var a)) Look($"{path}.{key}[{i}].attribute", a);
        foreach (var (i, j) in ArrayItems(aggregate, "joins"))
            if (j.ValueKind == JsonValueKind.Object && j.TryGetProperty("condition", out var c)) Look($"{path}.joins[{i}].condition", c);
        foreach (var key in new[] { "calculated", "groupCalculated" })
            foreach (var (i, c) in ArrayItems(aggregate, key))
                if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("expression", out var x)) Look($"{path}.{key}[{i}].expression", x);
    }

    void Widgets(JsonElement list, string path)
    {
        var i = 0;
        foreach (var w in list.EnumerateArray())
        {
            var at = Item(path, i++);
            if (w.ValueKind != JsonValueKind.Object) { Expect(at, "an object", w); continue; }
            if (!w.TryGetProperty("type", out var type)) Add(at, "missing required key 'type'");
            else if (type.ValueKind != JsonValueKind.String) Expect(Key(at, "type"), "a string", type);
            // Expressions a widget carries: an Expression's value, an If's condition, a BlockInstance's argument values.
            var wType = type.ValueKind == JsonValueKind.String ? type.GetString()! : "";
            if (wType.Equals("Expression", StringComparison.OrdinalIgnoreCase) && w.TryGetProperty("value", out var value))
                Expression(Key(at, "value"), value);
            else if (wType.Equals("If", StringComparison.OrdinalIgnoreCase) && w.TryGetProperty("condition", out var cond))
                Expression(Key(at, "condition"), cond);
            else if (wType.Equals("BlockInstance", StringComparison.OrdinalIgnoreCase) && w.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
                foreach (var a in args.EnumerateObject())
                    if (a.Value.ValueKind == JsonValueKind.String) Expression(Key(Key(at, "args"), a.Name), a.Value);
            if (w.TryGetProperty("children", out var children))
            {
                if (children.ValueKind != JsonValueKind.Array) Expect(Key(at, "children"), "an array", children);
                else Widgets(children, Key(at, "children"));
            }
            if (w.TryGetProperty("placeholders", out var holders) && holders.ValueKind == JsonValueKind.Object)
                foreach (var h in holders.EnumerateObject())
                {
                    if (h.Value.ValueKind != JsonValueKind.Array) Expect(Key(Key(at, "placeholders"), h.Name), "an array", h.Value);
                    else Widgets(h.Value, Key(Key(at, "placeholders"), h.Name));
                }
        }
    }

    void Flow(JsonElement list, string path, bool process, bool targets)
    {
        var kinds = process ? SpecShapes.ProcessKinds.Concat(SpecShapes.NodeKinds).ToArray() : SpecShapes.NodeKinds;
        var nodes = new List<(JsonElement node, string at, string name)>();
        var seen = new HashSet<string>();
        var i = 0;
        foreach (var n in list.EnumerateArray())
        {
            var at = Item(path, i++);
            if (n.ValueKind != JsonValueKind.Object) { Expect(at, "an object", n); continue; }
            string? kind = null;
            if (!n.TryGetProperty("kind", out var k)) Add(at, "missing required key 'kind'");
            else if (k.ValueKind != JsonValueKind.String) Expect(Key(at, "kind"), "a string", k);
            else if (!kinds.Contains(kind = k.GetString()!, StringComparer.OrdinalIgnoreCase))
                Add(Key(at, "kind"), $"unknown node kind '{kind}'{Suggest(kind, kinds)}. Other kinds resolve as I<Kind>Node; see 'oml spec model-types \"OutSystems.Model.Logic.Nodes.I*Node\"'.");
            if (kind is not null && SpecShapes.NodeRequired.TryGetValue(kind, out var required) && !process)
                foreach (var key in required.Where(r => !n.TryGetProperty(r, out _))) Add(at, $"missing required key '{key}' for kind '{kind}'");
            if (n.TryGetProperty("name", out var nm) && nm.ValueKind != JsonValueKind.String) Expect(Key(at, "name"), "a string", nm);
            if (n.TryGetProperty("assign", out var assign) && assign.ValueKind != JsonValueKind.Object) Expect(Key(at, "assign"), "an object", assign);
            if (kind?.Equals("aggregate", StringComparison.OrdinalIgnoreCase) == true) Query(n, at);

            // Expressions a node carries: an if's condition, assignment values and argument values of any node.
            if (kind?.Equals("if", StringComparison.OrdinalIgnoreCase) == true && n.TryGetProperty("condition", out var cond))
                Expression(Key(at, "condition"), cond);
            if (n.TryGetProperty("assign", out var assignValues) && assignValues.ValueKind == JsonValueKind.Object)
                foreach (var a in assignValues.EnumerateObject())
                    if (a.Value.ValueKind == JsonValueKind.String) Expression(Key(Key(at, "assign"), a.Name), a.Value);
            if (n.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
                foreach (var a in args.EnumerateObject())
                    if (a.Value.ValueKind == JsonValueKind.String) Expression(Key(Key(at, "args"), a.Name), a.Value);

            // A node's name defaults to its kind; an execute node's to the called action.
            var name = nm.ValueKind == JsonValueKind.String ? nm.GetString()!
                : kind is null ? "" : kind.Equals("execute", StringComparison.OrdinalIgnoreCase) && n.TryGetProperty("action", out var act) && act.ValueKind == JsonValueKind.String
                    ? act.GetString()![(act.GetString()!.LastIndexOf('.') + 1)..] : kind;
            var isEnd = kind?.Equals("end", StringComparison.OrdinalIgnoreCase) == true && name == "End";
            if (name.Length > 0 && !isEnd && !seen.Add(name)) Add(Key(at, "name"), $"duplicate node name '{name}'; give each node in a flow a unique name");
            nodes.Add((n, at, name));
        }
        HandlerNames(nodes);
        if (!targets) return;
        var names = nodes.Select(x => x.name).Concat(new[] { "Start", "End" }).ToHashSet();
        foreach (var (n, at, _) in nodes)
        {
            foreach (var key in new[] { "next", "true", "false", "cycle", "otherwise" })
                if (n.TryGetProperty(key, out var t)) Target(t, Key(at, key), names);
            if (!n.TryGetProperty("cases", out var cases)) continue;
            if (cases.ValueKind != JsonValueKind.Array) { Expect(Key(at, "cases"), "an array", cases); continue; }
            var c = 0;
            foreach (var one in cases.EnumerateArray())
            {
                var cat = Item(Key(at, "cases"), c++);
                if (one.ValueKind != JsonValueKind.Object) Expect(cat, "an object", one);
                else
                {
                    if (one.TryGetProperty("next", out var t)) Target(t, Key(cat, "next"), names);
                    else Add(cat, "missing required key 'next'");
                    if (one.TryGetProperty("condition", out var cond)) Expression(Key(cat, "condition"), cond);
                }
            }
        }
    }

    // In a handler's path the exception is read through the handler's name; "AllExceptions" is the exception, not a node.
    void HandlerNames(List<(JsonElement node, string at, string name)> nodes)
    {
        static bool IsHandler(JsonElement n) => n.TryGetProperty("kind", out var k) && k.ValueKind == JsonValueKind.String && k.GetString()!.Equals("exceptionHandler", StringComparison.OrdinalIgnoreCase);
        if (nodes.Any(n => IsHandler(n.node) && n.name == "AllExceptions")) return; // a handler may really be named so
        string? handler = null;
        foreach (var (node, at, name) in nodes)
        {
            if (IsHandler(node)) { handler = name; continue; }
            if (handler is null) continue;
            void Scan(JsonElement v, string path)
            {
                if (v.ValueKind == JsonValueKind.String)
                {
                    if (System.Text.RegularExpressions.Regex.IsMatch(v.GetString()!, @"\bAllExceptions\."))
                        Add(path, $"'AllExceptions.' is not a name in this flow. In this handler's path write {handler}.ExceptionMessage");
                }
                else if (v.ValueKind == JsonValueKind.Object) foreach (var p in v.EnumerateObject()) Scan(p.Value, Key(path, p.Name));
            }
            foreach (var p in node.EnumerateObject().Where(p => p.Name is not ("kind" or "name" or "next"))) Scan(p.Value, Key(at, p.Name));
        }
    }

    void Target(JsonElement t, string path, HashSet<string> names)
    {
        if (t.ValueKind != JsonValueKind.String) { Expect(path, "a node name (string)", t); return; }
        var target = t.GetString()!;
        if (!names.Contains(target))
            Add(path, $"no node named '{target}' in this flow{Suggest(target, names)}");
    }

    void Edits(JsonElement list, string path)
    {
        var i = 0;
        foreach (var e in list.EnumerateArray())
        {
            var at = Item(path, i++);
            if (e.ValueKind != JsonValueKind.Object) { Expect(at, "an object", e); continue; }
            if (!e.TryGetProperty("op", out var op)) { Add(at, "missing required key 'op'"); continue; }
            if (op.ValueKind != JsonValueKind.String) { Expect(Key(at, "op"), "a string", op); continue; }
            if (!SpecShapes.EditOps.TryGetValue(op.GetString()!, out var def))
            {
                Add(Key(at, "op"), $"unknown edit op '{op.GetString()}'{Suggest(op.GetString()!, SpecShapes.EditOps.Keys)}. Valid: {string.Join(", ", SpecShapes.EditOps.Keys)}");
                continue;
            }
            var own = def.Required.Concat(def.Optional).Append("op").ToList();
            if (def.Typed is not null) Record(e, SpecModel.Type(def.Typed), at, extra: own, requireAll: false);
            else
                foreach (var p in e.EnumerateObject().Where(p => !own.Contains(p.Name)))
                    Add(Key(at, p.Name), $"unknown key '{p.Name}' for op '{op.GetString()}'{Suggest(p.Name, own)}");
            foreach (var key in def.Required.Where(r => !e.TryGetProperty(r, out _))) Add(at, $"missing required key '{key}' for op '{op.GetString()}'");
            foreach (var key in own.Where(k => k != "op" && e.TryGetProperty(k, out _)))
            {
                var v = e.GetProperty(key);
                if (SpecShapes.EditValueKinds.TryGetValue(key, out var want))
                {
                    var ok = want == JsonValueKind.True ? v.ValueKind is JsonValueKind.True or JsonValueKind.False : v.ValueKind == want;
                    if (!ok) Expect(Key(at, key), want switch { JsonValueKind.Array => "an array", JsonValueKind.Object => "an object", JsonValueKind.Number => "a number", _ => "true or false" }, v);
                }
                else if (v.ValueKind != JsonValueKind.String && !(key == "to" && v.ValueKind == JsonValueKind.Array)) Expect(Key(at, key), "a string", v);   // connect: "to" may list several next nodes
            }
            if (def.Required.Contains("flow") || def.Optional.Contains("flow"))
                if (e.TryGetProperty("flow", out var flow) && flow.ValueKind == JsonValueKind.Array)
                    Flow(flow, Key(at, "flow"), process: false, targets: false); // targets may name nodes already in the action
            if (e.TryGetProperty("widgets", out var widgets) && widgets.ValueKind == JsonValueKind.Array) Widgets(widgets, Key(at, "widgets"));
            if (op.GetString() == "addToAggregate") Query(e, at);
            if (op.GetString() == "setArgs" && e.TryGetProperty("args", out var args) && args.ValueKind == JsonValueKind.Object)
            {
                foreach (var a in args.EnumerateObject().Where(a => a.Value.ValueKind is not (JsonValueKind.String or JsonValueKind.Number or JsonValueKind.True or JsonValueKind.False)))
                    Expect(Key(Key(at, "args"), a.Name), "an expression string, a number or true/false", a.Value);
                foreach (var a in args.EnumerateObject().Where(a => a.Value.ValueKind == JsonValueKind.String))
                    Expression(Key(Key(at, "args"), a.Name), a.Value);
            }
        }
    }
}

// JSON Schema (draft 2020-12) from the same record types.
static class SpecSchema
{
    public static JsonObject Build()
    {
        var defs = new JsonObject();
        var descriptions = SpecDocs.KeyDescriptions();
        var root = Object(SpecModel.Root, defs, descriptions, root: true);
        root["$schema"] = "https://json-schema.org/draft/2020-12/schema";
        root["title"] = "oml apply spec";
        root["description"] = "Spec file for 'oml apply'. Every key is optional. Run 'oml spec <key>' for the reference of one key.";
        var props = (JsonObject)root["properties"]!;
        props["$schema"] = new JsonObject { ["type"] = "string" };
        root["$defs"] = defs;
        AddRawDefs(defs);
        return root;
    }

    static JsonObject Object(Type record, JsonObject defs, Dictionary<string, string> descriptions, bool root = false)
    {
        var props = new JsonObject();
        var required = new JsonArray();
        foreach (var p in SpecModel.Props(record))
        {
            var schema = For(p.Type, p.Name, defs);
            if (root && descriptions.TryGetValue(p.Json, out var d)) schema["description"] = $"{d} (oml spec {p.Json})";
            props[p.Json] = schema;
            if (p.Required) required.Add(p.Json);
        }
        var obj = new JsonObject { ["type"] = "object", ["properties"] = props, ["additionalProperties"] = false };
        if (required.Count > 0) obj["required"] = required;
        return obj;
    }

    static JsonObject For(Type type, string member, JsonObject defs)
    {
        type = SpecModel.Unwrap(type);
        // Code keys also take { "file": "relative/path" } (spec.md, "Code from files").
        if (type == typeof(string) && SpecFiles.Keys.Contains(member, StringComparer.OrdinalIgnoreCase))
            return new JsonObject
            {
                ["oneOf"] = new JsonArray(new JsonObject { ["type"] = "string" }, new JsonObject
                {
                    ["type"] = "object",
                    ["required"] = new JsonArray("file"),
                    ["properties"] = new JsonObject { ["file"] = new JsonObject { ["type"] = "string" } },
                    ["additionalProperties"] = false
                })
            };
        if (type == typeof(string)) return new JsonObject { ["type"] = "string" };
        if (type == typeof(bool)) return new JsonObject { ["type"] = "boolean" };
        if (type == typeof(int)) return new JsonObject { ["type"] = "integer" };
        if (type == typeof(JsonElement))
            return SpecShapes.Kind(member) switch
            {
                RawKind.Object => new JsonObject { ["type"] = "object" },
                RawKind.Elements => new JsonObject { ["oneOf"] = new JsonArray(new JsonObject { ["const"] = "*" }, new JsonObject { ["type"] = "array", ["items"] = new JsonObject { ["type"] = "string" } }) },
                RawKind.OnException => new JsonObject { ["oneOf"] = new JsonArray(For(SpecShapes.OnExceptionType, member, defs), new JsonObject { ["type"] = "array", ["items"] = For(SpecShapes.OnExceptionType, member, defs) }) },
                _ => new JsonObject(),
            };
        if (SpecModel.IsList(type))
        {
            var item = type.GetGenericArguments()[0];
            return new JsonObject { ["type"] = "array", ["items"] = item == typeof(JsonElement) ? RawItem(member) : For(item, member, defs) };
        }
        if (SpecModel.IsMap(type))
            return new JsonObject { ["type"] = "object", ["additionalProperties"] = For(type.GetGenericArguments()[1], member, defs) };
        if (!SpecModel.IsRecord(type)) return new JsonObject();
        if (!defs.ContainsKey(type.Name))
        {
            defs[type.Name] = new JsonObject(); // placeholder first: guards against a record that contains itself
            defs[type.Name] = Object(type, defs, new());
        }
        return new JsonObject { ["$ref"] = $"#/$defs/{type.Name}" };
    }

    static JsonObject RawItem(string member) => SpecShapes.Kind(member) switch
    {
        RawKind.Flow => Ref("FlowNode"),
        RawKind.ProcessList => Ref("Process"),
        RawKind.Named => Ref("Named"),
        RawKind.Widgets => Ref("Widget"),
        RawKind.Edits => Ref("Edit"),
        _ => new JsonObject(),
    };

    static JsonObject Ref(string name) => new() { ["$ref"] = $"#/$defs/{name}" };

    static JsonObject Str(params string[] examples) =>
        new() { ["type"] = "string", ["examples"] = new JsonArray(examples.Select(e => (JsonNode)e).ToArray()) };

    static void AddRawDefs(JsonObject defs)
    {
        defs["FlowNode"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("kind"),
            ["properties"] = new JsonObject { ["kind"] = Str(SpecShapes.NodeKinds), ["name"] = Str(), ["next"] = Str() },
        };
        defs["Named"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("name"),
            ["properties"] = new JsonObject { ["name"] = Str() },
        };
        defs["Process"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("name"),
            ["properties"] = new JsonObject
            {
                ["name"] = Str(),
                ["flow"] = new JsonObject
                {
                    ["type"] = "array",
                    ["items"] = new JsonObject
                    {
                        ["type"] = "object",
                        ["required"] = new JsonArray("kind"),
                        ["properties"] = new JsonObject { ["kind"] = Str(SpecShapes.ProcessKinds.Concat(SpecShapes.NodeKinds).ToArray()), ["name"] = Str(), ["next"] = Str() },
                    },
                },
            },
        };
        defs["Widget"] = new JsonObject
        {
            ["type"] = "object",
            ["required"] = new JsonArray("type"),
            ["properties"] = new JsonObject
            {
                ["type"] = Str("Container", "Expression", "Input", "Button", "Link", "Text", "If", "Form", "TableRecords", "BlockInstance"),
                ["children"] = new JsonObject { ["type"] = "array", ["items"] = Ref("Widget") },
            },
        };
        var ops = new JsonArray();
        foreach (var (op, def) in SpecShapes.EditOps)
        {
            var properties = new JsonObject { ["op"] = new JsonObject { ["const"] = op } };
            foreach (var key in def.Required.Concat(def.Optional))
                properties[key] = SpecShapes.EditValueKinds.TryGetValue(key, out var kind)
                    ? new JsonObject { ["type"] = kind switch { JsonValueKind.Array => "array", JsonValueKind.Object => "object", JsonValueKind.Number => "integer", _ => "boolean" } }
                    : new JsonObject { ["type"] = "string" };
            ops.Add(new JsonObject
            {
                ["properties"] = properties,
                ["required"] = new JsonArray(new[] { "op" }.Concat(def.Required).Select(r => (JsonNode)r).ToArray()),
            });
        }
        defs["Edit"] = new JsonObject { ["type"] = "object", ["required"] = new JsonArray("op"), ["oneOf"] = ops };
    }
}
