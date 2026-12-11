using System.Collections;
using OmlCli.Core.Checks;
using OmlCli.Core.Visuals;
using OutSystems.Model;
using OutSystems.Model.Logic.Nodes;

namespace OmlCli.Core.Inspection;

// `oml flow <module.oml> <Element>`: one flow (an action, screen action, data action or preparation) as a graph:
// its nodes with their Service Studio positions (model units, as FlowLayout reads them) and its connectors. The Dif
// page draws it, and diffs two of them (`flow diff`), so a person sees the logic the agent changed, from the model.
// A node's id is its path segment under the flow (its name, or Kind[index] when it has none): the same node in the
// module and its staged copy has the same id, which is what a diff matches on.
static class FlowGraph
{
    // The flows a screen, block or other holder contains: its children (and their children) that have flow nodes, each
    // with the lifecycle event that runs it (LoadConfig on OnReady), in the order OrderForAgent gives.
    static List<(IObjectSignature Flow, string? Event)> FlowsUnder(IObjectSignature owner)
    {
        var found = new List<IObjectSignature>();
        foreach (var child in ElementPaths.Children(owner))
        {
            if (FlowLayout.Nodes(child).Any(n => !FlowLayout.IsComment(n))) found.Add(child);
            else
                found.AddRange(
                    ElementPaths.Children(child).Where(c => FlowLayout.Nodes(c).Any(n => !FlowLayout.IsComment(n))));
        }
        return OrderForAgent(owner, found);
    }

    // Which of a screen's flows an agent should see first, when the message may be cut after the first few names: what
    // the screen does when it opens (the handlers of its lifecycle events, in the order they run, whatever their names;
    // Preparation in Traditional Web), then what it fetches (data actions), then the rest. Names order each group, so
    // the message is the same every run.
    static readonly string[] Lifecycle =
        ["OnInitialize", "OnReady", "OnRender", "OnParametersChanged", "OnAfterFetch", "OnDestroy", "Preparation"];

    static List<(IObjectSignature Flow, string? Event)> OrderForAgent(
        IObjectSignature owner, List<IObjectSignature> flows)
    {
        var bound =
            Lifecycle.Select((key, i) => (key, i, handler: Describe.Handler(owner, key)))
                .Where(b => b.handler is not null).ToList();
        (int Rank, string? Event) Of(IObjectSignature f)
        {
            foreach (var b in bound) if (ReferenceEquals(b.handler, f)) return (b.i, b.key);
            if (Array.IndexOf(Lifecycle, Model.NameOf(f)) is var i and >= 0) return (i, null);
            return (
                ElementPaths.Kind(f).Contains("DataAction", StringComparison.Ordinal) ? Lifecycle.Length
                    : Lifecycle.Length + 1,
                null);
        }
        return flows.Select(f => (f, of: Of(f))).OrderBy(x => x.of.Rank)
            .ThenBy(x => Model.NameOf(x.f) ?? "", StringComparer.Ordinal)
            .Select(x => (x.f, x.of.Event)).ToList();
    }

    public static object Read(IESpace m, string path, string? file = null)
    {
        var owner = ElementPaths.Resolve(m, path);
        var nodes = FlowLayout.Nodes(owner).Where(n => !FlowLayout.IsComment(n)).ToList();
        var module = file is null ? Model.NameOf(m) ?? "<module>" : Quote(file);
        if (nodes.Count == 0)
        {
            // A screen or block holds flows (its actions, data actions, events) but has none of its own: the answer
            // lists them, the lifecycle handler first (an agent may keep only the start), and names the next command.
            var held = FlowsUnder(owner);
            if (held.Count == 0)
            {
                var kind = Describe.Shown(owner);
                throw new ModelError(
                    $"'{path}' is {("AEIOU".Contains(kind[0]) ? "an" : "a")} {kind}, not a flow; oml describe {module} {Quote(path)} shows it.");
            }
            return new
            {
                element = CheckRules.PathOf(owner),
                kind = Describe.Shown(owner),
                nodes = Array.Empty<object>(),
                edges = Array.Empty<object>(),
                flows = held.Select(h => new { path = CheckRules.PathOf(h.Flow), @event = h.Event }),
                next = $"oml flow {module} {Quote(CheckRules.PathOf(held[0].Flow))}",
            };
        }
        var ids = nodes.ToDictionary(n => n, n => ElementPaths.Segment((IObjectSignature)n, owner));
        // The model's child order changes from one load to the next: sort nodes by position, then id, and list edges
        // in that node order (each node's edges in FlowLayout.Edges' fixed order), so the output is the same every run.
        nodes = nodes.OrderBy(n => n.VerticalPosition).ThenBy(n => n.HorizontalPosition)
            .ThenBy(n => ids[n], StringComparer.Ordinal).ToList();
        return new
        {
            element = CheckRules.PathOf(owner),
            kind = Describe.Shown(owner),
            nodes = nodes.Select(n => new
            {
                id = ids[n],
                name = Model.NameOf(n),
                kind = ElementPaths.Kind(n),
                x = n.HorizontalPosition,
                y = n.VerticalPosition,
                detail = Detail(n),
            }),
            edges = nodes.SelectMany(n => FlowLayout.Edges(n).Where(e => ids.ContainsKey(e.target))
                .Select(e => new { from = ids[n], to = ids[e.target], kind = e.kind })).Distinct(),
        };
    }

    static string Quote(string s) => s.Contains(' ') ? "\"" + s + "\"" : s;

    // One short line that says what the node does, for the diagram's tooltip and the changed-node check.
    static string? Detail(object node)
    {
        try
        {
            static string Expr(object? o, string key) =>
                Reflect.Get(o!, key) is IExpression e ? (e.Text ?? "").Trim() : "";
            var kind = node.GetType().Name;
            if (node is IIfNode) return "if " + Expr(node, "Condition");
            if (kind.Contains("ForEach")) return "for each " + Expr(node, "RecordList");
            if (kind.Contains("Switch"))
                return "switch, " + (Reflect.Get(node, "Conditions") as IEnumerable)?.Cast<object>().Count() + " cases";
            if (Reflect.Get(node, "Assignments") is IEnumerable assignments)
            {
                var list =
                    assignments.Cast<object>().Select(a => Expr(a, "Variable") + " = " + Expr(a, "Value")).ToList();
                return list.Count == 0 ? "assign" : string.Join("; ", list);
            }
            if (Reflect.Get(node, "Action") is { } action) return "call " + Model.NameOf(action);
            if (kind.Contains("SQL")) return "sql";
            if (kind.Contains("RaiseException")) return "raise " + Model.NameOf(Reflect.Get(node, "Exception")!);
            if (Reflect.Get(node, "Destination") is { } to) return "go to " + Model.NameOf(to);
            if (Reflect.Get(node, "DataSource") is { } source) return "refresh " + Model.NameOf(source);
            if (Reflect.Property(node, "AsDatabaseAggregate") is not null) return "aggregate";
            // A JavaScript node: the client actions it names through $actions (JavaScriptSyntax.Actions: what the
            // platform checks and what runs), every one (an agent cannot see them otherwise).
            if (kind.Contains("Javascript", StringComparison.OrdinalIgnoreCase)
                && Reflect.Property(node, "JavaScript") is not null
                && JavaScriptSyntax.Actions(
                    Describe.Text(Reflect.Get(node, "JavaScript")) ?? "") is { Count: > 0 } actions)
                return "javascript: uses " + string.Join(", ", actions.Select(a => "$actions." + a));
            return null;
        }
        catch (Exception e) when (e is System.Reflection.TargetInvocationException or NullReferenceException
            or InvalidCastException or InvalidOperationException)
        { return null; }
    }
}
