using System.Buffers;
using System.Text;
using System.Text.Json;
using OmlCodeMode.Errors;
using OmlCodeMode.Models;
using OmlCodeMode.Records;

namespace OmlCodeMode.Runtime;

/// <summary>
/// Produces compact structural shape summaries and resolves dotted/indexed --select queries without reflection.
/// </summary>
public static class JsonPathSelector
{
    public static string DescribeShape(string json, int maxDepth = 2)
    {
        if (string.IsNullOrWhiteSpace(json))
            return "empty";

        try
        {
            using var doc = JsonDocument.Parse(json);
            return DescribeElement(doc.RootElement, 0, Math.Max(0, maxDepth));
        }
        catch (JsonException)
        {
            return $"string ({json.Length} chars)";
        }
    }

    private static string DescribeElement(JsonElement el, int depth, int maxDepth)
    {
        switch (el.ValueKind)
        {
            case JsonValueKind.Object:
                {
                    var keys = new List<string>();
                    var total = 0;
                    foreach (var prop in el.EnumerateObject())
                    {
                        total++;
                        if (keys.Count < 8)
                        {
                            var valDesc = depth >= maxDepth
                                ? DescribeLeafOrShallow(prop.Value)
                                : DescribeElement(prop.Value, depth + 1, maxDepth);
                            keys.Add($"{prop.Name}: {valDesc}");
                        }
                    }

                    if (total == 0)
                        return depth == 0 ? "object({})" : "{}";

                    var suffix = total > 8 ? $", +{total - 8} more" : string.Empty;
                    var body = "{" + string.Join(", ", keys) + suffix + "}";
                    return depth == 0 ? $"object({body})" : body;
                }

            case JsonValueKind.Array:
                {
                    var len = el.GetArrayLength();
                    if (len == 0)
                        return "[] (0 items)";
                    if (depth >= maxDepth)
                        return $"[{len} items]";

                    var first = DescribeElement(el[0], depth + 1, maxDepth);
                    return $"[{first} x {len}]";
                }

            case JsonValueKind.String:
                {
                    var s = el.GetString() ?? "";
                    return s.Length > 64 ? $"string ({s.Length} chars)" : "string";
                }

            case JsonValueKind.Number:
                return "number";

            case JsonValueKind.True:
            case JsonValueKind.False:
                return "boolean";

            case JsonValueKind.Null:
            case JsonValueKind.Undefined:
                return "null";

            default:
                return "unknown";
        }
    }

    private static string DescribeLeafOrShallow(JsonElement el) => el.ValueKind switch
    {
        JsonValueKind.Object => "{...}",
        JsonValueKind.Array => $"[{el.GetArrayLength()} items]",
        JsonValueKind.String => (el.GetString()?.Length ?? 0) > 64 ? $"string ({el.GetString()!.Length} chars)"
            : "string",
        JsonValueKind.Number => "number",
        JsonValueKind.True or JsonValueKind.False => "boolean",
        JsonValueKind.Null or JsonValueKind.Undefined => "null",
        _ => "unknown",
    };

    public static string SelectPath(ExecutionOutcome outcome, IReadOnlyList<LogEntry> entries, string path)
    {
        if (string.IsNullOrWhiteSpace(path))
            throw CodemodeException.UsageError(
                "Selection path cannot be empty.",
                "Specify a path like 'result.rows.0.id', 'logs', 'calls', 'stats.toolCalls', or 'code'.");

        var segments = ParseSegments(path);
        if (segments.Count == 0)
            throw CodemodeException.UsageError($"Invalid selection path '{path}'.");

        var root = segments[0];
        var tail = segments.Skip(1).ToList();

        var rootJson = root switch
        {
            "status" => JsonString(outcome.Status),
            "executionId" => JsonString(outcome.ExecutionId),
            "verification" => JsonString(outcome.Verification),
            "resultShape" => outcome.ResultShape is null ? "null" : JsonString(outcome.ResultShape),
            "resultRepr" => outcome.ResultRepr is null ? "null" : JsonString(outcome.ResultRepr),
            "logs" => JsonString(outcome.Logs ?? string.Empty),
            "code" => JsonString(entries.FirstOrDefault(e => e.Kind == "start")?.Code ?? string.Empty),
            "calls" => BuildCallsJson(entries),
            "stats" => BuildStatsJson(outcome.Stats),
            "error" => BuildErrorJson(outcome.Error),
            "pending" => BuildPendingJson(outcome.Pending),
            "result" => entries.LastOrDefault(e => e.Kind == "finish")?.ResultJson ?? outcome.ResultJson ?? "null",
            _ => null,
        };

        if (rootJson is null)
            throw CodemodeException.UsageError(
                $"Unknown root field '{root}' in path '{path}'.",
                "Supported roots: result, logs, code, calls, stats, error, pending, status, executionId, resultShape, verification.");

        if (tail.Count == 0)
            return rootJson;

        return NavigateJson(rootJson, tail, path);
    }

    private static List<string> ParseSegments(string path)
    {
        var list = new List<string>();
        var rawParts = path.Split('.', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (var part in rawParts)
        {
            var idx = part.IndexOf('[');
            if (idx < 0)
            {
                list.Add(part);
                continue;
            }

            if (idx > 0)
                list.Add(part[..idx]);

            var span = part.AsSpan(idx);
            while (span.Length > 0)
            {
                if (span[0] != '[')
                    break;
                var end = span.IndexOf(']');
                if (end <= 1)
                    break;
                list.Add(span.Slice(1, end - 1).ToString());
                span = span[(end + 1)..];
            }
        }
        return list;
    }

    private static string NavigateJson(string json, List<string> segments, string fullPath)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            var cur = doc.RootElement;

            foreach (var seg in segments)
            {
                if (cur.ValueKind == JsonValueKind.Array && int.TryParse(seg, out var index))
                {
                    if (index < 0 || index >= cur.GetArrayLength())
                        throw CodemodeException.UsageError(
                            $"Array index {index} out of bounds in '{fullPath}' (length {cur.GetArrayLength()}).");
                    cur = cur[index];
                    continue;
                }

                if (cur.ValueKind == JsonValueKind.Object)
                {
                    if (cur.TryGetProperty(seg, out var prop))
                    {
                        cur = prop;
                        continue;
                    }

                    // Case-insensitive fallback (e.g. camelCase vs PascalCase)
                    var matched = false;
                    foreach (var p in cur.EnumerateObject())
                    {
                        if (string.Equals(p.Name, seg, StringComparison.OrdinalIgnoreCase))
                        {
                            cur = p.Value;
                            matched = true;
                            break;
                        }
                    }

                    if (matched)
                        continue;

                    throw CodemodeException.UsageError($"Property '{seg}' not found while resolving '{fullPath}'.");
                }

                throw CodemodeException.UsageError(
                    $"Cannot traverse segment '{seg}' on JSON {cur.ValueKind} in '{fullPath}'.");
            }

            return cur.GetRawText();
        }
        catch (JsonException ex)
        {
            throw CodemodeException.UsageError(
                $"Selected value is not valid JSON while resolving '{fullPath}': {ex.Message}");
        }
    }

    private static string JsonString(string value)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStringValue(value);
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string BuildCallsJson(IReadOnlyList<LogEntry> entries)
    {
        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        foreach (var e in entries)
        {
            if (e.Kind is not ("call" or "call_denied" or "call_failed"))
                continue;
            writer.WriteStartObject();
            if (e.Seq is { } s)
                writer.WriteNumber("seq", s);
            writer.WriteString("kind", e.Kind);
            writer.WriteString("tool", e.Tool ?? string.Empty);
            WriteRawOrString(writer, "args", e.ArgsJson);
            if (e.ResultJson is not null)
                WriteRawOrString(writer, "result", e.ResultJson);
            if (e.ErrorType is not null)
                writer.WriteString("errorType", e.ErrorType);
            if (e.ErrorMessage is not null)
                writer.WriteString("errorMessage", e.ErrorMessage);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string BuildStatsJson(ExecutionStats? stats)
    {
        if (stats is null)
            return "null";

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteNumber("toolCalls", stats.ToolCalls);
        writer.WriteNumber("replayed", stats.Replayed);
        writer.WriteNumber("reused", stats.Reused);
        writer.WriteNumber("toolResultBytes", stats.ToolResultBytes);
        writer.WriteNumber("durationMs", stats.DurationMs);
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string BuildErrorJson(ExecutionError? error)
    {
        if (error is null)
            return "null";

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartObject();
        writer.WriteString("type", error.Type);
        writer.WriteString("message", error.Message);
        if (error.Hint is not null)
            writer.WriteString("hint", error.Hint);
        if (error.Traceback is not null)
            writer.WriteString("traceback", error.Traceback);
        writer.WriteEndObject();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static string BuildPendingJson(PendingCall[]? pending)
    {
        if (pending is null)
            return "null";

        var buffer = new ArrayBufferWriter<byte>();
        using var writer = new Utf8JsonWriter(buffer);
        writer.WriteStartArray();
        foreach (var p in pending)
        {
            writer.WriteStartObject();
            writer.WriteNumber("seq", p.Seq);
            writer.WriteString("tool", p.Tool);
            writer.WriteString("argsJson", p.ArgsJson);
            writer.WriteString("rule", p.Rule);
            writer.WriteBoolean("argsTruncated", p.ArgsTruncated);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.Flush();
        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }

    private static void WriteRawOrString(Utf8JsonWriter writer, string propName, string? rawJson)
    {
        if (string.IsNullOrWhiteSpace(rawJson))
        {
            writer.WriteNull(propName);
            return;
        }

        try
        {
            using var doc = JsonDocument.Parse(rawJson);
            writer.WritePropertyName(propName);
            doc.RootElement.WriteTo(writer);
        }
        catch (JsonException)
        {
            writer.WriteString(propName, rawJson);
        }
    }
}
