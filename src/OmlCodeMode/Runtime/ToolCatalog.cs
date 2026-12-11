using System.Text;
using System.Text.Json;
using OmlCodeMode.Models;

namespace OmlCodeMode.Runtime;

/// <summary>How much of each tool a search result carries (progressive disclosure).</summary>
public enum ToolDetail
{
    /// <summary>Only the tool paths.</summary>
    Names,

    /// <summary>Path, typed signature, one-line description, policy hint.</summary>
    Summary,

    /// <summary>Everything: full description, JSON Schema and the Python stub.</summary>
    Full,
}

/// <summary>Renders tool lists at a chosen detail level. Shared by the CLI, the MCP server and the guest's describe
/// reply.</summary>
public static class ToolCatalog
{
    public const string DetailNames = "names";
    public const string DetailSummary = "summary";
    public const string DetailFull = "full";

    /// <summary>Accepts names | summary | full (also "schema", "full schema", "full-schema", "full_schema"), any
    /// case.</summary>
    public static bool TryParseDetail(string? text, out ToolDetail detail)
    {
        detail = ToolDetail.Summary;
        if (text is null) return false;
        switch (text.Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_'))
        {
            case "names": detail = ToolDetail.Names; return true;
            case "summary": detail = ToolDetail.Summary; return true;
            case "full" or "schema" or "full_schema": detail = ToolDetail.Full; return true;
            default: return false;
        }
    }

    /// <summary>The first sentence or line of a description, at most 120 characters.</summary>
    public static string ShortDescription(string? description)
    {
        var d = (description ?? "").Trim();
        var nl = d.IndexOfAny(['\r', '\n']);
        if (nl >= 0) d = d[..nl].TrimEnd();
        var dot = d.IndexOf(". ", StringComparison.Ordinal);
        if (dot > 0) d = d[..(dot + 1)];
        if (d.Length > 120)
        {
            var cut = 117;
            if (char.IsHighSurrogate(d[cut - 1])) cut--;
            d = d[..cut] + "...";
        }

        return d;
    }

    /// <summary>A JSON array of the tools at the requested detail level.</summary>
    public static string RenderJson(IReadOnlyList<ToolDescriptor> tools, ToolDetail detail)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, StubGenerator.CompactWriter))
        {
            w.WriteStartArray();
            foreach (var t in tools)
            {
                if (detail == ToolDetail.Names)
                {
                    w.WriteStringValue(t.Path);
                    continue;
                }

                var stub = StubGenerator.Build(t, FunctionNameFor(t));
                w.WriteStartObject();
                w.WriteString("path", t.Path);
                w.WriteString("signature", stub.Signature);
                w.WriteString(
                    "description", detail == ToolDetail.Full ? t.Description : ShortDescription(t.Description));
                w.WriteString("policy", t.PolicyHint);
                if (detail == ToolDetail.Full)
                {
                    WriteRawOrNull(w, "schema", stub.SchemaJson);
                    w.WriteString("stub", stub.Text);
                }

                w.WriteEndObject();
            }

            w.WriteEndArray();
        }

        return Encoding.UTF8.GetString(ms.ToArray());
    }

    /// <summary>Adds typed, summary, schema, stub and params to a describe reply object that is already open.</summary>
    public static void WriteDescribeExtras(Utf8JsonWriter w, ToolDescriptor t)
    {
        var stub = StubGenerator.Build(t, FunctionNameFor(t));
        w.WriteString("typed", stub.Signature);
        w.WriteString("summary", ShortDescription(t.Description));
        WriteRawOrNull(w, "schema", stub.SchemaJson);
        w.WriteString("stub", stub.Text);
        w.WriteStartArray("params");
        foreach (var p in stub.Positional) w.WriteStringValue(p);
        w.WriteEndArray();
    }

    // A tool whose name is not a Python identifier is reachable under its sanitized name; the stub says so.
    private static string FunctionNameFor(ToolDescriptor t) =>
        StubGenerator.IsIdentifier(t.Name) ? t.Name : StubGenerator.SanitizeName(t.Name);

    private static void WriteRawOrNull(Utf8JsonWriter w, string name, string json)
    {
        w.WritePropertyName(name);
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.WriteTo(w);
    }
}
