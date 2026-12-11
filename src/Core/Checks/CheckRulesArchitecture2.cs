using System.Text.Json.Nodes;

namespace OmlCli.Core.Checks;

// The cross-module and cross-application rules of OutSystems Code Quality that the first seven architecture rules do
// not cover. All are off by default (CheckCatalog.Classic). `oml check` asks for them (Read(extraRules: true)); `oml
// architecture` never lists them. An application is what oml can read offline: the .oap package a module is in, or
// oml-applications.json (oml studio pull). Modules with no application, and external producers, are left out of the
// application rules. An application sits in the class most of its modules are in (EndUser, Orchestration, Core,
// Foundation); a tie goes to the class nearer the user.
static partial class Architecture
{
    internal static readonly string[] MoreRules =
    [
        "orchestration-provides-services",
            "orchestration-app-provides-services",
            "enduser-app-provides-services",
            "core-app-used-by-foundation",
        "app-cycle", "core-sublayer-upward", "foundation-ui",
    ];

    static readonly string[] Classes = ["EndUser", Orchestration, "Core", "Foundation"];
    // Core sublayers from name suffixes: Core services (_CS) sit under business logic, APIs, sync and widgets.
    static readonly string[] UpperCoreSuffixes = ["_BL", "_API", "_Sync", "_CW"];

    static bool RealApp(string app) => app is not ("(no application)" or "(external)" or "");

    static string ClassOf(JsonObject m) =>
        m["orchestration"]?.GetValue<bool>() == true ? Orchestration : Text(m, "layer");

    static bool Services(Edge e) => e.elements.Any(x => x.kind != "Screen");

    internal static List<Finding> AnalyzeMore(
        Dictionary<string, Snapshot> snapshots, Dictionary<string, JsonObject> modules, List<Edge> edges)
    {
        var result = new List<Finding>();
        ModuleFindings(snapshots, modules, edges, result);
        ApplicationFindings(snapshots, modules, edges, result);
        return result;
    }

    static void ModuleFindings(
        Dictionary<string, Snapshot> snapshots,
        Dictionary<string, JsonObject> modules,
        List<Edge> edges,
        List<Finding> result)
    {
        void Add(string id, string severity, string title, string[] names, string detail, string fix) =>
            result.Add(new(id, severity, title, names, detail, fix));
        bool Own(string name) => snapshots.ContainsKey(name);
        foreach (var group in edges.Where(
            e => Own(e.from) && Own(e.to) && !e.from.Equals(e.to, StringComparison.OrdinalIgnoreCase)
            && modules[e.to]["orchestration"]?.GetValue<bool>() == true && Text(modules[e.from], "layer") != "EndUser"
                && Services(e)).GroupBy(e => e.to, StringComparer.OrdinalIgnoreCase))
        {
            var users =
                group.Select(e => e.from).Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase).ToArray();
            Add(
                "orchestration-provides-services",
                "medium",
                "An Orchestration module provides services to modules that are not end-user",
                [group.Key, .. users],
                $"{group.Key} is an Orchestration module and {string.Join(", ", users)} use its elements. Orchestration only calls lower layers; the end-user modules above it are its only consumers.",
                "Move the elements the other modules use into a Core module, and keep the orchestration for the end-user modules.");
        }
        foreach (var s in snapshots.Values)
        {
            var m = s.data;
            if (Text(m, "layer") == "Foundation" && Count(m, "screens") > 0)
                Add(
                    "foundation-ui",
                    "medium",
                    "A Foundation module contains screens",
                    [Text(m, "name")],
                    "Foundation screens couple technical utilities to a user interface.",
                    "Move user screens into an end-user module.");
        }
        foreach (var e in edges.Where(
            e => Own(e.from) && Own(e.to) && !e.from.Equals(e.to, StringComparison.OrdinalIgnoreCase)))
        {
            string Sub(string name) =>
                Text(modules[name], "layerReason") is var r && r.StartsWith("suffix ", StringComparison.Ordinal)
                && Text(modules[name], "layer") == "Core"
                ? UpperCoreSuffixes.Concat(["_CS"]).FirstOrDefault(x => r == "suffix " + x) ?? "" : "";
            if (Sub(e.from) == "_CS" && UpperCoreSuffixes.Contains(Sub(e.to)))
                Add(
                    "core-sublayer-upward",
                    "medium",
                    "A Core services module uses a higher Core sublayer",
                    [e.from, e.to],
                    $"{e.from} (Core services, _CS) uses {e.to} ({Sub(e.to)}), a sublayer above it. The module that provides services to a lower sublayer cannot be reused below it.",
                    "Move what both need into the lower sublayer, or remove this dependency.");
        }
    }

    static void ApplicationFindings(
        Dictionary<string, Snapshot> snapshots,
        Dictionary<string, JsonObject> modules,
        List<Edge> edges,
        List<Finding> result)
    {
        void Add(string id, string severity, string title, string[] names, string detail, string fix) =>
            result.Add(new(id, severity, title, names, detail, fix));
        bool Own(string name) => snapshots.ContainsKey(name);
        var apps =
            snapshots.Values.Select(s => s.data).Where(m => RealApp(Text(m, "application")))
                .GroupBy(m => Text(m, "application"), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g =>
                    g.GroupBy(ClassOf).OrderByDescending(c => c.Count()).ThenBy(c => Array.IndexOf(Classes, c.Key))
                        .First().Key,
                StringComparer.OrdinalIgnoreCase);
        if (apps.Count < 2) return;
        // One entry per pair of applications: the cross-application edges, with a representative element.
        var pairs = new Dictionary<(string from, string to), List<Edge>>();
        foreach (var e in edges.Where(e => Own(e.from) && Own(e.to)))
        {
            var (a, b) = (Text(modules[e.from], "application"), Text(modules[e.to], "application"));
            if (!apps.ContainsKey(a) || !apps.ContainsKey(b) || a.Equals(b, StringComparison.OrdinalIgnoreCase))
                continue;
            if (!pairs.TryGetValue((a, b), out var list)) pairs[(a, b)] = list = [];
            list.Add(e);
        }
        string Uses(List<Edge> list) =>
            string.Join(
                ", ",
                list.Select(e => $"{e.from} uses {e.to}").Distinct(StringComparer.OrdinalIgnoreCase)
                    .Order(StringComparer.OrdinalIgnoreCase).Take(3));
        foreach (var ((a, b), list) in pairs.OrderBy(p => p.Key.from, StringComparer.OrdinalIgnoreCase)
            .ThenBy(p => p.Key.to, StringComparer.OrdinalIgnoreCase))
        {
            var service = list.Where(Services).ToList();
            if (service.Count > 0 && apps[b] == "EndUser")
                Add(
                    "enduser-app-provides-services",
                    "high",
                    "An end-user application provides services to other applications",
                    [b, a],
                    $"Application {b} is an end-user application and {a} uses its elements ({Uses(service)}). End-user applications should not provide reusable elements.", "Move the shared elements into a Core or Foundation application.");
            if (service.Count > 0 && apps[b] == Orchestration && apps[a] != "EndUser")
                Add(
                    "orchestration-app-provides-services",
                    "medium",
                    "An Orchestration application provides services to applications that are not end-user",
                    [b, a],
                    $"Application {b} is an Orchestration application and {a} ({apps[a]}) uses its elements ({Uses(service)}). Only end-user applications should consume orchestration.", "Move the elements the other applications use into a Core application.");
            if (apps[a] == "Foundation" && apps[b] == "Core")
                Add("core-app-used-by-foundation", "high", "A Foundation application uses a Core application", [a, b],
                    $"Foundation application {a} uses Core application {b} ({Uses(list)}). Foundation must not depend on business logic.", "Move the shared contract into the Foundation application, or remove this dependency.");
        }
        // Cycles between applications: one finding per cyclic group, with a closed path.
        var graph =
            apps.Keys.ToDictionary(
                k => k,
                k =>
                    pairs.Keys.Where(p => p.from.Equals(k, StringComparison.OrdinalIgnoreCase)).Select(p => p.to)
                        .Distinct(StringComparer.OrdinalIgnoreCase)
            .Order(StringComparer.OrdinalIgnoreCase).ToArray(), StringComparer.OrdinalIgnoreCase);
        var index = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var low = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        var stack = new Stack<string>();
        var active = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void Visit(string v)
        {
            index[v] = low[v] = index.Count; stack.Push(v); active.Add(v);
            foreach (var w in graph[v])
                if (!index.TryGetValue(w, out var value)) { Visit(w); low[v] = Math.Min(low[v], low[w]); }
                else if (active.Contains(w)) low[v] = Math.Min(low[v], value);
            if (low[v] != index[v]) return;
            var group = new List<string>();
            string x;
            do
            {
                x = stack.Pop();
                active.Remove(x);
                group.Add(x);
            } while (!x.Equals(v, StringComparison.OrdinalIgnoreCase));
            if (group.Count < 2) return;
            group.Sort(StringComparer.OrdinalIgnoreCase);
            var allowed = group.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var path = new List<string>();
            bool Walk(string current)
            {
                path.Add(current);
                foreach (var next in graph[current].Where(allowed.Contains))
                {
                    if (path.Contains(next, StringComparer.OrdinalIgnoreCase))
                    {
                        path.RemoveRange(0, path.FindIndex(p => p.Equals(next, StringComparison.OrdinalIgnoreCase)));
                        path.Add(next);
                        return true;
                    }
                    if (Walk(next)) return true;
                }
                path.RemoveAt(path.Count - 1); return false;
            }
            Walk(group[0]);
            Add(
                "app-cycle",
                "high",
                "Applications form a dependency cycle",
                group.ToArray(),
                "Application cycle: " + string.Join(
                    " → ", path) + ". These applications cannot be deployed or changed independently.",
                "Move shared contracts into a lower application and remove one direction of the cycle.");
        }
        foreach (var name in apps.Keys.Order(StringComparer.OrdinalIgnoreCase)) if (!index.ContainsKey(name))
            Visit(name);
    }
}
