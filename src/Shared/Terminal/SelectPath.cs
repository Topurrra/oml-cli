using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.Shared.Terminal;

// `--select <path>`: the part of a command's JSON output an agent asked for, with no jq and no pipe (so it works from
// PowerShell, cmd, bash, `oml batch`, `oml mcp` and `oml code` alike). The command runs and prints as always; its
// output is selected afterwards, in one place per route (Program.Main, RunStep, McpServer). No --select: nothing here
// runs.
//
// Syntax (also the usage line in CliUsage):
//   a.b.c  [n]  [-n]  [*]  [?field=value]  [?field!=value]  {a,b}  {key:path}  keys  length
// A projection starts at [*] or a filter: the rest of the path maps over the items; [*] and filters inside a projection
// flatten. Right after [*] or a filter, [n] and length act on the list itself (the first match, the count); later they
// act on each item.
internal sealed class SelectError(string message) : Exception(message);

internal static class SelectPath
{
    public const string Option = "--select";
    public const string Syntax = "a.b.c [n] [-n] [*] [?field=value] [?field!=value] {a,b} {key:path} keys length";

    // The arguments without --select <path> (or --select=<path>), and the path; null when the option is not there.
    // A --select with no path is an error that says what to give.
    public static string[] Take(string[] args, out string? path)
    {
        path = null;
        if (!Has(args)) return args;
        var rest = new List<string>(args.Length);
        for (var i = 0; i < args.Length; i++)
        {
            var a = args[i];
            if (a == Option)
            {
                path = i + 1 < args.Length ? args[++i] : null;
            }
            else if (a.StartsWith(Option + "=", StringComparison.Ordinal)) path = a[(Option.Length + 1)..];
            else
            {
                rest.Add(a);
                continue;
            }
            if (string.IsNullOrWhiteSpace(path))
                throw new SelectError(
                    $"--select needs a path after it, for example --select screens[*].name. Syntax: {Syntax}");
        }
        return [.. rest];
    }

    // Like Take, for a check that only needs the command itself: never throws.
    public static string[] Strip(string[] args)
    {
        try { return Take(args, out _); }
        catch (SelectError) { return args.Where(a => a != Option).ToArray(); }
    }

    public static bool Has(string[] args)
    {
        foreach (var a in args)
            if (a == Option || a.StartsWith(Option + "=", StringComparison.Ordinal)) return true;
        return false;
    }

    // What a command printed, selected: (exit code, text for stdout). An error answer ({"error": ...}) is kept whole
    // and keeps the command's exit code; a path that fits nothing, or output that is not JSON, is exit 2 with the fix.
    public static (int Code, string Text) Apply(string path, int code, string stdout)
    {
        var text = stdout.Trim();
        // A command that failed before printing JSON (its usage or error went to stderr, or is plain text) keeps its
        // own answer and exit code: --select has nothing to select, and its own message would hide the real problem.
        if (code != 0 && (text.Length == 0 || text[0] is not ('{' or '['))) return (code, stdout);
        if (text.Length == 0)
            return (
                2,
                Error(
                    "--select works on commands that print JSON, and this one printed nothing. Run it without --select to see what it prints."));
        JsonNode? root;
        try { root = JsonNode.Parse(text, null, new JsonDocumentOptions { MaxDepth = 1024 }); }
        catch (JsonException)
        {
            return (
                2,
                Error(
                    "--select works on commands that print JSON, and this one printed text. Run it without --select, or read the text as it is."));
        }
        if (root is JsonObject { } o && o["error"] is not null) return (code, text);
        return ApplyParsed(path, code, root);
    }

    // CLI and MCP have already checked for command errors before selecting a JSON result.
    internal static (int Code, string Text) ApplyParsed(string path, int code, JsonNode? root)
    {
        try { return (code, Write(Evaluate(root, path))); }
        catch (SelectError e) { return (2, Error(e.Message)); }
    }

    static string Error(string message) => JsonOutput.Serialize(new { error = message });
    static string Write(JsonNode? node) =>
        node is null ? "null" : JsonOutput.Write(node);

    enum Kind { Name, Index, All, Filter, Pick }

    // After a projection a suffix may run on each item instead of on the saved array.
    internal static bool HasProjection(string path) => Parse(path).Any(s => s.Kind is Kind.All or Kind.Filter);

    sealed record Segment(
        Kind Kind,
        int Start,
        string Name = "",
        int Index = 0,
        string[]? Names = null,
        string[]? Field = null,
        bool Negate = false,
        string Value = "",
        Alias?[]? Subs = null);

    sealed record Alias(string Path, List<Segment> Segments);

    static List<Segment> Parse(string path)
    {
        var segments = new List<Segment>();
        var s = path.Trim();
        var i = 0;
        if (s.Length > 0 && s[0] == '.') i++;
        while (i < s.Length)
        {
            var start = i;
            var c = s[i];
            if (c == '.')
            {
                i++;
                if (i >= s.Length) throw Bad(s, i, "the path ends with '.'");
                if (s[i] is '.') throw Bad(s, i, "'..' has no name between the dots");
                if (s[i] is not ('[' or '{' or '"') && IsStop(s[i]))
                    throw Bad(s, i, $"expected a name after '.', found '{s[i]}'");
                continue;
            }
            if (c == '[') { segments.Add(Bracket(s, ref i)); continue; }
            if (c == '{') { segments.Add(Pick(s, ref i)); continue; }
            if (c == '"') { segments.Add(new Segment(Kind.Name, start, Name: Quoted(s, ref i))); continue; }
            if (IsStop(c)) throw Bad(s, i, $"unexpected '{c}'");
            var end = i;
            while (end < s.Length && !IsStop(s[end])) end++;
            var name = s[i..end].Trim();
            if (name.Length == 0) throw Bad(s, i, "expected a name");
            segments.Add(new Segment(Kind.Name, start, Name: name));
            i = end;
        }
        return segments;
    }

    static bool IsStop(char c) => c is '.' or '[' or ']' or '{' or '}' or ',' or '"';

    static SelectError Bad(string s, int at, string what) =>
        new($"--select: {what} (at position {at + 1} of '{s}'). Syntax: {Syntax}");

    // A "..." text from the opening quote; \" and \\ are escapes. i ends after the closing quote.
    static string Quoted(string s, ref int i)
    {
        var quote = s[i];
        var open = i++;
        var sb = new StringBuilder();
        while (i < s.Length && s[i] != quote)
        {
            if (s[i] == '\\' && i + 1 < s.Length && s[i + 1] == quote || s[i] == '\\' && i + 1 < s.Length
                && s[i + 1] == '\\') i++;
            sb.Append(s[i++]);
        }
        if (i >= s.Length) throw Bad(s, open, $"the {quote} quote is never closed");
        i++;
        return sb.ToString();
    }

    static Segment Bracket(string s, ref int i)
    {
        var start = i++;
        if (i >= s.Length) throw Bad(s, start, "'[' is never closed");
        if (s[i] == '*')
        {
            i++;
            Expect(s, ref i, ']', start);
            return new Segment(Kind.All, start);
        }
        if (s[i] == '"')
        {
            var name = Quoted(s, ref i);
            Expect(s, ref i, ']', start);
            return new Segment(Kind.Name, start, Name: name);
        }
        if (s[i] == '?') { i++; return Filter(s, ref i, start); }
        var close = s.IndexOf(']', i);
        if (close < 0) throw Bad(s, start, "'[' is never closed");
        var digits = s[i..close].Trim();
        if (!int.TryParse(
            digits,
            System.Globalization.NumberStyles.AllowLeadingSign,
            System.Globalization.CultureInfo.InvariantCulture,
            out var index))
            throw Bad(s, i, $"'[{digits}]' is not an index. Use [n], [-n], [*] or [?field=value]");
        i = close + 1;
        return new Segment(Kind.Index, start, Index: index);
    }

    static void Expect(string s, ref int i, char c, int open)
    {
        if (i >= s.Length || s[i] != c)
            throw Bad(
                s,
                i >= s.Length ? open : i,
                i >= s.Length ? $"expected '{c}' and the path ended" : $"expected '{c}', found '{s[i]}'");
        i++;
    }

    static Segment Filter(string s, ref int i, int start)
    {
        var at = i;
        var negate = false;
        var field = new StringBuilder();
        var found = false;
        while (i < s.Length && s[i] != ']')
        {
            if (s[i] == '!' && i + 1 < s.Length && s[i + 1] == '=') { negate = true; i += 2; found = true; break; }
            if (s[i] == '=') { i++; found = true; break; }
            field.Append(s[i++]);
        }
        var name = field.ToString().Trim();
        if (!found || name.Length == 0) throw Bad(s, at, "a filter is [?field=value] or [?field!=value]");
        if (i < s.Length && s[i] == '=') i++;   // == is accepted as =
        while (i < s.Length && s[i] == ' ') i++;
        string value;
        if (i < s.Length && s[i] is '"' or '\'') value = Quoted(s, ref i);
        else
        {
            var close = s.IndexOf(']', i);
            if (close < 0) throw Bad(s, start, "'[' is never closed");
            value = s[i..close].Trim();
            i = close;
        }
        while (i < s.Length && s[i] == ' ') i++;
        Expect(s, ref i, ']', start);
        return new Segment(
            Kind.Filter, start, Field: name.Split('.', StringSplitOptions.TrimEntries), Negate: negate, Value: value);
    }

    // {a,b} keeps fields; {key:path} adds `key` with the value of `path` run on the item (path may use [*], [n],
    // filters and further picks, e.g. {names:actions[*].id}).
    static Segment Pick(string s, ref int i)
    {
        var start = i++;
        var names = new List<string>();
        var subs = new List<Alias?>();
        while (true)
        {
            while (i < s.Length && s[i] == ' ') i++;
            if (i >= s.Length) throw Bad(s, start, "'{' is never closed");
            Alias? sub = null;
            if (s[i] == '"')
            {
                names.Add(Quoted(s, ref i));
                while (i < s.Length && s[i] == ' ') i++;
                if (i < s.Length && s[i] == ':') sub = SubPath(s, ref i);
            }
            else
            {
                var end = i;
                while (end < s.Length && s[end] is not (',' or '}' or '"' or '{' or '[' or ']' or ':')) end++;
                var name = s[i..end].Trim();
                if (name.Length == 0) throw Bad(s, i, "expected a field name inside { }");
                names.Add(name);
                i = end;
                if (i < s.Length && s[i] == ':') sub = SubPath(s, ref i);
            }
            subs.Add(sub);
            while (i < s.Length && s[i] == ' ') i++;
            if (i >= s.Length) throw Bad(s, start, "'{' is never closed");
            if (s[i] == ',') { i++; continue; }
            if (s[i] == '}') { i++; break; }
            throw Bad(s, i, $"expected ',' or '}}', found '{s[i]}'");
        }
        return new Segment(Kind.Pick, start, Names: [.. names], Subs: [.. subs]);
    }

    // The path after ':' in a pick entry, up to the ',' or '}' that ends the entry (brackets, braces and quotes nest).
    // i is at ':' and ends at the ',' or '}'. The path is parsed here so bad syntax is reported before anything runs.
    static Alias SubPath(string s, ref int i)
    {
        var colon = i++;
        var from = i;
        var depth = 0;
        while (i < s.Length)
        {
            var c = s[i];
            if (c == '"') { Quoted(s, ref i); continue; }
            if (c is '[' or '{') depth++;
            else if (c == ']') depth--;
            else if (c == '}')
            {
                if (depth == 0) break;
                depth--;
            }
            else if (c == ',' && depth == 0) break;
            i++;
        }
        var sub = s[from..i].Trim();
        if (sub.Length == 0) throw Bad(s, colon, "expected a path after ':' (as in {name:items[*].id})");
        return new Alias(sub, Parse(sub));
    }

    // The value the path selects in a parsed output. A projection keeps its items in Items (Fresh: just made by [*] or
    // a filter).
    sealed record State(JsonNode? Node, List<JsonNode?>? Items, bool Fresh);

    public static JsonNode? Evaluate(JsonNode? root, string path) => Evaluate(root, path, Parse(path));

    static JsonNode? Evaluate(JsonNode? root, string path, List<Segment> segments)
    {
        var state = new State(root, null, false);
        foreach (var seg in segments) state = Step(state, seg, path);
        return state.Items is null ? state.Node : new JsonArray(state.Items.Select(ForParent).ToArray());
    }

    // Input nodes still belong to the command output. New picks can be attached directly.
    static JsonNode? ForParent(JsonNode? node) => node?.Parent is null ? node : node.DeepClone();

    static State Step(State state, Segment seg, string path)
    {
        var before = path.Trim()[..Math.Min(seg.Start, path.Trim().Length)].TrimEnd('.');
        // A name on an array goes through the array: a.b.c takes c of every b item, like a[*].b[*].c (length and keys
        // stay the array's own).
        if (state.Items is null && seg.Kind == Kind.Name && seg.Name is not ("length" or "keys")
            && state.Node is JsonArray top)
            state = new State(null, [.. top], true);
        if (state.Items is null)
        {
            var (node, items) = One(state.Node, seg, before, path);
            return items is null ? new State(node, null, false) : new State(null, items, true);
        }
        var list = state.Items;
        if (state.Fresh)
        {
            switch (seg.Kind)
            {
                // [*] right after [*] or a filter is already there; it only goes one level down when every item is an
                // array.
                case Kind.All when !(list.Count > 0 && list.All(n => n is JsonArray)): return state;
                case Kind.Index:
                    return new State(IndexOf(list, seg.Index, before), null, false);
                case Kind.Filter: return new State(null, Matching(list, seg, before), true);
                case Kind.Name when seg.Name == "length"
                    && !list.Any(n => n is JsonObject o && o.ContainsKey("length")):
                    return new State(JsonValue.Create(list.Count), null, false);
            }
        }
        // Map the step over the items. A name or pick that an item lacks is skipped (the output leaves out empty
        // values); it is an error only when no item has it.
        var mapped = new List<JsonNode?>();
        var flatten = seg.Kind is Kind.All or Kind.Filter;
        var fresh = false;
        var skipped = 0;
        // length and keys are the items' own key when any item has one; otherwise they are the function.
        var keyOnly =
            seg.Kind == Kind.Name && seg.Name is "length" or "keys"
            && list.Any(n => n is JsonObject o && o.ContainsKey(seg.Name));
        for (var k = 0; k < list.Count; k++)
        {
            if (keyOnly && list[k] is JsonObject own && !own.ContainsKey(seg.Name)) { skipped++; continue; }
            if (seg.Kind == Kind.Name && seg.Name is not ("length" or "keys") && list[k] is JsonArray inner)
            {
                MapName(inner, seg, before, path, mapped, ref skipped);
                fresh = true;
                continue;
            }
            try
            {
                var (node, items) = One(list[k], seg, before, path, lenient: true);
                if (items is not null) { mapped.AddRange(items); fresh = true; }
                else if (flatten) { mapped.Add(node); fresh = true; }
                else mapped.Add(node);
            }
            catch (Skip) { skipped++; }
        }
        if (seg.Kind == Kind.Pick && list.Count > 0)
        {
            var union = UnionKeys(list);
            for (var k = 0; k < seg.Names!.Length; k++)
                if (seg.Subs?[k] is null && !union.Contains(seg.Names[k]))
                {
                    var name = seg.Names[k];
                    throw NoKey(name, union, before.Length == 0 ? "the top level" : $"'{before}'");
                }
        }
        if (seg.Kind == Kind.Filter && list.Count > 0)
            CheckFilterField(list.SelectMany(n => n is JsonArray a ? a : []).ToList(), seg, before);
        if (skipped > 0 && mapped.Count == 0 && list.Count > 0)
        {
            var firstArray = list.FirstOrDefault(n => n is JsonArray { Count: > 0 }) as JsonArray;
            if (seg.Kind == Kind.Name && firstArray is not null && firstArray.OfType<JsonObject>().Any())
            {
                var objects = firstArray.Where(n => n is JsonObject).ToList();
                throw NoKey(seg.Name, UnionKeys(objects), before.Length == 0 ? "the top level" : $"'{before}'");
            }
            _ = One(list[0], seg, before, path, keys: UnionKeys(list));   // throws the error that names the fix
        }
        return new State(null, mapped, fresh);
    }

    // A name through arrays: every object found at the bottom gives its value; those without the key are skipped.
    static void MapName(JsonArray items, Segment seg, string before, string path, List<JsonNode?> into, ref int skipped)
    {
        foreach (var item in items)
        {
            if (item is JsonArray deeper) { MapName(deeper, seg, before, path, into, ref skipped); continue; }
            try { into.Add(One(item, seg, before, path, lenient: true).Node); }
            catch (Skip) { skipped++; }
        }
    }

    sealed class Skip : Exception;

    static HashSet<string> UnionKeys(List<JsonNode?> items)
    {
        var keys = new HashSet<string>();
        foreach (var item in items) if (item is JsonObject o) foreach (var (k, _) in o) keys.Add(k);
        return keys;
    }

    // One step on one node: the value, or (for [*] and a filter) the list of items.
    static (JsonNode? Node, List<JsonNode?>? Items) One(
        JsonNode? n, Segment seg, string before, string path, bool lenient = false, IEnumerable<string>? keys = null)
    {
        var where = before.Length == 0 ? "the top level" : $"'{before}'";
        switch (seg.Kind)
        {
            case Kind.Name:
                return (Name(n, seg.Name, where, lenient, keys), null);
            case Kind.Index:
                if (n is not JsonArray a) throw Wrong(n, $"[{seg.Index}] needs an array", where, lenient);
                if (lenient && Out(a, seg.Index)) throw new Skip();
                return (IndexOf(a, seg.Index, before), null);
            case Kind.All:
                if (n is not JsonArray all) throw Wrong(n, "[*] needs an array", where, lenient);
                return (null, [.. all]);
            case Kind.Filter:
                if (n is not JsonArray f) throw Wrong(n, "a filter [?...] needs an array", where, lenient);
                return (null, Matching([.. f], seg, before, check: !lenient));
            default:
                if (n is not JsonObject o) throw Wrong(n, "{...} picks fields of an object", where, lenient);
                var picked = new JsonObject();
                for (var k = 0; k < seg.Names!.Length; k++)
                {
                    var name = seg.Names[k];
                    var sub = seg.Subs?[k];
                    if (sub is not null)
                    {
                        // {key:path}: the path runs on this object; in a list an item that lacks it leaves the key out.
                        try
                        {
                            picked[name] = ForParent(Evaluate(o, sub.Path, sub.Segments));
                        }
                        catch (SelectError) when (lenient) { }
                    }
                    else if (o.TryGetPropertyValue(name, out var v)) picked[name] = v?.DeepClone();
                    else if (!lenient) throw NoKey(name, o.Select(p => p.Key), where);
                }
                if (lenient && picked.Count == 0 && seg.Names!.Length > 0 && o.Count > 0) throw new Skip();
                return (picked, null);
        }
    }

    static JsonNode? Name(JsonNode? n, string name, string where, bool lenient, IEnumerable<string>? keys)
    {
        switch (n)
        {
            case JsonObject o:
                if (o.TryGetPropertyValue(name, out var v)) return v;
                if (name == "keys") return new JsonArray(o.Select(p => (JsonNode?)JsonValue.Create(p.Key)).ToArray());
                if (name == "length") return JsonValue.Create(o.Count);
                if (lenient && keys is null) throw new Skip();
                throw NoKey(name, keys ?? o.Select(p => p.Key), where);
            case JsonArray a:
                if (name == "length") return JsonValue.Create(a.Count);
                if (name == "keys")
                    throw new SelectError(
                        $"--select: 'keys' lists the names of an object, and the value at {where} is an array of {a.Count} items. Use length for the count, or [*] to go through the items.");
                throw new SelectError(
                    $"--select: no key '{name}' at {where}: it is an array of {a.Count} items, not an object. Use [*] to take '{name}' from every item, or [0]..[{Math.Max(a.Count - 1, 0)}] for one.");
            case JsonValue s when name == "length" && s.TryGetValue<string>(out var text):
                return JsonValue.Create(text.Length);
            default:
                if (lenient && keys is null) throw new Skip();
                throw new SelectError(
                    $"--select: no key '{name}' at {where}: the value there is {Describe(n)}, not an object.");
        }
    }

    static SelectError Wrong(JsonNode? n, string needs, string where, bool lenient) =>
        n is JsonObject o
            ? new(
                $"--select: {needs}, and the value at {where} is an object. Keys there: {List(o.Select(p => p.Key))}.")
        : n is JsonArray a ? new($"--select: {needs}, and the value at {where} is an array of {a.Count} items.")
        : new($"--select: {needs}, and the value at {where} is {Describe(n)}.");

    static string Describe(JsonNode? n) => n switch
    {
        null => "null",
        JsonValue v when v.GetValueKind() == JsonValueKind.String => "a string",
        JsonValue v when v.GetValueKind() is JsonValueKind.True or JsonValueKind.False => "a boolean",
        JsonValue => "a number",
        _ => "a value",
    };

    static SelectError NoKey(string name, IEnumerable<string> keys, string where) =>
        new($"--select: no key '{name}' at {where}. Keys there: {List(keys)}.");

    static string List(IEnumerable<string> keys)
    {
        var all = keys.ToList();
        return all.Count == 0 ? "none (an empty object)" : string.Join(", ", all);
    }

    static bool Out(IList<JsonNode?> a, int i) => i >= a.Count || i < -a.Count;

    static JsonNode? IndexOf(IList<JsonNode?> a, int i, string before)
    {
        if (Out(a, i))
        {
            var where = before.Length == 0 ? "the top level" : $"'{before}'";
            throw new SelectError(a.Count == 0
                ? $"--select: [{i}] is out of range at {where}: the array is empty."
                : $"--select: [{i}] is out of range at {where}: the array has {a.Count} items (valid: 0..{a.Count - 1}, or -1..-{a.Count} from the end).");
        }
        return a[i >= 0 ? i : a.Count + i];
    }

    // A filter on a key that no item has is a typo, not "no match": an error that lists the keys the items have. (A
    // dotted field is checked at its first key only; a nested key that is missing just matches nothing.)
    static void CheckFilterField(List<JsonNode?> items, Segment seg, string before)
    {
        if (items.Count == 0 || items.Any(i => i is not JsonObject)) return;
        var first = seg.Field![0];
        if (items.Any(i => ((JsonObject)i!).ContainsKey(first))) return;
        throw NoKey(first, UnionKeys(items), before.Length == 0 ? "the top level" : $"'{before}'");
    }

    static List<JsonNode?> Matching(List<JsonNode?> items, Segment seg, string before, bool check = true)
    {
        if (check) CheckFilterField(items, seg, before);
        var kept = new List<JsonNode?>();
        foreach (var item in items)
        {
            var (present, text) = Field(item, seg.Field!);
            var equal = present && text == seg.Value;
            if (equal != seg.Negate) kept.Add(item);
        }
        return kept;
    }

    // The field of an item as the text a filter compares: a string as it is, anything else as its JSON text.
    static (bool Present, string Text) Field(JsonNode? item, string[] field)
    {
        var node = item;
        foreach (var key in field)
        {
            if (node is not JsonObject o || !o.TryGetPropertyValue(key, out node)) return (false, "");
        }
        return (true, node switch
        {
            null => "null",
            JsonValue v when v.TryGetValue<string>(out var s) => s,
            _ => node.ToJsonString(),
        });
    }
}
