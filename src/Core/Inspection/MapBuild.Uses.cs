using System.Text.Json.Nodes;
using OmlCli.Core.Checks;
using OutSystems.Model;
using OutSystems.Model.Logic;
using OutSystems.Model.Logic.Nodes;

namespace OmlCli.Core.Inspection;

// Uses of an action outside the flows, and who holds them (see MapBuild).
static partial class MapBuild
{
    // Every use of an action that is not a call node's own Action. InFlow: the flow node that holds it, with "function"
    // (in an expression: an If's condition, an assignment, a call's argument, an aggregate's filter) or "reference"
    // (the node names it otherwise). Outside: a referer in no flow node, with "expression" (an Expression widget,
    // Visible, a style class, a block's argument, a site property's default) or "reference" (a property that names it,
    // such as a system event). Unread: the actions whose referers the model could not give (Module.Action): their uses
    // are unknown. A timer that runs the action is left out (the facts' timers hold it), and so is a referer inside a
    // reference or the action itself. A referer under a timer whose Action is not this action, or cannot be read, stays
    // a use outside the flows ("reference"): the timer facts may not name it.
    sealed class ActionUses
    {
        public readonly Dictionary<object, List<(object action, string type)>> InFlow =
            new(ReferenceEqualityComparer.Instance);
        public readonly List<(object referer, string type, object action)> Outside = [];
        public readonly SortedSet<string> Unread = new(StringComparer.Ordinal);
        // The call nodes whose own Action was left to Flow(): one Flow() did not record (a flow Flows() does not list,
        // a node that could not be read) is kept as a use outside the flows, so the action never looks unused.
        public readonly List<(object node, object action)> CallNodes = [];
    }

    static ActionUses ActionUsesOf(IESpace m)
    {
        var uses = new ActionUses();
        var timers = new HashSet<object>(m.Timers.Cast<object>(), ReferenceEqualityComparer.Instance);
        static IEnumerable<object> Actions(object holder) =>
            Items(holder, "ServerActions").Concat(Items(holder, "ClientActions"))
                .Concat(Items(holder, "ServiceActions"));
        foreach (var action in Actions(m).Concat(m.References.SelectMany(r => Actions(r))))
        {
            if (Referers(action) is not { } referers) { uses.Unread.Add(Owner(action) + "." + Name(action)); continue; }
            foreach (var referer in referers)
            {
                if (referer is IObjectSignature { WasDeleted: true }) continue;
                // The whole way up: a use inside the action itself (its own recursion) does not keep it from a delete.
                var (inExpression, skip, underTimer) = (false, false, false);
                IFlowNodeSignature? node = null;
                for (var (o, depth) = (referer, 0); o is not null && o is not IESpace && depth < 64; o =
                    Parent(o), depth++)
                {
                    if (o is IReference || ReferenceEquals(o, action)) { skip = true; break; }
                    if (timers.Contains(o))
                    {
                        if (TimerAction(o) is { } run && (ReferenceEquals(run, action) || run.Equals(action)))
                            skip = true;
                        else underTimer = true;
                        break;
                    }
                    if (node is null && o is IExpression) inExpression = true;
                    if (node is null && o is IFlowNodeSignature n) node = n;
                }
                if (skip) continue;
                if (underTimer) { uses.Outside.Add((referer, "reference", action)); continue; }
                if (node is null)
                {
                    uses.Outside.Add((referer, inExpression ? "expression" : "reference", action));
                    continue;
                }
                // The call node's own Action is the call the flow records.
                if (!inExpression && node is IExecuteServerActionNode or IExecuteClientActionNode)
                {
                    if (!uses.CallNodes.Any(x => ReferenceEquals(x.node, node) && ReferenceEquals(x.action, action)))
                        uses.CallNodes.Add((node, action));
                    continue;
                }
                var type = inExpression ? "function" : "reference";
                if (!uses.InFlow.TryGetValue(node, out var list)) uses.InFlow[node] = list = [];
                if (!list.Any(x => ReferenceEquals(x.action, action) && x.type == type)) list.Add((action, type));
            }
        }
        return uses;
    }

    static bool CannotRead(Exception e) =>
        e is System.Reflection.TargetInvocationException or NullReferenceException or InvalidCastException
        or InvalidOperationException or NotImplementedException or NotSupportedException;

    // Who refers to an action; null when the model cannot say (no Referers on this build, or reading it failed).
    static List<object>? Referers(object action)
    {
        try
        {
            return Reflect.Property(action, "Referers") is not null
                && Reflect.Get(action, "Referers") is System.Collections.IEnumerable rs ? rs.Cast<object>().ToList()
                : null;
        }
        catch (Exception e) when (CannotRead(e)) { return null; }
    }

    static object? Parent(object o)
    {
        try { return Reflect.Property(o, "Parent") is null ? null : Reflect.Get(o, "Parent"); }
        catch (Exception e) when (CannotRead(e)) { return null; }
    }

    // The uses outside the flows, one entry per holder: the screen or block that holds them, else the module element
    // above them (a UI flow, a site property, a theme), else "(module)". node is the part inside the holder (a widget's
    // path) or the property that names the action (OnBeginWebRequest).
    static JsonArray OtherUses(List<(object referer, string type, object action)> outside)
    {
        var holders = new Dictionary<string, (string kind, List<JsonObject> calls)>(StringComparer.Ordinal);
        foreach (var (referer, type, action) in outside)
        {
            var (path, kind, node) = ("(module)", "Module", "");
            try { (path, kind, node) = Holder(referer, action); }
            catch (Exception e) when (CannotRead(e)) { } // unreadable holder: keep default (module)
            JsonObject call;
            try { call = Target(new JsonObject { ["node"] = node, ["type"] = type }, action); }
            catch (Exception e) when (CannotRead(e))
            {
                call = new JsonObject
                {
                    ["node"] = node,
                    ["type"] = type,
                    ["target"] = Name(action),
                    ["module"] = Owner(action)
                };
            }
            if (!holders.TryGetValue(path, out var h)) holders[path] = h = (kind, []);
            if (!h.calls.Any(c => c.ToJsonString() == call.ToJsonString())) h.calls.Add(call);
        }
        return Sorted(new JsonArray(holders.Select(x => (JsonNode)new JsonObject
        {
            ["path"] = x.Key,
            ["kind"] = x.Value.kind,
            ["calls"] =
                new JsonArray(
                    x.Value.calls.OrderBy(c => c.ToJsonString(), StringComparer.Ordinal).Select(c => (JsonNode)c)
                        .ToArray()),
        }).ToArray()), "path");
    }

    static (string path, string kind, string node) Holder(object referer, object action)
    {
        IObjectSignature? nearest = null, top = null;
        for (var (o, depth) = (referer, 0); o is not null && o is not IESpace && depth < 64; o = Parent(o), depth++)
        {
            if (o is not IObjectSignature sig) continue;
            nearest ??= sig;
            if (Architecture.ElementKind(sig) is ("Screen" or "Block") and var kind)
                return (CheckRules.PathOf(sig), kind, Inside(sig, nearest, referer, action));
            top = sig;
        }
        if (top is not null)
            return (
                CheckRules.PathOf(top),
                Architecture.ElementKind(top) is var k && k != "Other" ? k : ElementPaths.Kind(top),
                Inside(top, nearest!, referer, action));
        return ("(module)", "Module", NamingProperty(referer, action) ?? "");
    }

    static string Inside(IObjectSignature holder, IObjectSignature nearest, object referer, object action)
    {
        if (ReferenceEquals(holder, nearest)) return NamingProperty(referer, action) ?? "";
        var (h, n) = (CheckRules.PathOf(holder), CheckRules.PathOf(nearest));
        return n.StartsWith(h + "/", StringComparison.Ordinal) ? n[(h.Length + 1)..] : n;
    }

    // The referer's property that holds the action (OnBeginWebRequest, Handler), when one does.
    static string? NamingProperty(object referer, object action)
    {
        foreach (var p in referer.GetType()
            .GetProperties(System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance))
        {
            if (p.GetIndexParameters().Length > 0 || p.PropertyType == typeof(object)
                || !p.PropertyType.IsInstanceOfType(action)) continue;
            try { if (ReferenceEquals(p.GetValue(referer), action)) return p.Name; }
            catch (Exception e) when (CannotRead(e)) { } // unreadable property on referer: try the next
        }
        return null;
    }
}
