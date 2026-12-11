using System.Text.Json;

namespace OmlCodeMode.Connectors;

/// <summary>Helpers that reshape a tools/call result for <see cref="McpStdioOptions"/>.</summary>
internal static class McpReply
{
    /// <summary>True when the result is not an error and its content is exactly one text item.</summary>
    public static bool TrySingleText(JsonElement result, out string text)
    {
        text = "";
        if (result.ValueKind != JsonValueKind.Object) return false;
        if (result.TryGetProperty("isError", out var isErr) && isErr.ValueKind == JsonValueKind.True) return false;
        if (result.TryGetProperty("structuredContent", out _))
            return false; // never drop the structured data for its text echo
        if (!result.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array ||
            content.GetArrayLength() != 1) return false;

        var item = content[0];
        if (item.ValueKind != JsonValueKind.Object) return false;
        if (item.TryGetProperty("type", out var type)
            && !(type.ValueKind == JsonValueKind.String && type.GetString() == "text"))
            return false;
        if (!item.TryGetProperty("text", out var t) || t.ValueKind != JsonValueKind.String) return false;
        text = t.GetString()!;
        return true;
    }

    /// <summary>The text as a JSON document: its own JSON when it parses, otherwise a JSON string.</summary>
    public static string TextAsJson(string text, SecretMasker masker)
    {
        try
        {
            using var doc =
                JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = McpStdioConnector.MaxMessageDepth });
            return masker.Any ? masker.MaskJson(doc.RootElement) : doc.RootElement.GetRawText();
        }
        catch (JsonException)
        {
            return QuoteJson(masker.Apply(text));
        }
    }

    /// <summary>
    /// The data of a non-error result: structuredContent, else the one text parsed, several texts as an array,
    /// and non-text items as <c>{"text":[...],"other":[{"type","mimeType","chars"}]}</c> without their data.
    /// </summary>
    public static string Structured(JsonElement result, SecretMasker masker, bool parseText = true)
    {
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("structuredContent", out var sc))
        {
            return masker.Any ? masker.MaskJson(sc) : sc.GetRawText();
        }

        var texts = new List<string>();
        var others = new List<JsonElement>();
        if (result.ValueKind == JsonValueKind.Object && result.TryGetProperty("content", out var content) &&
            content.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in content.EnumerateArray())
            {
                var isText = item.ValueKind == JsonValueKind.Object &&
                             item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String &&
                             type.GetString() == "text";
                if (isText)
                    texts.Add(
                        item.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString()!
                            : "");
                else others.Add(item);
            }
        }

        if (others.Count == 0 && texts.Count == 1)
            return parseText ? TextAsJson(texts[0], masker) : QuoteJson(masker.Apply(texts[0]));
        if (others.Count == 0 && texts.Count == 0) return "null";

        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            if (others.Count == 0)
            {
                w.WriteStartArray();
                foreach (var t in texts) w.WriteStringValue(masker.Apply(t));
                w.WriteEndArray();
            }
            else
            {
                w.WriteStartObject();
                w.WriteStartArray("text");
                foreach (var t in texts) w.WriteStringValue(masker.Apply(t));
                w.WriteEndArray();
                w.WriteStartArray("other");
                foreach (var o in others)
                {
                    w.WriteStartObject();
                    WriteCopy(w, "type", o);
                    WriteCopy(w, "mimeType", o);
                    var chars = 0;
                    if (o.ValueKind == JsonValueKind.Object && o.TryGetProperty("data", out var data))
                        chars =
                            data.ValueKind == JsonValueKind.String ? data.GetString()!.Length
                            : data.GetRawText().Length;
                    w.WriteNumber("chars", chars);
                    w.WriteEndObject();
                }

                w.WriteEndArray();
                w.WriteEndObject();
            }
        }

        return System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);

        void WriteCopy(Utf8JsonWriter wr, string name, JsonElement obj)
        {
            if (obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(name, out var v)
                && v.ValueKind == JsonValueKind.String)
                wr.WriteString(name, masker.Apply(v.GetString()!));
            else
                wr.WriteNull(name);
        }
    }

    /// <summary>True when an isError result's only content is one JSON object text with <c>exit</c> and
    /// <c>output</c>.</summary>
    public static bool IsEnvelopeError(JsonElement result, out string text)
    {
        text = "";
        if (result.ValueKind != JsonValueKind.Object || !result.TryGetProperty("content", out var content) ||
            content.ValueKind != JsonValueKind.Array) return false;
        string? only = null;
        foreach (var item in content.EnumerateArray())
        {
            var isText = item.ValueKind == JsonValueKind.Object &&
                         item.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
                             && type.GetString() == "text";
            if (!isText) continue;
            if (only is not null) return false;
            only = item.TryGetProperty("text", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
        }

        if (only is null) return false;
        try
        {
            using var doc =
                JsonDocument.Parse(only, new JsonDocumentOptions { MaxDepth = McpStdioConnector.MaxMessageDepth });
            if (doc.RootElement.ValueKind != JsonValueKind.Object ||
                !doc.RootElement.TryGetProperty("exit", out _) || !doc.RootElement.TryGetProperty("output", out _))
                return false;
        }
        catch (JsonException)
        {
            return false;
        }

        text = only;
        return true;
    }

    public static string QuoteJson(string value)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStringValue(value);
        }

        return System.Text.Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
    }
}
