using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using OmlCodeMode.Models;

namespace OmlCodeMode.Runtime;

/// <summary>
/// Turns a tool descriptor (JSON Schema when the connector gave one, otherwise the textual signature) into a typed
/// Python stub. Stubs are documentation for a prompt: nothing here is executed and nothing here can reach the log.
/// </summary>
public static partial class StubGenerator
{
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
}
