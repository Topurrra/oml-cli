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
