using System.Text.Json;
using System.Text.Json.Nodes;
using OmlCli.Shared;

namespace OmlCli.Core.Checks;

static partial class Architecture
{
    internal static string? ApplicationHint(string omlFile) => ApplicationEntry(omlFile).application;

    // The file's application and whether oml studio pull marked it protected (an OutSystems application's module:
    // "protected": {"<path>": true} in the same file; PlatformGuard refuses to change it).
    internal static (string? application, bool isProtected) ApplicationEntry(string omlFile)
    {
        try
        {
            var full = Path.GetFullPath(omlFile);
            var dir = Path.GetDirectoryName(full);
            for (var level = 0; level < 3 && dir is not null; level++, dir = Path.GetDirectoryName(dir))
            {
                var candidate = Path.Combine(dir, ApplicationsFile);
                if (!File.Exists(candidate)) continue;
                JsonNode? doc;   // a shared reader: never blocks oml studio pull replacing the file
                using (var stream =
                    new FileStream(candidate, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var reader = new StreamReader(stream)) doc = JsonText.TryParse(reader.ReadToEnd());
                if (doc?["files"] is not JsonObject files) return (null, false);
                var relative = Path.GetRelativePath(dir, full).Replace('\\', '/');
                bool Same(string path) =>
                    string.Equals(path.Replace('\\', '/'), relative, StringComparison.OrdinalIgnoreCase);
                var marked =
                    doc["protected"] is JsonObject marks
                    && marks.Any(p => Same(p.Key) && p.Value?.GetValueKind() == JsonValueKind.True);
                foreach (var (path, app) in files)
                    if (Same(path) && app?.GetValueKind() == JsonValueKind.String
                        && app.GetValue<string>() is { Length: > 0 } name)
                        return (name, marked);
                return (null, marked);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException
            or InvalidOperationException)
        { } // applications file is only a hint
        return (null, false);
    }

    static bool IsInput(string path) => Path.GetExtension(path).ToLowerInvariant() is ".oml" or ".oap";

    internal static List<Finding> Analyze(
        Dictionary<string, Snapshot> snapshots, Dictionary<string, JsonObject> modules, List<Edge> edges)
    {
        var result = new List<Finding>();
        AnalyzeEdges(modules, edges, result);
        AnalyzeSnapshots(snapshots, edges, result);
        AnalyzeCycles(modules, edges, result);
        return result.OrderBy(f => f.severity.Rank)
            .ThenBy(f => f.id, StringComparer.Ordinal)
            .ThenBy(f => f.modules[0], StringComparer.OrdinalIgnoreCase)
            .ThenBy(f => string.Join("\n", f.modules), StringComparer.Ordinal)
            .ThenBy(f => f.detail, StringComparer.Ordinal)
            .ToList();
    }

    static void AnalyzeEdges(Dictionary<string, JsonObject> modules, List<Edge> edges, List<Finding> result)
    {
        int Rank(string name) => Array.IndexOf(Layers, Text(modules[name], "layer"));
        foreach (var e in edges)
        {
            if (Rank(e.from) > Rank(e.to))
                result.Add(new(
                    "upward-reference",
                    "high",
                    "A module references a higher layer",
                    [e.from, e.to],
                    $"{e.from} ({Text(modules[e.from], "layer")}) references {e.to} ({Text(modules[e.to], "layer")}). Higher layers should depend on lower layers so lower layers stay reusable.",
                    "Move the shared contract and implementation to a lower layer, or remove this dependency."));
            // Screen destinations are weak links between user modules (OutSystems docs); any other element is a side
            // reference.
            if (Rank(e.from) == 0 && Rank(e.to) == 0 && e.elements.Any(x => x.kind != "Screen"))
                result.Add(new(
                    "side-reference-enduser",
                    "high",
                    "EndUser modules reference each other",
                    [e.from, e.to],
                    $"{e.from} uses elements from {e.to}. End-user modules should not provide reusable elements; this couples the user applications.",
                    "Move the shared elements into a Core or Foundation module."));
        }
    }

    static void AnalyzeSnapshots(
        Dictionary<string, Snapshot> snapshots, List<Edge> edges, List<Finding> result)
    {
        foreach (var s in snapshots.Values)
        {
            var m = s.data;
            var name = Text(m, "name");
            if (Text(m, "layer") == "Core" && Count(m, "screens") > 0)
                result.Add(new(
                    "core-ui",
                    "medium",
                    "A Core module contains screens",
                    [name],
                    "Core screens couple reusable business logic to a user interface.",
                    "Move user screens into an EndUser module."));
            if (Text(m, "layer") == "Foundation" && Count(m, "entities") > 0)
                result.Add(new(
                    "foundation-business",
                    "medium",
                    "A Foundation module owns business entities",
                    [name],
                    "Non-static entities in Foundation can tie technical utilities to business data.",
                    "Move business entities into a Core module."));
            var size = SizeCounts.Sum(k => Count(m, k));
            if (size > 150)
                result.Add(new(
                    "large-module",
                    "low",
                    "A module has more than 150 actions, screens and entities",
                    [name],
                    $"{name} has {size} actions, screens and entities, which can make maintenance harder.",
                    "Split independent responsibilities into smaller modules."));
            if (s.missingDescriptions > 0)
                result.Add(new(
                    "missing-description",
                    "low",
                    "Public elements have no description",
                    [name],
                    $"{s.missingDescriptions} public elements in {name} have no description. Consumers lack guidance about their contract.",
                    "Describe the purpose and expected use of public elements."));
            if (snapshots.Count < 2) continue;
            var used = edges.Where(
                e => e.to.Equals(name, StringComparison.OrdinalIgnoreCase) && snapshots.ContainsKey(e.from)
                    && !e.from.Equals(name, StringComparison.OrdinalIgnoreCase))
                .SelectMany(e => e.elements)
                .ToHashSet();
            var unused = s.exports.Where(
                e => e.kind is "Entity" or "StaticEntity" or "ServerAction" or "ServiceAction"
                    or "ClientAction" or "Block")
                .Where(e => !used.Contains(e))
                .ToArray();
            if (unused.Length > 0)
                result.Add(new(
                    "unused-public",
                    "low",
                    "Public elements have no input consumer",
                    [name],
                    $"No other input module imports these elements: {string.Join(", ", unused.Select(e => e.name).Order(StringComparer.OrdinalIgnoreCase).ThenBy(n => n, StringComparer.Ordinal))}. Consumers outside the input may still use them.",
                    "Check other applications before making unused contracts private."));
        }
    }

    // Tarjan SCC: one finding per cyclic component, with an actual closed path in the detail.
    static void AnalyzeCycles(
        Dictionary<string, JsonObject> modules, List<Edge> edges, List<Finding> result)
    {
        var adjacency = modules.Keys.ToDictionary(
            k => k,
            k => edges.Where(e => e.from.Equals(k, StringComparison.OrdinalIgnoreCase))
                .Select(e => e.to)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToArray(),
            StringComparer.OrdinalIgnoreCase);
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var low = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(string v)
        {
            index[v] = low[v] = index.Count;
            stack.Push(v);
            active.Add(v);
            foreach (var w in adjacency[v])
                if (!index.TryGetValue(w, out var value)) { Visit(w); low[v] = Math.Min(low[v], low[w]); }
                else if (active.Contains(w)) low[v] = Math.Min(low[v], value);
            if (low[v] != index[v]) return;
            var component = new List<string>();
            string w2;
            do
            {
                w2 = stack.Pop();
                active.Remove(w2);
                component.Add(w2);
            } while (!w2.Equals(v, StringComparison.OrdinalIgnoreCase));
            if (component.Count == 1 && !adjacency[v].Contains(v, StringComparer.OrdinalIgnoreCase)) return;
            component.Sort(StringComparer.OrdinalIgnoreCase);
            var path = FindCyclePath(component, adjacency);
            result.Add(new(
                "cycle",
                "high",
                "Modules form a dependency cycle",
                component.ToArray(),
                "Dependency cycle: " + string.Join(" → ", path) + ". These modules cannot evolve independently.",
                "Move shared contracts to a lower module and remove one direction of the cycle."));
        }
        foreach (var name in modules.Keys.Order(StringComparer.OrdinalIgnoreCase))
            if (!index.ContainsKey(name)) Visit(name);
    }

    static List<string> FindCyclePath(List<string> component, Dictionary<string, string[]> adjacency)
    {
        var allowed = component.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var path = new List<string>();
        var onPath = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        bool Cycle(string current)
        {
            path.Add(current);
            onPath.Add(current);
            foreach (var next in adjacency[current].Where(allowed.Contains))
            {
                if (onPath.Contains(next))
                {
                    path.RemoveRange(0, path.FindIndex(p => p.Equals(next, StringComparison.OrdinalIgnoreCase)));
                    path.Add(next);
                    return true;
                }
                if (Cycle(next)) return true;
            }
            onPath.Remove(current);
            path.RemoveAt(path.Count - 1);
            return false;
        }
        Cycle(component[0]);
        return path;
    }

    // Direct and transitive downstream consumers for every module in the dependency graph.
    internal static Dictionary<string, object> ComputeBlastRadius(
        Dictionary<string, JsonObject> modules, List<Edge> edges)
    {
        var reverse = modules.Keys.ToDictionary(
            k => k,
            _ => new List<string>(),
            StringComparer.OrdinalIgnoreCase);
        foreach (var e in edges)
        {
            if (reverse.TryGetValue(e.to, out var consumers)
                && !e.from.Equals(e.to, StringComparison.OrdinalIgnoreCase)
                && !consumers.Contains(e.from, StringComparer.OrdinalIgnoreCase))
                consumers.Add(e.from);
        }

        var result = new Dictionary<string, object>(StringComparer.OrdinalIgnoreCase);
        foreach (var name in modules.Keys.Order(StringComparer.OrdinalIgnoreCase))
        {
            var direct = reverse[name].Order(StringComparer.OrdinalIgnoreCase).ToArray();
            var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { name };
            var queue = new Queue<string>(direct);
            var transitive = new List<string>();
            while (queue.Count > 0)
            {
                var cur = queue.Dequeue();
                if (!visited.Add(cur)) continue;
                transitive.Add(cur);
                if (reverse.TryGetValue(cur, out var next))
                    foreach (var n in next)
                        if (!visited.Contains(n)) queue.Enqueue(n);
            }
            transitive.Sort(StringComparer.OrdinalIgnoreCase);
            result[name] = new
            {
                directConsumers = direct,
                transitiveConsumers = transitive.ToArray(),
                count = transitive.Count,
            };
        }
        return result;
    }

    // Structured list of public exports that zero other input modules reference.
    internal static object[] ComputeDeadPublic(
        Dictionary<string, Snapshot> snapshots, List<Edge> edges)
    {
        if (snapshots.Count < 2) return [];
        var list = new List<object>();
        foreach (var s in snapshots.Values.OrderBy(x => Text(x.data, "name"), StringComparer.OrdinalIgnoreCase))
        {
            var name = Text(s.data, "name");
            var used = edges.Where(
                e => e.to.Equals(name, StringComparison.OrdinalIgnoreCase) && snapshots.ContainsKey(e.from)
                    && !e.from.Equals(name, StringComparison.OrdinalIgnoreCase))
                .SelectMany(e => e.elements)
                .ToHashSet();
            var unused = s.exports
                .Where(e => e.kind is "Entity" or "StaticEntity" or "ServerAction" or "ServiceAction"
                    or "ClientAction" or "Block")
                .Where(e => !used.Contains(e))
                .OrderBy(e => e.kind, StringComparer.Ordinal)
                .ThenBy(e => e.name, StringComparer.OrdinalIgnoreCase)
                .Select(e => new { e.kind, e.name })
                .ToArray();
            if (unused.Length > 0)
                list.Add(new { module = name, count = unused.Length, elements = unused });
        }
        return list.ToArray();
    }

    // Simple producers-first topological order (safe inside OmlReadOnly, which excludes PublishOrder.cs).
    internal static object ComputeSimplePublishOrder(
        Dictionary<string, Snapshot> snapshots, List<Edge> edges)
    {
        var own = snapshots.Values
            .Where(s => Text(s.data, "kind") != "Extension")
            .Select(s => Text(s.data, "name"))
            .Order(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var ownSet = own.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var deps = own.ToDictionary(
            n => n,
            _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase),
            StringComparer.OrdinalIgnoreCase);
        foreach (var e in edges)
        {
            if (ownSet.Contains(e.from) && ownSet.Contains(e.to)
                && !e.from.Equals(e.to, StringComparison.OrdinalIgnoreCase))
                deps[e.from].Add(e.to);
        }

        var remaining = new HashSet<string>(own, StringComparer.OrdinalIgnoreCase);
        var levels = new List<object>();
        var order = new List<object>();
        var level = 0;
        while (remaining.Count > 0)
        {
            var ready = remaining
                .Where(m => !deps[m].Any(remaining.Contains))
                .Order(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (ready.Count == 0) break; // cycle remains
            foreach (var m in ready)
            {
                remaining.Remove(m);
                order.Add(new { module = m, level });
            }
            levels.Add(ready.ToArray());
            level++;
        }
        return new
        {
            order = order.ToArray(),
            cycles = remaining.Order(StringComparer.OrdinalIgnoreCase).ToArray(),
        };
    }

    // In-memory what-if simulator: applies hypothetical layer moves and dropped edges without touching .oml files.
    internal static JsonObject Simulate(
        Dictionary<string, Snapshot> snapshots,
        Dictionary<string, JsonObject> modules,
        List<Edge> edges,
        List<Finding> beforeFindings,
        IReadOnlyList<(string Module, string Layer)> moves,
        IReadOnlyList<(string From, string To)> drops)
    {
        var simModules = modules.ToDictionary(
            kv => kv.Key,
            kv => kv.Value.DeepClone().AsObject(),
            StringComparer.OrdinalIgnoreCase);
        var simSnapshots = snapshots.ToDictionary(
            kv => kv.Key,
            kv => new Snapshot(simModules[kv.Key], kv.Value.exports, kv.Value.missingDescriptions),
            StringComparer.OrdinalIgnoreCase);
        var appliedMoves = new List<object>();
        foreach (var (mod, layer) in moves)
        {
            if (!simModules.TryGetValue(mod, out var m)) continue;
            var oldLayer = Text(m, "layer");
            m["layer"] = layer;
            m["layerReason"] = "simulated move";
            appliedMoves.Add(new { module = mod, from = oldLayer, to = layer });
        }
        var dropSet = drops
            .Select(d => (d.From.ToUpperInvariant(), d.To.ToUpperInvariant()))
            .ToHashSet();
        var simEdges = edges
            .Where(e => !dropSet.Contains((e.from.ToUpperInvariant(), e.to.ToUpperInvariant())))
            .ToList();
        var afterFindings = Analyze(simSnapshots, simModules, simEdges);

        static string FKey(Finding f) =>
            $"{f.id}|{string.Join(",", f.modules.Order(StringComparer.OrdinalIgnoreCase))}|{f.detail}";
        var beforeSet = beforeFindings.Select(FKey).ToHashSet(StringComparer.Ordinal);
        var afterSet = afterFindings.Select(FKey).ToHashSet(StringComparer.Ordinal);
        var resolved = beforeFindings.Where(f => !afterSet.Contains(FKey(f))).ToArray();
        var introduced = afterFindings.Where(f => !beforeSet.Contains(FKey(f))).ToArray();

        return Obj(new
        {
            moves = appliedMoves.ToArray(),
            drops = drops.Select(d => new { from = d.From, to = d.To }).ToArray(),
            beforeCount = beforeFindings.Count,
            afterCount = afterFindings.Count,
            cyclesBefore = beforeFindings.Count(f => f.id == "cycle"),
            cyclesAfter = afterFindings.Count(f => f.id == "cycle"),
            resolved,
            introduced,
        });
    }
}
