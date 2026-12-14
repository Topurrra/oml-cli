using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Shared;

namespace OmlCli.Core.Checks;

// --compare <earlier.json>: what changed since an earlier run's --json file. Modules are identified by name, edges by
// (from, to); external modules count like the others.
static partial class Architecture
{
    internal sealed record Earlier(string? since, string[] modules, (string from, string to)[] edges);
    internal sealed record Difference(
        string[] addedModules,
        string[] removedModules,
        (string from, string to)[] addedEdges,
        (string from, string to)[] removedEdges);

    // Pure: lists in, sorted ordinal difference out. Duplicates count once; the input order changes nothing.
    internal static Difference Diff(
        IEnumerable<string> oldModules,
        IEnumerable<string> newModules,
        IEnumerable<(string from, string to)> oldEdges,
        IEnumerable<(string from, string to)> newEdges)
    {
        var edgeOrder = Comparer<(string from, string to)>.Create(
            (a, b) =>
            {
                var c = string.CompareOrdinal(a.from, b.from);
                return c != 0 ? c : string.CompareOrdinal(a.to, b.to);
            });
        string[] Only(IEnumerable<string> a, IEnumerable<string> b) =>
            a.Except(b, StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        (string from, string to)[] OnlyEdges(
            IEnumerable<(string from, string to)> a, IEnumerable<(string from, string to)> b) =>
            a.Except(b).Order(edgeOrder).ToArray();
        return new(
            Only(newModules, oldModules), Only(oldModules, newModules), OnlyEdges(newEdges, oldEdges),
            OnlyEdges(oldEdges, newEdges));
    }

    // The earlier run's --json file, checked before anything is written. Exit 2 with the one fix.
    internal static Earlier ReadEarlier(string path)
    {
        const string Fix = "Give the --json file that an earlier 'oml architecture' run wrote.";
        var full = Path.GetFullPath(path);
        if (!File.Exists(full)) throw new CliError($"--compare file not found: {path}. {Fix}", 2);
        JsonNode? root;
        try { root = JsonNode.Parse(File.ReadAllText(full)); }
        catch (Exception e) when (e is JsonException or IOException or UnauthorizedAccessException)
        {
            throw new CliError($"--compare file is not valid JSON: {path}. {Fix}", 2);
        }
        if (root is not JsonObject doc) throw new CliError($"--compare file is not a JSON object: {path}. {Fix}", 2);
        if (doc["schema"] is not JsonValue schema || !schema.TryGetValue<int>(out var number) || number != 1)
            throw new CliError($"--compare file does not have \"schema\": 1: {path}. {Fix}", 2);
        string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
        var modules = (doc["modules"] as JsonArray ?? []).Select(m => Str((m as JsonObject)?["name"]))
            .OfType<string>().ToArray();
        var edges = (doc["edges"] as JsonArray ?? [])
            .Select(e => (from: Str((e as JsonObject)?["from"]), to: Str((e as JsonObject)?["to"])))
            .Where(e => e.from is not null && e.to is not null).Select(e => (e.from!, e.to!)).ToArray();
        return new(Str(doc["generatedAt"]), modules, edges);
    }

    // The "compare" object of the document, from the run's own document.
    internal static JsonObject CompareNode(Earlier earlier, string file, JsonObject now)
    {
        var diff = Diff(
            earlier.modules,
            now["modules"]!.AsArray().Select(m => Text(m!.AsObject(), "name")),
            earlier.edges,
            now["edges"]!.AsArray().Select(e => (Text(e!.AsObject(), "from"), Text(e.AsObject(), "to"))));
        JsonArray Names(string[] list) => new(list.Select(m => (JsonNode)JsonValue.Create(m)!).ToArray());
        JsonArray Edges((string from, string to)[] list) =>
            new(list.Select(e => (JsonNode)new JsonObject { ["from"] = e.from, ["to"] = e.to }).ToArray());
        return new JsonObject
        {
            ["since"] = earlier.since,
            ["file"] = file,
            ["addedModules"] = Names(diff.addedModules),
            ["removedModules"] = Names(diff.removedModules),
            ["addedEdges"] = Edges(diff.addedEdges),
            ["removedEdges"] = Edges(diff.removedEdges)
        };
    }
}
