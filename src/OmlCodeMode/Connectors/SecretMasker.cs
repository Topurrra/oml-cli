using System.Text.Json;

namespace OmlCodeMode.Connectors;

/// <summary>Replaces known secret values in text. Immutable and thread-safe; built once per connector.</summary>
internal sealed class SecretMasker
{
    public static readonly SecretMasker None = new([], "[REDACTED]");

    private readonly string[] _secrets;
    private readonly string _replacement;

    public SecretMasker(IEnumerable<string> secrets, string replacement, int minLength = 6)
    {
        _replacement = replacement;
        // Longest first, so a secret that contains another is masked whole.
        _secrets = secrets.Where(s => s.Length >= Math.Max(1, minLength)).Distinct(StringComparer.Ordinal)
            .OrderByDescending(s => s.Length).ToArray();
    }

    public bool Any => _secrets.Length > 0;

    public string Apply(string text)
    {
        if (_secrets.Length == 0 || text.Length == 0) return text;
        foreach (var s in _secrets)
        {
            if (text.Contains(s, StringComparison.Ordinal))
                text = text.Replace(s, _replacement, StringComparison.Ordinal);
        }

        return text;
    }

    /// <summary>
    /// Rewrites a JSON value with every string (and property name) masked. Done on the parsed tree, so a secret is
    /// found whatever escaping the server used for it.
    /// </summary>
    public string MaskJson(JsonElement element)
    {
        using var ms = new MemoryStream();
        using (var w =
            new Utf8JsonWriter(ms, new JsonWriterOptions { MaxDepth = 2 * McpStdioConnector.MaxMessageDepth }))
        {
            WriteMasked(element, w);
        }

        return System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }

    private void WriteMasked(JsonElement e, Utf8JsonWriter w)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.String:
                w.WriteStringValue(Apply(e.GetString() ?? ""));
                break;
            case JsonValueKind.Object:
                w.WriteStartObject();
                foreach (var p in e.EnumerateObject())
                {
                    w.WritePropertyName(Apply(p.Name));
                    WriteMasked(p.Value, w);
                }

                w.WriteEndObject();
                break;
            case JsonValueKind.Array:
                w.WriteStartArray();
                foreach (var item in e.EnumerateArray()) WriteMasked(item, w);
                w.WriteEndArray();
                break;
            default:
                e.WriteTo(w);
                break;
        }
    }
}
