using System.Reflection;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Specs;

sealed partial class SpecChecker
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
            literalsFound.Add(
                (
                    path,
                    $"a {literal.Kind} literal ({(literal.Kind == "list" ? "[...]" : "{...}")}, at character {literal.Start + 1}) is refused by Service Studio (ParserUnexpectedElement): build a list with ListAppend{(literal.Kind == "record" ? ", a record by assigning its attributes" : "")}"));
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
        if (JsonOutput.UnpairedSurrogatePath(
            System.Text.Json.Nodes.JsonNode.Parse(
                text,
                documentOptions: new JsonDocumentOptions
                {
                    CommentHandling = JsonCommentHandling.Skip
                })) is { } bad) // the same check as apply
        { doc.Dispose(); return new[] { (bad, JsonOutput.UnpairedSurrogate) }; }
        using (doc)
        {
            checker.Record(doc.RootElement, SpecModel.Root, "", root: true);
            foreach (var (path, message) in checker.literalsFound) checker.Add(path, message);
            checker.Lint(doc.RootElement, "");
            checker.Indexes(doc.RootElement);
            if (checker.problems.Count == 0) checker.CallOutputs(doc.RootElement);
            // Last: a warning is not a problem, and must not stop the checks that run only on a clean spec.
            checker.SecretDefaults(doc.RootElement);
        }
        return checker.Problems;
    }

    // A site property marked secret that also gives a default: warning only (apply still sets it, and never prints it).
    // Service Studio's own MCP never merges a secret default; the value belongs in Service Center, per environment.
    void SecretDefaults(JsonElement root)
    {
        foreach (var (i, p) in ArrayItems(root, "siteProperties"))
        {
            if (p.ValueKind != JsonValueKind.Object || !p.TryGetProperty("default", out _)) continue;
            var secret = p.EnumerateObject().Any(
                x => (x.Name.Equals("secret", StringComparison.OrdinalIgnoreCase)
                    || x.Name.Equals("isSecret", StringComparison.OrdinalIgnoreCase))
                    && x.Value.ValueKind == JsonValueKind.True);
            if (!secret) continue;
            var name = p.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String ? n.GetString() : "?";
            Add(
                Key(Item("siteProperties", i), "default"),
                $"warning site property {name} is secret and gives a default: Service Studio's own MCP never merges a secret site property's default, and oml never prints it, and the build refuses a secret property that has a default (SecretSitePropertyHasDefaultValue). Drop \"default\" from the spec and set the value per environment in Service Center.");
        }
    }

    // Values the shape check accepts but apply or the platform refuses, with the fix: a flow node named Start or End
    // (the flow's own nodes have those names), and "id" among a widget's HTML attributes (a reserved keyword).
    void Lint(JsonElement v, string path)
    {
        if (v.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var e in v.EnumerateArray()) Lint(e, Item(path, i++));
            return;
        }
        if (v.ValueKind != JsonValueKind.Object) return;
        if (v.TryGetProperty("kind", out var kind) && kind.ValueKind == JsonValueKind.String
            && v.TryGetProperty("name", out var name)
            && name.ValueKind == JsonValueKind.String && name.GetString() is { } n
                && (n.Equals("Start", StringComparison.OrdinalIgnoreCase)
                || n.Equals("End", StringComparison.OrdinalIgnoreCase))
            && !kind.GetString()!.Equals(n, StringComparison.OrdinalIgnoreCase))
            Add(
                Key(path, "name"),
                $"'{n}' is the name of the flow's own {n} node; give this {kind.GetString()} node another name (for example '{n}Work')");
        foreach (var p in v.EnumerateObject())
        {
            if (p.Name.Equals("attributes", StringComparison.OrdinalIgnoreCase)
                && p.Value.ValueKind == JsonValueKind.Object && v.TryGetProperty("type", out _))
                foreach (var a in p.Value.EnumerateObject()
                    .Where(a => a.Name.Equals("id", StringComparison.OrdinalIgnoreCase)))
                    Add(
                        Key(Key(path, p.Name), a.Name),
                        "'id' is reserved (error InvalidHTMLAttribute_Id): the platform sets a widget's id. Give the widget a name and use Name.Id in expressions, or use a data- attribute");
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
                .Where(
                    a =>
                        a.v.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                        && t.GetString()!.Trim().EndsWith(" Identifier", StringComparison.OrdinalIgnoreCase)
                            && a.v.TryGetProperty("name", out var n) && n.ValueKind == JsonValueKind.String)
                .Select(a => a.v.GetProperty("name").GetString()!).ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var (j, index) in ArrayItems(entity, "indexes"))
                if (index.TryGetProperty("attributes", out var cols) && cols.ValueKind == JsonValueKind.Array
                    && cols.GetArrayLength() == 1
                    && cols[0].ValueKind == JsonValueKind.String && references.Contains(cols[0].GetString()!)
                    && !(index.TryGetProperty("unique", out var u) && u.ValueKind == JsonValueKind.True))
                    Add(
                        $"entities[{i}].indexes[{j}]",
                        $"'{cols[0].GetString()}' is a reference: the platform already indexes it, and a second index on it alone is refused (InvalidEntityIndex_DupIndexes). Remove this index, or add more attributes to it");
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
                    outputs[name] =
                        ArrayItems(action, "outputs").Select(o => Text(o.v, "name")).OfType<string>().ToArray();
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
        o.ValueKind == JsonValueKind.Object && o.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String
            ? v.GetString() : null;

    // Every "flow" array in the spec (actions, screen and block actions, data actions).
    void Flows(JsonElement v, string path, Dictionary<string, string[]> outputs)
    {
        if (v.ValueKind == JsonValueKind.Array)
        {
            var i = 0;
            foreach (var e in v.EnumerateArray()) Flows(e, Item(path, i++), outputs);
            return;
        }
        if (v.ValueKind != JsonValueKind.Object) return;
        foreach (var p in v.EnumerateObject())
            if (p.Name == "flow" && p.Value.ValueKind == JsonValueKind.Array) Flow(p.Value, Key(path, p.Name), outputs);
            else Flows(p.Value, Key(path, p.Name), outputs);
    }

    static readonly HashSet<string> NotExpressions = new(StringComparer.OrdinalIgnoreCase)
    {
        "kind",
        "name",
        "next",
        "true",
        "false",
        "cycle",
        "action",
        "exception",
        "screen",
        "dataSource",
        "event",
        "type",
        "label",
        "comment",
        "text"
    };
    static readonly System.Text.RegularExpressions.Regex TextLiteral = new("\"(?:[^\"]|\"\")*\"");
    static readonly System.Text.RegularExpressions.Regex Member = new(@"(?<![\w.])([A-Za-z_]\w*)\.([A-Za-z_]\w*)");

    void Flow(JsonElement flow, string path, Dictionary<string, string[]> outputs)
    {
        var calls = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);   // node name -> called action
        foreach (var node in flow.EnumerateArray())
            if (Text(node, "kind") == "execute" && Text(node, "name") is { } n && Text(node, "action") is { } a
                && outputs.ContainsKey(a.Split('.')[^1])) calls[n] = a.Split('.')[^1];
        if (calls.Count == 0) return;
        void Scan(string expression, string where)
        {
            foreach (System.Text.RegularExpressions.Match m in Member.Matches(TextLiteral.Replace(expression, "\"\"")))
            {
                if (!calls.TryGetValue(m.Groups[1].Value, out var action)) continue;
                var have = outputs[action];
                var wrong = m.Groups[2].Value;
                if (have.Contains(wrong, StringComparer.OrdinalIgnoreCase)) continue;
                Add(
                    where,
                    have.Length == 0
                        ? $"{m.Groups[1].Value} calls {action}, which has no outputs: '{m.Value}' does not exist"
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
                        if (p.Name == "assign" && Member.Match(q.Name) is { Success: true } target && target.Index == 0
                            && calls.TryGetValue(target.Groups[1].Value, out var called))
                            Add(
                                Key(Key(at, p.Name), q.Name),
                                $"'{q.Name}' is an output of the {called} call, and outputs of a call are read-only: assign to a local variable or to an output of this action");
                        else if (p.Name == "assign") Scan(q.Name, Key(Key(at, p.Name), q.Name));
                        if (q.Value.ValueKind == JsonValueKind.String)
                            Scan(q.Value.GetString()!, Key(Key(at, p.Name), q.Name));
                    }
            }
        }
    }


    void Value(JsonElement v, Type type, string path, string member)
    {
        type = SpecModel.Unwrap(type);
        if (v.ValueKind == JsonValueKind.Null)
        {
            if (type.IsValueType && type != typeof(JsonElement)) Add(path, "must not be null");
            return;
        }
        if (type == typeof(string)) { if (v.ValueKind != JsonValueKind.String) Expect(path, "a string", v); }
        else if (type == typeof(bool))
        {
            if (v.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) Expect(path, "true or false", v);
        }
        else if (type == typeof(int))
        {
            if (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out _)) Expect(path, "a whole number", v);
        }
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
            foreach (var p in v.EnumerateObject())
                Value(p.Value, type.GetGenericArguments()[1], Key(path, p.Name), member);
        }
        else if (SpecModel.IsRecord(type)) Record(v, type, path);
    }

    void Record(
        JsonElement v,
        Type type,
        string path,
        bool root = false,
        IEnumerable<string>? extra = null,
        bool requireAll = true)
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
                    Add(
                        Key(path, p.Name),
                        $"unknown key '{p.Name}'. An input, output or local has no length in OutSystems (only an entity or structure attribute has). Drop it, or set \"length\" on the entity or structure attribute that holds the value");
                else Add(Key(path, p.Name), $"unknown key '{p.Name}'{Suggest(p.Name, known)}");
            }
            else Value(p.Value, prop.Type, Key(path, p.Name), prop.Name);
        }
        if (!requireAll) return;
        foreach (var prop in props.Where(x => x.Required))
            if (!v.EnumerateObject().Any(p => p.Name.Equals(prop.Json, StringComparison.OrdinalIgnoreCase)))
                Add(path, $"missing required key '{prop.Json}'");
    }

    void Raw(JsonElement v, string member, string path)
    {
        switch (SpecShapes.Kind(member))
        {
            case RawKind.Object when v.ValueKind != JsonValueKind.Object: Expect(path, "an object", v); break;
            case RawKind.Elements when v.ValueKind == JsonValueKind.String && v.GetString() != "*":
                Add(
                    path,
                    "a string value must be \"*\" (all supported public elements); use an array of names otherwise");
                break;
            case RawKind.Elements when v.ValueKind is not (JsonValueKind.String or JsonValueKind.Array):
                Expect(path, "\"*\" or an array of names", v);
                break;
            case RawKind.OnException when v.ValueKind == JsonValueKind.Array:
                var h = 0;
                foreach (var e in v.EnumerateArray()) Record(e, SpecShapes.OnExceptionType, Item(path, h++));
                break;
            case RawKind.OnException: Record(v, SpecShapes.OnExceptionType, path); break;
            case RawKind.Elements when v.ValueKind == JsonValueKind.Array:
                var i = 0;
                foreach (var e in v.EnumerateArray())
                {
                    if (e.ValueKind != JsonValueKind.String) Expect(Item(path, i), "a string", e);
                    i++;
                }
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
        foreach (var problem in SpecModel.Core.QueryProblems(aggregate)) Add(path, problem);
        // A sort on a grouped attribute: apply stores it as a group sort and says so; the check names the direct form.
        foreach (var (index, (column, written)) in SpecModel.Core.GroupedSortMoves(aggregate))
        {
            Add(
                path,
                $"sorts[{index}]: '{written}' names the column {column} of this grouped aggregate, so it is stored as a group sort. Write \"groupSorts\": [{{ \"attribute\": \"{column}\" }}] instead of it in \"sorts\"");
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
        var qualified =
            ArrayItems(aggregate, "sources")
                .Where(s => s.v.ValueKind == JsonValueKind.String && s.v.GetString()!.Split(' ')[0].Contains('.'))
            .Select(s => s.v.GetString()!.Split(' ')[0]).ToList();
        if (qualified.Count == 0) return;
        void Look(string at, JsonElement v)
        {
            if (v.ValueKind != JsonValueKind.String) return;
            foreach (var q in qualified)
                if (System.Text.RegularExpressions.Regex.IsMatch(
                    v.GetString()!, $@"(?<![\w.]){System.Text.RegularExpressions.Regex.Escape(q)}\."))
                    Add(
                        at,
                        $"'{q}.' in an expression: an expression names the entity without its module. Write '{q[(q.LastIndexOf('.') + 1)..]}.<Attribute>', not '{q}.<Attribute>'");
        }
        foreach (var key in new[] { "filters", "groupFilters", "groupBy" })
            foreach (var (i, f) in ArrayItems(aggregate, key))
            {
                Look($"{path}.{key}[{i}]", f);
                if (f.ValueKind == JsonValueKind.Object && f.TryGetProperty("attribute", out var a))
                    Look($"{path}.{key}[{i}].attribute", a);
            }
        foreach (var key in new[] { "sorts", "groupSorts", "aggregates" })
            foreach (var (i, s) in ArrayItems(aggregate, key))
                if (s.ValueKind == JsonValueKind.Object && s.TryGetProperty("attribute", out var a))
                    Look($"{path}.{key}[{i}].attribute", a);
        foreach (var (i, j) in ArrayItems(aggregate, "joins"))
            if (j.ValueKind == JsonValueKind.Object && j.TryGetProperty("condition", out var c))
                Look($"{path}.joins[{i}].condition", c);
        foreach (var key in new[] { "calculated", "groupCalculated" })
            foreach (var (i, c) in ArrayItems(aggregate, key))
                if (c.ValueKind == JsonValueKind.Object && c.TryGetProperty("expression", out var x))
                    Look($"{path}.{key}[{i}].expression", x);
    }
}
