using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace OmlCli.CodeHost;

// JSON exactly as the Python runtime writes it (codemode_runtime/jsonutil.py, truncate.py), so what oml code prints and
// records under the C# host has the same text as under the Python host: ASCII only (\uXXXX, lowercase hex), Python's
// separators (", " and ": ", or "," and ":" compact), keys in their own order or sorted for canonical JSON, and numbers
// as the program wrote them (the raw text of the frame).
internal static class PyJson
{
    public static readonly JsonDocumentOptions Deep = new() { MaxDepth = 4096 };
    static readonly JsonNodeOptions NodeOptions = new() { PropertyNameCaseInsensitive = false };

    public static JsonNode? Parse(string text) => JsonNode.Parse(text, NodeOptions, Deep);

    public static string Dumps(JsonNode? node, bool compact = false, bool sortKeys = false)
    {
        var sb = new StringBuilder();
        Write(sb, node, compact ? "," : ", ", compact ? ":" : ": ", sortKeys);
        return sb.ToString();
    }

    // canonical(): sort_keys, compact separators, ASCII. What fingerprints and hashes are taken over.
    public static string Canonical(JsonNode? node) => Dumps(node, compact: true, sortKeys: true);

    public static string Sha256Hex(string text) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    public static string Fingerprint(string kind, string name, JsonNode? args) =>
        Sha256Hex(Canonical(new JsonArray(kind, name, args?.DeepClone())));

    public static void Write(StringBuilder sb, JsonNode? node, string itemSep, string keySep, bool sortKeys)
    {
        switch (node)
        {
            case null:
                sb.Append("null");
                return;
            case JsonObject obj:
            {
                if (obj.Count == 0) { sb.Append("{}"); return; }
                sb.Append('{');
                IEnumerable<KeyValuePair<string, JsonNode?>> pairs = obj;
                if (sortKeys) pairs = obj.OrderBy(p => p.Key, StringComparer.Ordinal);
                var first = true;
                foreach (var (key, value) in pairs)
                {
                    if (!first) sb.Append(itemSep);
                    first = false;
                    WriteString(sb, key);
                    sb.Append(keySep);
                    Write(sb, value, itemSep, keySep, sortKeys);
                }
                sb.Append('}');
                return;
            }
            case JsonArray arr:
            {
                if (arr.Count == 0) { sb.Append("[]"); return; }
                sb.Append('[');
                for (var i = 0; i < arr.Count; i++)
                {
                    if (i > 0) sb.Append(itemSep);
                    Write(sb, arr[i], itemSep, keySep, sortKeys);
                }
                sb.Append(']');
                return;
            }
            case JsonValue value:
                switch (value.GetValueKind())
                {
                    case JsonValueKind.String: WriteString(sb, value.GetValue<string>()); return;
                    case JsonValueKind.True: sb.Append("true"); return;
                    case JsonValueKind.False: sb.Append("false"); return;
                    case JsonValueKind.Null: sb.Append("null"); return;
                    default: sb.Append(value.ToJsonString()); return; // a number: its own text
                }
        }
    }

    public static void WriteString(StringBuilder sb, string text)
    {
        sb.Append('"');
        foreach (var c in text)
        {
            switch (c)
            {
                case '"': sb.Append("\\\""); break;
                case '\\': sb.Append("\\\\"); break;
                case '\n': sb.Append("\\n"); break;
                case '\r': sb.Append("\\r"); break;
                case '\t': sb.Append("\\t"); break;
                case '\b': sb.Append("\\b"); break;
                case '\f': sb.Append("\\f"); break;
                default:
                    if (c < ' ' || c > '~')
                        sb.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                    else sb.Append(c);
                    break;
            }
        }
        sb.Append('"');
    }

    public static string Quote(string text)
    {
        var sb = new StringBuilder(text.Length + 2);
        WriteString(sb, text);
        return sb.ToString();
    }

    public static bool IsString(JsonNode? node, out string text)
    {
        if (node is JsonValue v && v.GetValueKind() == JsonValueKind.String)
        {
            text = v.GetValue<string>();
            return true;
        }
        text = "";
        return false;
    }

    public static string? Str(JsonNode? node) => IsString(node, out var s) ? s : null;

    public static bool IsInteger(JsonNode? node, out long value)
    {
        value = 0;
        return node is JsonValue v && v.GetValueKind() == JsonValueKind.Number
            && long.TryParse(v.ToJsonString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    // shape_of(): the structure of a value without its content.
    public static JsonNode ShapeOf(JsonNode? value, int depth = 3, int keys = 12)
    {
        switch (value)
        {
            case null: return "null";
            case JsonObject obj:
            {
                if (depth <= 0) return $"dict[{obj.Count} keys]";
                var output = new JsonObject();
                foreach (var (name, item) in obj.Take(Math.Max(1, keys))) output[name] = ShapeOf(item, depth - 1, keys);
                if (obj.Count > output.Count) output["..."] = $"+{obj.Count - output.Count} keys";
                return output;
            }
            case JsonArray arr:
                if (arr.Count == 0) return "list[0]";
                if (depth <= 0) return $"list[{arr.Count}]";
                return new JsonObject { ["list"] = arr.Count, ["of"] = ShapeOf(arr[0], depth - 1, keys) };
            case JsonValue v:
                switch (v.GetValueKind())
                {
                    case JsonValueKind.String: return $"str[{PyLen(v.GetValue<string>())}]";
                    case JsonValueKind.True or JsonValueKind.False: return "bool";
                    case JsonValueKind.Null: return "null";
                    default:
                        var raw = v.ToJsonString();
                        return raw.Contains('.') || raw.Contains('e') || raw.Contains('E') ? "float" : "int";
                }
        }
        return "Any";
    }

    // len() of a Python str: code points, not UTF-16 units.
    public static int PyLen(string text)
    {
        var n = text.Length;
        for (var i = 0; i < text.Length - 1; i++)
            if (char.IsHighSurrogate(text[i]) && char.IsLowSurrogate(text[i + 1])) { n--; i++; }
        return n;
    }

    static string Marker(int dropped) => $"\n[... {dropped} chars dropped ...]\n";

    // truncate_text(): keep "head", or "both" (a quarter from the start, the rest from the end).
    public static (string Text, int Dropped) TruncateText(string text, long budget, bool keepBoth = false)
    {
        var cap = (int)Math.Clamp(budget, 0, int.MaxValue);
        if (text.Length <= cap) return (text, 0);
        var total = text.AsSpan().ContainsAnyInRange('\ud800', '\udbff') ? PyLen(text) : text.Length;
        if (total <= cap) return (text, 0);

        int Utf16Offset(int codePoints)
        {
            if (total == text.Length) return codePoints;
            if (codePoints == total) return text.Length;
            var index = 0;
            for (var i = 0; i < codePoints; i++)
                index += char.IsSurrogatePair(text, index) ? 2 : 1;
            return index;
        }

        var dropped = total - cap;
        var head = keepBoth ? cap / 4 : cap;
        var start = text.AsSpan(0, Utf16Offset(head));
        var end = text.AsSpan(Utf16Offset(head + dropped));
        return (string.Concat(start, Marker(dropped), end), dropped);
    }

    // budget_result(): (shown, truncated, total chars) for a result. Under the budget the value is untouched.
    public static (JsonNode? Shown, bool Truncated, long Total) BudgetResult(JsonNode? value, long budget)
    {
        budget = Math.Max(0, budget);
        var text = Dumps(value);
        long total = text.Length;
        if (total <= budget) return (value, false, total);
        if (budget >= 80)
        {
            if (value is JsonArray arr && arr.Count > 0)
            {
                var kept = new List<string>();
                long used = 2;
                foreach (var item in arr)
                {
                    var chunk = Dumps(item);
                    var sep = kept.Count > 0 ? 2 : 0;
                    if (used + sep + chunk.Length > budget) break;
                    kept.Add(chunk);
                    used += sep + chunk.Length;
                }
                if (kept.Count > 0)
                {
                    var body = "[" + string.Join(", ", kept) + "]";
                    return (
                        body
                            + $"\n[... {kept.Count} of {arr.Count} items shown; {total - body.Length} chars dropped ...]\n",
                        true,
                        total);
                }
            }
            else if (value is JsonObject obj && obj.Count > 0)
            {
                var kept = new List<string>();
                long used = 2;
                foreach (var (k, v) in obj)
                {
                    var vJson = Dumps(v);
                    if (vJson.Length > budget / 2) vJson = Dumps(new JsonObject { ["$shape"] = ShapeOf(v, 2, 8) });
                    var entry = Quote(k) + ": " + vJson;
                    var sep = kept.Count > 0 ? 2 : 0;
                    if (used + sep + entry.Length > budget) break;
                    kept.Add(entry);
                    used += sep + entry.Length;
                }
                if (kept.Count > 0)
                {
                    var body = "{" + string.Join(", ", kept) + "}";
                    return (
                        body
                            + $"\n[... {kept.Count} of {obj.Count} keys shown; {total - body.Length} chars dropped ...]\n",
                        true,
                        total);
                }
            }
        }
        return (TruncateText(text, budget).Text, true, total);
    }

    // lookup(): follow "a.b.0" into objects and lists; a negative index counts from the end.
    public static bool Lookup(JsonNode? value, string dotted, out JsonNode? found)
    {
        var node = value;
        foreach (var part in dotted.Split('.'))
        {
            if (node is JsonObject obj)
            {
                if (!obj.TryGetPropertyValue(part, out node)) { found = null; return false; }
            }
            else if (node is JsonArray arr)
            {
                if (!int.TryParse(part, NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var index)
                    || index < -arr.Count || index >= arr.Count) { found = null; return false; }
                node = arr[index < 0 ? arr.Count + index : index];
            }
            else { found = null; return false; }
        }
        found = node;
        return true;
    }

    public static string Timestamp(DateTime? when = null) =>
        (when ?? DateTime.UtcNow).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);

    public static DateTime? ParseTimestamp(string? text) =>
        DateTime.TryParseExact(
            text,
            "yyyy-MM-dd'T'HH:mm:ss'Z'",
            CultureInfo.InvariantCulture,
            DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
            out var t) ? t : null;
}
