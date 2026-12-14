using System.Text.Json.Nodes;

namespace OmlCli.Core.Specs;

// `oml apply a.json b.json out.oml`: the parts become one spec. Arrays are joined per key, objects merged,
// and two parts that disagree (a scalar, or the same element name in one list) are refused naming both files.
static class SpecMerge
{
    public sealed class Conflict(string message) : Exception(message);

    // Lists where a repeated name is normal: edits run in order, the rest hold plain values.
    static readonly HashSet<string> Repeatable = new(StringComparer.OrdinalIgnoreCase)
        { "edits", "tidyFlows", "locales", "translate", "copy", "references" };

    public static JsonNode Merge(IReadOnlyList<(string file, JsonNode? node)> specs)
    {
        var result = new JsonObject();
        var origin = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (file, node) in specs)
        {
            if (node is not JsonObject obj) throw new Conflict($"{file}: a spec must be a JSON object.");
            Into(result, obj, "$", file, origin, top: true);
        }
        return result;
    }

    static void Into(
        JsonObject target, JsonObject source, string path, string file, Dictionary<string, string> origin, bool top)
    {
        foreach (var (key, value) in source)
        {
            var at = $"{path}.{key}";
            var existing =
                target.Select(p => p.Key)
                    .FirstOrDefault(k => string.Equals(k, key, StringComparison.OrdinalIgnoreCase));
            if (existing is not null && target[existing] is { } current)
            {
                if (current is JsonObject currentObject && value is JsonObject sourceObject)
                    Into(currentObject, sourceObject, at, file, origin, top: false);
                else if (current is JsonArray currentArray && value is JsonArray sourceArray)
                    foreach (var item in sourceArray)
                    {
                        if (top && !Repeatable.Contains(key)) Claim(key, item, file, origin);
                        currentArray.Add(item?.DeepClone());
                    }
                else if (!JsonNode.DeepEquals(current, value))
                    throw new Conflict(
                        $"Specs conflict at {at}: {origin.GetValueOrDefault(at, "an earlier spec")} sets {current.ToJsonString()}, {file} sets {value?.ToJsonString() ?? "null"}. Set it in one spec only.");
                continue;
            }
            target[key] = value?.DeepClone();
            Register(value, at, file, origin, top ? key : null);
        }
    }

    // Records which file set each scalar and named list item, so a later part can be checked against it.
    static void Register(JsonNode? node, string path, string file, Dictionary<string, string> origin, string? listKey)
    {
        switch (node)
        {
            case JsonObject obj:
                foreach (var (key, value) in obj) Register(value, $"{path}.{key}", file, origin, null);
                break;
            case JsonArray array:
                if (listKey is not null && !Repeatable.Contains(listKey))
                    foreach (var item in array) Claim(listKey, item, file, origin);
                break;
            default:
                origin.TryAdd(path, file);
                break;
        }
    }

    static void Claim(string list, JsonNode? item, string file, Dictionary<string, string> origin)
    {
        var name = item switch
        {
            JsonObject o when o.FirstOrDefault(p => p.Key.Equals("name", StringComparison.OrdinalIgnoreCase))
                .Value is JsonValue v && v.TryGetValue<string>(out var n) => n,
            JsonValue v when v.TryGetValue<string>(out var n) => n,
            _ => null,
        };
        if (name is null) return;
        var id = $"{list}#{name}";
        if (origin.TryGetValue(id, out var first) && first != file)
            throw new Conflict(
                $"Specs conflict: {first} and {file} both create {list} '{name}'. Put it in one spec only.");
        origin.TryAdd(id, file);
    }
}
