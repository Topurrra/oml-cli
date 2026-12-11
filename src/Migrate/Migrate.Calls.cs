using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OmlCli.Migrate;

static partial class Migrate
{
    // The entity-action calls in the output of `oml batch` over `oml tree` steps (one per element of `logic`, in
    // order). Each result is {step, args, exitCode, output}; the output is the tree: nodes with kind, name, path, `ref`
    // (the called action of an Execute node, by name) and `children`. An entity action is called by its own name
    // (CreateOrder), so a node whose ref is Create/CreateOrUpdate/Update/Delete plus an entity name of this module is
    // the call. The step asks for the whole tree (--depth 99); a tree oml tree still reports as cut (`truncated`) is
    // noted. The calls of copied server and service actions inside the copied logic (the same tree batch as FindCalls).
    internal static List<ActionCall> FindActionCalls(JsonNode? batch, List<(string query, string name)> logic)
    {
        var copied =
            logic.Where(
                l =>
                    l.query.StartsWith("ServerAction:", StringComparison.Ordinal)
                    || l.query.StartsWith("ServiceAction:", StringComparison.Ordinal)).Select(l => l.name)
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var calls = new List<ActionCall>();
        var results = (P(batch, "results") as JsonArray)?.ToArray() ?? [];
        for (var i = 0; i < logic.Count && i < results.Length; i++)
        {
            if (P(results[i], "output") is not JsonObject tree || P(tree, "error") is not null) continue;
            var caller = logic[i].name;
            void Walk(JsonNode? n)
            {
                if (n is not JsonObject node) return;
                if ((S(node, "kind") ?? S(node, "type"))?.StartsWith("Execute", StringComparison.Ordinal) == true
                    && S(node, "ref") is { } called
                    && copied.Contains(called) && S(node, "path") is { } path)
                    calls.Add(
                        new ActionCall(
                            caller, path, copied.First(c => c.Equals(called, StringComparison.OrdinalIgnoreCase))));
                foreach (var c in (P(node, "children") as JsonArray)?.ToArray() ?? []) Walk(c);
            }
            Walk(tree);
        }
        return calls;
    }
    internal static List<SessionWrite> FindSessionWrites(JsonNode? batch, List<(string query, string name)> logic)
    {
        var writes = new List<SessionWrite>();
        var results = (P(batch, "results") as JsonArray)?.ToArray() ?? [];
        for (var i = 0; i < logic.Count && i < results.Length; i++)
        {
            if (P(results[i], "output") is not JsonObject tree || P(tree, "error") is not null) continue;
            var action = logic[i].name;
            void Walk(JsonNode? n)
            {
                if (n is not JsonObject node) return;
                if (S(node, "kind") == "Assign" && S(node, "path") is { } path)
                    foreach (var assignment in (P(node, "children") as JsonArray ?? []).OfType<JsonObject>()
                        .Where(c => S(c, "kind") == "Assignment"))
                        if ((P(assignment, "children") as JsonArray)?.OfType<JsonObject>()
                            .FirstOrDefault() is { } target
                            && Regex.Match(S(target, "text") ?? "", @"^\s*Session\.(\w+)") is { Success: true } m)
                            writes.Add(new SessionWrite(action, path, m.Groups[1].Value));
                foreach (var c in (P(node, "children") as JsonArray)?.ToArray() ?? []) Walk(c);
            }
            Walk(tree);
        }
        return writes.Distinct().ToList();
    }

    internal static List<Call> FindCalls(
        JsonNode batch, List<(string query, string name)> logic, string[] entities, List<string> notes)
    {
        var actions = new Dictionary<string, (string entity, string op)>(StringComparer.Ordinal);
        foreach (var e in entities) foreach (var op in EntityOps) actions.TryAdd(op + e, (e, op));
        var calls = new List<Call>();
        var pageOnly = new List<string>();
        var results = (P(batch, "results") as JsonArray)?.ToArray() ?? [];
        for (var i = 0; i < logic.Count; i++)
        {
            var output = i < results.Length ? P(results[i], "output") : null;
            if (output is not JsonObject tree || P(tree, "error") is not null)
            {
                notes.Add(
                    $"oml tree could not read {logic[i].name}: {(output is JsonObject o ? S(o, "error") : "no result")}; look for entity writes in it by hand.");
                continue;
            }
            if (P(tree, "truncated") is not null)
                notes.Add(
                    $"The tree of {logic[i].name} was cut: an entity write deep in it may be missing from the repoint edits; apply will report a direct write as an error.");
            var name = logic[i].name;
            void Walk(JsonNode? n)
            {
                if (n is not JsonObject node) return;
                // Only the call node itself: its Sequence child (the connector to the next node) carries the same ref.
                if ((S(node, "kind") ?? S(node, "type"))?.StartsWith("Execute", StringComparison.Ordinal) == true
                    && S(node, "ref") is { } called && actions.TryGetValue(called, out var hit)
                        && S(node, "path") is { } path)
                    calls.Add(new Call(name, path, S(node, "name") ?? "", hit.entity, hit.op));
                if ((S(node, "kind") ?? S(node, "type"))?.StartsWith("Execute", StringComparison.Ordinal) == true
                    && S(node, "ref") is { } r2 && PageOnly.Contains(r2))
                    pageOnly.Add($"{name} calls {r2}");
                foreach (var c in (P(node, "children") as JsonArray)?.ToArray() ?? []) Walk(c);
            }
            Walk(tree);
        }
        if (pageOnly.Count > 0)
            notes.Add(
                $"Copied server logic calls platform actions that work only on a Traditional Web page: {string.Join("; ", pageOnly.Distinct())}. "
            + "Rewrite those parts for Reactive (JavaScript runs in a client action; tags go in the theme or a script) after the copy.");
        return calls;
    }
}
