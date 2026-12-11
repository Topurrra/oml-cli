using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;

namespace OmlCodeMode.Runtime;

/// <summary>
/// Reserved paths the guest's <c>describe([..])</c> / <c>describe_many</c>, <c>catalog()</c> and <c>snippet(tool)</c>
/// use over the normal call op: several answers in one host round trip, taken from the tool list (oml's catalog). Like
/// <c>search</c> and <c>describe</c> they only read the static tool list: no Seq, no log entry, not policy-gated.
/// </summary>
public static class CatalogTools
{
    public const string DescribePath = "$catalog.describe";
    public const string ListPath = "$catalog.list";
    public const string SnippetPath = "$catalog.snippet";

    public static bool IsCatalogPath(string path) => path is DescribePath or ListPath or SnippetPath;

    /// <summary>The reply for one of the reserved paths. <paramref name="tools"/> lists every tool; <paramref
    /// name="find"/> resolves one path or null.</summary>
    public static string Handle(
        string path,
        string argsJson,
        Func<string?, IReadOnlyList<ToolDescriptor>> tools,
        Func<string, ToolDescriptor?> find)
    {
        using var args = JsonDocument.Parse(argsJson);
        var root = args.RootElement;
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, StubGenerator.CompactWriter))
        {
            switch (path)
            {
                case DescribePath:
                    DescribeMany(w, root, tools, find);
                    break;
                case ListPath:
                    List(w, root, tools);
                    break;
                default:
                    Snippet(w, root, find);
                    break;
            }
        }

        return Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private static string? StringArg(JsonElement root, string name) =>
        root.ValueKind == JsonValueKind.Object && root.TryGetProperty(name, out var v)
            && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static void DescribeMany(
        Utf8JsonWriter w,
        JsonElement root,
        Func<string?, IReadOnlyList<ToolDescriptor>> tools,
        Func<string, ToolDescriptor?> find)
    {
        var compact = !(root.TryGetProperty("compact", out var c) && c.ValueKind == JsonValueKind.False);
        w.WriteStartObject();
        if (root.TryGetProperty("targets", out var targets) && targets.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in targets.EnumerateArray())
            {
                var target = item.ValueKind == JsonValueKind.String ? item.GetString() ?? "" : item.ToString();
                w.WritePropertyName(target);
                DescribeOne(w, target, compact, tools, find);
            }
        }

        w.WriteEndObject();
    }

    private static void DescribeOne(
        Utf8JsonWriter w,
        string target,
        bool compact,
        Func<string?, IReadOnlyList<ToolDescriptor>> tools,
        Func<string, ToolDescriptor?> find)
    {
        if (!target.Contains('.', StringComparison.Ordinal))
        {
            IReadOnlyList<ToolDescriptor> inNamespace;
            try
            {
                inNamespace = tools(target);
            }
            catch (CodemodeException ex)
            {
                WriteError(w, "UnknownTool", ex.Message);
                return;
            }

            w.WriteStartObject();
            w.WriteString("kind", "namespace");
            w.WriteString("namespace", target);
            w.WriteStartArray("tools");
            foreach (var t in inNamespace)
                w.WriteStringValue(SignatureOf(t));
            w.WriteEndArray();
            w.WriteNumber("toolCount", inNamespace.Count);
            w.WriteEndObject();
            return;
        }

        var tool = find(target);
        if (tool is null)
        {
            WriteError(w, "UnknownTool", $"Tool '{target}' not found.");
            return;
        }

        w.WriteStartObject();
        w.WriteString("kind", "tool");
        w.WriteString("path", tool.Path);
        w.WriteString("signature", SignatureOf(tool));
        w.WriteString("description", compact ? Summary(tool.Description) : tool.Description);
        w.WriteString("policy", tool.PolicyHint);
        if (compact)
        {
            var parameters = CompactParams(StubGenerator.SchemaJsonFor(tool));
            if (parameters.Count > 0)
            {
                w.WriteStartObject("params");
                foreach (var (name, text) in parameters)
                    w.WriteString(name, text);
                w.WriteEndObject();
            }
        }
        else
        {
            ToolCatalog.WriteDescribeExtras(w, tool);
        }

        w.WriteEndObject();
    }

    private static void List(Utf8JsonWriter w, JsonElement root, Func<string?, IReadOnlyList<ToolDescriptor>> tools)
    {
        var ns = StringArg(root, "namespace");
        IReadOnlyList<ToolDescriptor> all;
        try
        {
            all = tools(ns);
        }
        catch (CodemodeException ex)
        {
            throw new ToolFailureException("UnknownTool", ex.Message);
        }

        w.WriteStartArray();
        foreach (var t in all)
        {
            using var schema = JsonDocument.Parse(StubGenerator.SchemaJsonFor(t));
            w.WriteStartObject();
            w.WriteString("path", t.Path);
            w.WriteString("connector", t.Namespace);
            w.WriteString("name", t.Name);
            w.WriteString("policy", t.PolicyHint);
            w.WriteStartArray("params");
            if (schema.RootElement.ValueKind == JsonValueKind.Object
                && schema.RootElement.TryGetProperty("properties", out var props)
                && props.ValueKind == JsonValueKind.Object)
            {
                foreach (var p in props.EnumerateObject())
                    w.WriteStringValue(p.Name);
            }

            w.WriteEndArray();
            w.WriteStartArray("required");
            if (schema.RootElement.ValueKind == JsonValueKind.Object
                && schema.RootElement.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
            {
                foreach (var r in req.EnumerateArray())
                {
                    if (r.ValueKind == JsonValueKind.String)
                        w.WriteStringValue(r.GetString());
                }
            }

            w.WriteEndArray();
            w.WriteString("description", Summary(t.Description));
            w.WriteEndObject();
        }

        w.WriteEndArray();
    }

    private static void Snippet(Utf8JsonWriter w, JsonElement root, Func<string, ToolDescriptor?> find)
    {
        var path = StringArg(root, "tool") ?? "";
        var tool =
            find(path)
            ?? throw new ToolFailureException(
                "UnknownTool", $"Tool '{path}' not found.", "Use search() to find tools.");
        w.WriteStringValue(CallSnippet(tool));
    }

    /// <summary>A ready-to-edit call of the tool: its typed signature as a comment, then the call with the required
    /// arguments as placeholders.</summary>
    public static string CallSnippet(ToolDescriptor tool)
    {
        var stub = StubGenerator.Build(tool);
        using var schema = JsonDocument.Parse(stub.SchemaJson);
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (schema.RootElement.ValueKind == JsonValueKind.Object
            && schema.RootElement.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in req.EnumerateArray())
            {
                if (r.ValueKind == JsonValueKind.String)
                    required.Add(r.GetString()!);
            }
        }

        var sb = new StringBuilder();
        sb.Append("# ").Append(tool.Namespace).Append('.').Append(stub.Signature).Append('\n');
        sb.Append("result = ").Append(tool.Namespace).Append('.').Append(stub.FunctionName).Append('(');
        var first = true;
        foreach (var name in stub.Positional)
        {
            if (!required.Contains(name))
                continue;
            if (!first)
                sb.Append(", ");
            sb.Append(name).Append("=...");
            first = false;
        }

        return sb.Append(")\n").ToString();
    }

    private static string SignatureOf(ToolDescriptor t) => t.Namespace + "." + StubGenerator.Build(t).Signature;

    private static string Summary(string text) =>
        string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    private static void WriteError(Utf8JsonWriter w, string type, string message)
    {
        w.WriteStartObject();
        w.WriteStartObject("error");
        w.WriteString("type", type);
        w.WriteString("message", message);
        w.WriteEndObject();
        w.WriteEndObject();
    }

    /// <summary>One short text per parameter (oml's compact params): required, the enum, the description, or the
    /// type.</summary>
    private static List<(string Name, string Text)> CompactParams(string schemaJson)
    {
        var output = new List<(string, string)>();
        using var doc = JsonDocument.Parse(schemaJson);
        var s = doc.RootElement;
        if (s.ValueKind != JsonValueKind.Object || !s.TryGetProperty("properties", out var props)
            || props.ValueKind != JsonValueKind.Object)
            return output;
        var required = new HashSet<string>(StringComparer.Ordinal);
        if (s.TryGetProperty("required", out var req) && req.ValueKind == JsonValueKind.Array)
        {
            foreach (var r in req.EnumerateArray())
            {
                if (r.ValueKind == JsonValueKind.String)
                    required.Add(r.GetString()!);
            }
        }

        foreach (var prop in props.EnumerateObject())
        {
            var p = prop.Value;
            if (p.ValueKind != JsonValueKind.Object)
            {
                output.Add((prop.Name, required.Contains(prop.Name) ? "required" : "optional"));
                continue;
            }

            var parts = new List<string>();
            if (required.Contains(prop.Name))
                parts.Add("required");
            if (p.TryGetProperty("enum", out var en) && en.ValueKind == JsonValueKind.Array && en.GetArrayLength() > 0)
                parts.Add(
                    "enum=" + string.Join(
                        '|',
                        en.EnumerateArray()
                            .Select(
                                static v =>
                                    v.ValueKind == JsonValueKind.String ? "'" + v.GetString() + "'" : v.GetRawText())));
            if (p.TryGetProperty("description", out var d) && d.ValueKind == JsonValueKind.String
                && Summary(d.GetString() ?? "") is { Length: > 0 } desc)
                parts.Add(desc);
            output.Add((prop.Name, parts.Count > 0
                ? string.Join("; ", parts)
                : p.TryGetProperty("type", out var ty) && ty.ValueKind == JsonValueKind.String ? ty.GetString()!
                    : "any"));
        }

        return output;
    }
}
