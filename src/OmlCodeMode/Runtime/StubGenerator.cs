using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using OmlCodeMode.Models;

namespace OmlCodeMode.Runtime;

/// <summary>One generated Python stub for one tool.</summary>
/// <param name="FunctionName">Python-safe function name (equals the tool name when that is already a valid
/// identifier).</param> <param name="Signature">One-line typed signature, for example <c>get_customer(id: int,
/// include_orders: bool = False) -> dict</c>.</param> <param name="Text">The full stub: <c>def ...:</c> plus a
/// docstring.</param> <param name="Positional">Parameter names in positional order (required first, then optional);
/// only valid Python identifiers.</param> <param name="SchemaJson">The JSON Schema of the arguments (the connector's
/// own, or one synthesized from the signature).</param>
public sealed record ToolStub(
    string FunctionName, string Signature, string Text, string[] Positional, string SchemaJson);

/// <summary>
/// Turns a tool descriptor (JSON Schema when the connector gave one, otherwise the textual signature) into a typed
/// Python stub. Stubs are documentation for a prompt: nothing here is executed and nothing here can reach the log.
/// </summary>
public static class StubGenerator
{
    private static readonly HashSet<string> PyKeywords = new(StringComparer.Ordinal)
    {
        "False", "None", "True", "and", "as", "assert", "async", "await", "break", "class", "continue", "def", "del",
        "elif", "else", "except", "finally", "for", "from", "global", "if", "import", "in", "is", "lambda", "nonlocal",
        "not", "or", "pass", "raise", "return", "try", "while", "with", "yield",
    };

    private const int MaxDefaultChars = 60;

    internal static readonly JsonWriterOptions CompactWriter = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    /// <summary>True when the text is a plain ASCII Python identifier that is not a keyword.</summary>
    public static bool IsIdentifier(string s)
    {
        if (s.Length == 0 || PyKeywords.Contains(s)) return false;
        for (var i = 0; i < s.Length; i++)
        {
            var c = s[i];
            var alpha = (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || c == '_';
            var digit = c >= '0' && c <= '9';
            if (!(alpha || (digit && i > 0))) return false;
        }

        return true;
    }

    /// <summary>Maps any text to a valid Python identifier: odd characters become '_', a leading digit gets a '_'
    /// prefix, a keyword gets a '_' suffix.</summary>
    public static string SanitizeName(string s)
    {
        var sb = new StringBuilder(s.Length + 1);
        foreach (var rune in s.EnumerateRunes())
        {
            var v = rune.Value;
            var ok = (v >= 'a' && v <= 'z') || (v >= 'A' && v <= 'Z') || (v >= '0' && v <= '9') || v == '_';
            sb.Append(ok ? (char)v : '_');
        }

        if (sb.Length == 0) return "_";
        if (sb[0] >= '0' && sb[0] <= '9') sb.Insert(0, '_');
        var name = sb.ToString();
        return PyKeywords.Contains(name) ? name + "_" : name;
    }

    /// <summary>
    /// Maps each tool name of ONE namespace to the Python attribute that reaches it. Valid names map to themselves;
    /// invalid ones map to their sanitized form unless that is taken (first one wins); names with no usable alias are
    /// left out, and are reachable only through <c>call("ns.tool", {...})</c>. The Python guest applies the same rule.
    /// </summary>
    public static Dictionary<string, string> ResolveFunctionNames(IEnumerable<string> toolNames)
    {
        var names = toolNames.ToList();
        var taken = new HashSet<string>(names.Where(IsIdentifier), StringComparer.Ordinal);
        var map = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var n in names)
        {
            if (IsIdentifier(n)) { map[n] = n; continue; }
            var alias = SanitizeName(n);
            if (taken.Add(alias)) map[n] = alias;
        }

        return map;
    }

    /// <summary>The argument schema of a tool as JSON text: the connector's own, or one synthesized from the
    /// signature.</summary>
    public static string SchemaJsonFor(ToolDescriptor t)
    {
        if (!string.IsNullOrWhiteSpace(t.InputSchemaJson)) return t.InputSchemaJson!;
        return SynthesizeSchema(t.Signature ?? "");
    }

    /// <summary>Builds the stub for one tool. <paramref name="functionName"/> overrides the Python name (used for
    /// aliases).</summary>
    public static ToolStub Build(ToolDescriptor t, string? functionName = null)
    {
        var fn = functionName ?? (IsIdentifier(t.Name) ? t.Name : SanitizeName(t.Name));
        var schemaJson = SchemaJsonFor(t);
        using var doc = JsonDocument.Parse(schemaJson);
        var (ordered, odd, extra) = ReadParams(doc.RootElement);
        var signature = Signature(fn, ordered, extra);
        var text = DefText(fn, signature, t, ordered, odd);
        return new ToolStub(fn, signature, text, ordered.Select(static p => p.Name).ToArray(), schemaJson);
    }

    private static (List<Param> Ordered, List<Param> Odd, bool Extra) ReadParams(JsonElement root)
    {
        var required = new HashSet<string>(StringComparer.Ordinal);
        var all = new List<Param>();
        var open = false;
        if (root.ValueKind == JsonValueKind.Object)
        {
            if (root.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in req.EnumerateArray())
                    if (r.ValueKind == JsonValueKind.String) required.Add(r.GetString()!);
            }

            open = root.TryGetProperty("additionalProperties", out var ap) && ap.ValueKind == JsonValueKind.True;
            if (root.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in props.EnumerateObject())
                    all.Add(MakeParam(p.Name, p.Value, required.Contains(p.Name)));
            }
        }
        else
        {
            open = true;
        }

        var good = all.Where(static p => IsIdentifier(p.Name)).ToList();
        var odd = all.Where(static p => !IsIdentifier(p.Name)).ToList();
        var ordered = good.Where(static p => p.Required).Concat(good.Where(static p => !p.Required)).ToList();
        var extra = open || odd.Count > 0;
        return (ordered, odd, open || odd.Count > 0);
    }

    private static string Signature(string fn, List<Param> ordered, bool extra)
    {
        var sig = new StringBuilder();
        sig.Append(fn).Append('(');
        var first = true;
        foreach (var p in ordered)
        {
            if (!first) sig.Append(", ");
            first = false;
            sig.Append(p.Name).Append(": ").Append(p.Type);
            if (!p.Required) sig.Append(" = ").Append(p.Default ?? "None");
        }

        if (extra)
        {
            if (!first) sig.Append(", ");
            sig.Append("**kwargs");
        }

        sig.Append(") -> dict");
        return sig.ToString();
    }

    private static string DefText(string fn, string signature, ToolDescriptor t, List<Param> ordered, List<Param> odd)
    {
        var lines = new List<string>();
        if (!string.Equals(fn, t.Name, StringComparison.Ordinal))
            lines.Add(
                $"Call as {t.Namespace}.{fn}(...) or call(\"{DocEscape(OneLine(t.Namespace + "." + t.Name))}\", {{...}}).");
        var desc = (t.Description ?? "").Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (desc.Length > 0)
            lines.AddRange(DocEscape(desc).Split('\n'));

        var argLines = new List<string>();
        foreach (var p in ordered)
        {
            if (p.Description is null && p.EnumText is null) continue;
            argLines.Add(ArgLine(p));
        }

        foreach (var p in odd)
            argLines.Add($"**kwargs: key \"{DocEscape(OneLine(p.Name))}\": {ArgBody(p)}");

        var text = new StringBuilder();
        text.Append("def ").Append(signature).Append(':').Append('\n');
        if (lines.Count == 0 && argLines.Count == 0)
        {
            text.Append("    ...");
        }
        else if (argLines.Count == 0 && lines.Count == 1)
        {
            text.Append("    \"\"\"").Append(EndSafe(lines[0])).Append("\"\"\"");
        }
        else
        {
            text.Append("    \"\"\"");
            for (var i = 0; i < lines.Count; i++)
            {
                if (i > 0) text.Append('\n').Append(lines[i].Length == 0 ? "" : "    " + lines[i]);
                else text.Append(lines[i]);
            }

            if (argLines.Count > 0)
            {
                if (lines.Count > 0) text.Append("\n");
                text.Append("\n    Args:");
                foreach (var a in argLines) text.Append("\n        ").Append(a.Replace("\n", "\n            "));
            }

            text.Append("\n    \"\"\"");
        }
        return text.ToString();
    }

    /// <summary>Stubs for many tools, grouped by namespace in first-seen order, ready to paste into a prompt.</summary>
    public static string GenerateText(IEnumerable<ToolDescriptor> tools)
    {
        var sb = new StringBuilder();
        var groups = new List<(string Ns, List<ToolDescriptor> Tools)>();
        foreach (var t in tools)
        {
            var g = groups.FindIndex(x => x.Ns == t.Namespace);
            if (g < 0) groups.Add((t.Namespace, [t]));
            else groups[g].Tools.Add(t);
        }

        foreach (var (ns, list) in groups)
        {
            if (sb.Length > 0) sb.Append('\n');
            sb.Append("# namespace ").Append(ns).Append(": call as ").Append(ns).Append(".<tool>(...) or call(\"")
              .Append(ns).Append(".<tool>\", {...})\n");
            var names = ResolveFunctionNames(list.Select(static t => t.Name));
            foreach (var t in list)
            {
                if (names.TryGetValue(t.Name, out var fn))
                {
                    sb.Append('\n').Append(Build(t, fn).Text).Append('\n');
                }
                else
                {
                    sb.Append("\n# ").Append(ns).Append('.').Append(t.Name.Replace('\n', ' ').Replace('\r', ' '))
                      .Append(": no Python-safe name, use call(\"").Append(ns).Append('.')
                          .Append(t.Name.Replace('\n', ' ').Replace('\r', ' '))
                      .Append("\", {...})\n");
                }
            }
        }

        return sb.ToString();
    }

    // ---- parameters ----

    private sealed record Param(
        string Name, string Type, bool Required, string? Default, string? Description, string? EnumText);

    private static Param MakeParam(string name, JsonElement schema, bool required)
    {
        var type = PyType(schema, 0);
        string? def = null;
        string? enumText = null;
        string? description = null;
        if (schema.ValueKind == JsonValueKind.Object)
        {
            if (schema.TryGetProperty("default", out var d))
            {
                var lit = PyLiteral(d, 0);
                def = lit.Length <= MaxDefaultChars ? lit : "...";
            }

            if (schema.TryGetProperty("enum", out var e) && e.ValueKind == JsonValueKind.Array
                && e.GetArrayLength() > 0)
                enumText = "Literal[" + string.Join(", ", e.EnumerateArray().Select(static v => PyLiteral(v, 0))) + "]";
            else if (schema.TryGetProperty("const", out var c))
                enumText = "Literal[" + PyLiteral(c, 0) + "]";

            if (schema.TryGetProperty("description", out var dp) && dp.ValueKind == JsonValueKind.String)
            {
                var text = dp.GetString()!.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
                if (text.Length > 0) description = DocEscape(text);
            }
        }

        if (!required && !type.Contains("None", StringComparison.Ordinal) && type != "Any" && def is null)
            type += " | None";
        return new Param(name, type, required, def, description, enumText);
    }

    private static string ArgBody(Param p)
    {
        var body = p.EnumText ?? p.Type;
        return p.Description is null ? body : body + " - " + p.Description;
    }

    private static string ArgLine(Param p) => p.Name + ": " + ArgBody(p);

    // ---- types and literals ----

    private static string PyType(JsonElement s, int depth)
    {
        if (s.ValueKind != JsonValueKind.Object) return "Any";
        var parts = new List<string>();
        if (s.TryGetProperty("enum", out var en) && en.ValueKind == JsonValueKind.Array && en.GetArrayLength() > 0)
        {
            foreach (var v in en.EnumerateArray()) parts.Add(KindType(v));
        }
        else if (s.TryGetProperty("const", out var cn))
        {
            parts.Add(KindType(cn));
        }
        else if (s.TryGetProperty("type", out var ty))
        {
            if (ty.ValueKind == JsonValueKind.String) parts.Add(TypeName(ty.GetString()!, s, depth));
            else if (ty.ValueKind == JsonValueKind.Array)
                foreach (var one in ty.EnumerateArray())
                    if (one.ValueKind == JsonValueKind.String) parts.Add(TypeName(one.GetString()!, s, depth));
        }
        else if (TryUnion(s, "anyOf", depth, parts) || TryUnion(s, "oneOf", depth, parts))
        {
            // parts filled
        }
        else if (s.TryGetProperty("properties", out _))
        {
            parts.Add("dict");
        }

        if (parts.Count == 0 || parts.Contains("Any")) return "Any";
        return string.Join(" | ", parts.Distinct(StringComparer.Ordinal));
    }

    private static bool TryUnion(JsonElement s, string key, int depth, List<string> parts)
    {
        if (!s.TryGetProperty(key, out var arr) || arr.ValueKind != JsonValueKind.Array || arr.GetArrayLength() == 0)
            return false;
        foreach (var m in arr.EnumerateArray()) parts.Add(PyType(m, depth + 1));
        return true;
    }

    private static string TypeName(string t, JsonElement s, int depth)
    {
        switch (t)
        {
            case "string": return "str";
            case "integer": return "int";
            case "number": return "float";
            case "boolean": return "bool";
            case "null": return "None";
            case "object": return "dict";
            case "array":
                if (depth < 3 && s.TryGetProperty("items", out var items) && items.ValueKind == JsonValueKind.Object)
                {
                    var inner = PyType(items, depth + 1);
                    return inner == "Any" ? "list" : "list[" + inner + "]";
                }

                return "list";
            default: return "Any";
        }
    }

    private static string KindType(JsonElement v) => v.ValueKind switch
    {
        JsonValueKind.String => "str",
        JsonValueKind.Number => v.TryGetInt64(out _) ? "int" : "float",
        JsonValueKind.True or JsonValueKind.False => "bool",
        JsonValueKind.Null => "None",
        JsonValueKind.Array => "list",
        JsonValueKind.Object => "dict",
        _ => "Any",
    };

    private static string PyLiteral(JsonElement v, int depth)
    {
        switch (v.ValueKind)
        {
            case JsonValueKind.String: return PyStr(v.GetString()!);
            case JsonValueKind.Number: return v.GetRawText();
            case JsonValueKind.True: return "True";
            case JsonValueKind.False: return "False";
            case JsonValueKind.Null: return "None";
            case JsonValueKind.Array:
                if (depth > 3) return "[...]";
                return "[" + string.Join(", ", v.EnumerateArray().Select(x => PyLiteral(x, depth + 1))) + "]";
            case JsonValueKind.Object:
                if (depth > 3) return "{...}";
                return "{" + string.Join(
                    ", ", v.EnumerateObject().Select(x => PyStr(x.Name) + ": " + PyLiteral(x.Value, depth + 1))) + "}";
            default: return "None";
        }
    }

    private static string PyStr(string s)
    {
        var sb = new StringBuilder(s.Length + 2);
        sb.Append('"');
        foreach (var c in s)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                default:
                    if (c < 0x20 || c == 0x7f)
                        sb.Append("\\x").Append(((int)c).ToString("x2", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }

        sb.Append('"');
        return sb.ToString();
    }

    // Safe inside a triple-double-quoted Python docstring.
    private static string DocEscape(string s) => s.Replace("\\", "\\\\").Replace("\"\"\"", "\\\"\\\"\\\"");

    private static string OneLine(string s) => s.Replace('\r', ' ').Replace('\n', ' ');

    private static string EndSafe(string s) => s.EndsWith('"') ? s + " " : s;

    // ---- schema from a textual signature ----

    private static string SynthesizeSchema(string signature)
    {
        var open = signature.IndexOf('(');
        var close = signature.LastIndexOf(')');
        var unknown = open < 0 || close < open;
        var required = new List<string>();
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, CompactWriter))
        {
            w.WriteStartObject();
            w.WriteString("type", "object");
            w.WriteStartObject("properties");
            if (!unknown)
            {
                foreach (var raw in signature[(open + 1)..close].Split(','))
                {
                    var item = raw.Trim();
                    if (item.Length == 0) continue;
                    if (item == "...") { unknown = true; continue; }
                    var colon = item.IndexOf(':');
                    var name = (colon < 0 ? item : item[..colon]).Trim();
                    var optional = name.EndsWith('?');
                    if (optional) name = name[..^1].Trim();
                    if (name.Length == 0) continue;
                    var typeText = colon < 0 ? "" : item[(colon + 1)..].Trim();
                    w.WriteStartObject(name);
                    WriteSignatureType(w, typeText);
                    w.WriteEndObject();
                    if (!optional) required.Add(name);
                }
            }

            w.WriteEndObject();
            if (required.Count > 0)
            {
                w.WriteStartArray("required");
                foreach (var r in required) w.WriteStringValue(r);
                w.WriteEndArray();
            }

            if (unknown) w.WriteBoolean("additionalProperties", true);
            w.WriteEndObject();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void WriteSignatureType(Utf8JsonWriter w, string typeText)
    {
        var t = typeText.Trim();
        if (t.EndsWith("[]", StringComparison.Ordinal))
        {
            w.WriteString("type", "array");
            w.WriteStartObject("items");
            WriteSignatureType(w, t[..^2]);
            w.WriteEndObject();
            return;
        }

        var json = t.ToLowerInvariant() switch
        {
            "string" or "str" => "string",
            "int" or "integer" or "long" => "integer",
            "float" or "number" or "double" or "decimal" => "number",
            "bool" or "boolean" => "boolean",
            "object" or "dict" or "map" => "object",
            "array" or "list" => "array",
            _ => null,
        };
        if (json is not null) w.WriteString("type", json);
    }
}
