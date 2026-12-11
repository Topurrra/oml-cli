using System.Text.Json.Nodes;
using OmlCli.Core.Authoring;
using OmlCli.Core.Checks;
using OmlCli.Core.Models;
using OutSystems.Model;
using OutSystems.Model.Data;
using OutSystems.Model.Logic;
using OutSystems.Model.Logic.Nodes;
using OutSystems.Model.Processes;
using OutSystems.Model.Types;

namespace OmlCli.Core.Inspection;

static partial class MapBuild
{
    internal static JsonObject Module(IESpace m, string app)
    {
        var name = Name(m);
        var restMethods = new Dictionary<object, (string api, string method)>(ReferenceEqualityComparer.Instance);
        var consumed = RestConsumed(m, restMethods);
        var exposed = RestExposed(m);

        var flows = new JsonArray();
        var actionUses = ActionUsesOf(m);
        var placed = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var called = new HashSet<object>(ReferenceEqualityComparer.Instance);
        foreach (var (owner, kind) in Flows(m))
            if (Flow(m, owner, kind, restMethods, actionUses.InFlow, placed, called) is { } f) flows.Add(f);
        // A call node no flow recorded (its flow is not one Flows() lists, or the node could not be read): its call is
        // kept with its holder, as a use outside the flows.
        foreach (var (node, action) in actionUses.CallNodes)
            if (!called.Contains(node)) actionUses.Outside.Add((node, "reference", action));
        // A node with a use that sits in no flow the map reads (a screen's own aggregate): the use is kept with its
        // screen.
        foreach (var (node, list) in actionUses.InFlow)
            if (!placed.Contains(node))
                foreach (var (action, type) in list) actionUses.Outside.Add(
                    (node, type == "function" ? "expression" : type, action));

        var processes = ProcessFacts(m);
        // actionModule: the module that owns the action the timer runs (this one, or a reference), so uses matches it
        // by both.
        var timers = new JsonArray(m.Timers.Cast<object>().Select(t => (JsonNode)TimerFact(t)).ToArray());

        return new JsonObject
        {
            ["name"] = name,
            ["application"] = app,
            ["entities"] = Sorted(new JsonArray(m.Entities.Select(e => (JsonNode)new JsonObject
            {
                ["name"] = e.Name,
                ["public"] = e.Public,
                ["static"] = Reflect.Get(e, "EntityKind")?.ToString() == "Static",
                ["attributes"] = Attributes(m, e.Attributes.Cast<IAttribute>(), e.IdentifierAttribute),
            }).ToArray()), "name"),
            ["structures"] = Sorted(new JsonArray(m.Structures.Select(s => (JsonNode)new JsonObject
            {
                ["name"] = s.Name,
                ["public"] = Reflect.Get(s, "Public") is true,
                ["attributes"] = Attributes(m, s.Attributes.Cast<IAttribute>(), null),
            }).ToArray()), "name"),
            ["restConsumed"] = Sorted(consumed, "name"),
            ["restExposed"] = Sorted(exposed, "name"),
            ["processes"] = Sorted(processes, "name"),
            ["timers"] = Sorted(timers, "name"),
            ["flows"] = Sorted(flows, "path"),
            // The module's own actions: a query tells an action this copy of the module lacks (an older copy) from one
            // nothing uses, since an action with nothing in its flow has no flow here.
            ["actions"] =
                Sorted(
                    new JsonArray(
                        new[]
                        {
                            ("ServerActions", "ServerAction"),
                            ("ClientActions", "ClientAction"),
                            ("ServiceActions", "ServiceAction")
                        }
                .SelectMany(
                    x =>
                        Items(m, x.Item1)
                            .Select(a => (JsonNode)new JsonObject { ["name"] = Name(a), ["kind"] = x.Item2 }))
                            .ToArray()), "name"),
            ["otherUses"] = OtherUses(actionUses.Outside),
            ["usesUnread"] = new JsonArray(actionUses.Unread.Select(a => (JsonNode)JsonValue.Create(a)!).ToArray()),
        };
    }

    // Fills restMethods with every consumed method, so a flow's call node can be told from an action call.
    static JsonArray RestConsumed(IESpace m, Dictionary<object, (string api, string method)> restMethods)
    {
        var consumed = new JsonArray();
        foreach (var integration in RestModel.Integrations(m, false))
        {
            var methods = new JsonArray();
            foreach (var a in RestModel.Actions(integration))
            {
                restMethods[a] = (Name(integration), Name(a));
                methods.Add(new JsonObject
                {
                    ["name"] = Name(a),
                    ["verb"] = Reflect.Get(a, "HTTPMethod")?.ToString(),
                    ["url"] = Reflect.Get(a, "URLPath") as string,
                    ["inputs"] =
                        Params(
                            m,
                            Reflect.Get(a, "InputParameters"),
                            "InputPlacement",
                            Reflect.Get(a, "URLPath") as string),
                    ["outputs"] = Params(m, Reflect.Get(a, "OutputParameters"), "OutputPlacement", null),
                    ["sampleRequest"] = Clip(Reflect.Get(a, "SampleRequest") as string),
                    ["sampleResponse"] = Clip(Reflect.Get(a, "SampleResponse") as string),
                });
            }
            // The structures the API brought with it (CrmApiCustomerDto): what its requests and responses hold.
            var dtos =
                new JsonArray(
                    ((Reflect.Get(integration, "Structures") as System.Collections.IEnumerable)?.Cast<object>() ?? [])
                        .OfType<IStructureSignature>()
                .Select(
                    d => (JsonNode)new JsonObject
                    {
                        ["name"] = Name(d),
                        ["attributes"] =
                            Attributes(
                                m,
                                (Reflect.Get(d, "Attributes") as System.Collections.IEnumerable)?.Cast<object>()
                                    .OfType<IAttribute>() ?? [],
                                null)
                    }).ToArray());
            // The model gives an API's methods and structures in no fixed order: by name, as every fact list (see
            // Sorted).
            consumed.Add(
                new JsonObject
                {
                    ["name"] = Name(integration),
                    ["baseUrl"] = Reflect.Get(integration, "BaseURL") as string,
                    ["methods"] = Sorted(methods, "name"),
                    ["structures"] = Sorted(dtos, "name")
                });
        }
        return consumed;
    }

    static JsonArray RestExposed(IESpace m) => new(RestModel.Integrations(m, true).Select(i => (JsonNode)new JsonObject
    {
        ["name"] = Name(i),
        ["methods"] = Sorted(new JsonArray(RestModel.Actions(i).Select(a => (JsonNode)new JsonObject
        {
            ["name"] = Name(a),
            ["verb"] = Reflect.Get(a, "HTTPMethod")?.ToString(),
            ["url"] = Reflect.Get(a, "URLPath") as string,
        }).ToArray()), "name"),
    }).ToArray());

    static JsonArray ProcessFacts(IESpace m)
    {
        var processes = new JsonArray();
        foreach (IProcess p in m.Processes)
        {
            var trigger = p.LaunchOn;
            processes.Add(new JsonObject
            {
                ["name"] = Name(p),
                ["launchOn"] = trigger?.Entity is { } e && trigger.Action != EntityActionKind.None ? new JsonObject
                {
                    ["entity"] = Name(e),
                    ["event"] = trigger.Action.ToString()
                } : null,
                ["launchAction"] = Name(Reflect.Get(p, "LaunchProcessAction")),
                ["activities"] = Sorted(new JsonArray(p.Nodes.Select(n => (JsonNode)new JsonObject
                {
                    ["name"] = Name(n),
                    ["kind"] = ElementPaths.Kind(n),
                    ["startsOn"] =
                        Reflect.Get(n, "StartOn") is ITrigger t && t.Entity is { } te ? Name(te) + " " + t.Action
                        : null,
                    ["process"] = n is OutSystems.Model.Processes.Nodes.IExecuteProcessNode x ? Name(x.Process) : null,
                }).ToArray()), "name"),
            });
        }
        return processes;
    }

    // The model lists elements in its load order, which differs between a package and the same module as a file: each
    // fact list is written in a fixed order (by name or path, ordinal), so the same module gives the same facts every
    // build.
    static JsonArray Sorted(JsonArray list, string key) => new(list
        .Select(
            n =>
                (
                    n,
                    key: (n as JsonObject)?[key] is JsonValue v && v.TryGetValue<string>(out var k) ? k : "",
                    text: n?.ToJsonString() ?? ""))
        .OrderBy(x => x.key, StringComparer.Ordinal).ThenBy(x => x.text, StringComparer.Ordinal)
        .Select(x => x.n?.DeepClone()).ToArray());

    static string? Clip(string? s) => s is null || s.Length == 0 ? null : s; // whole: a cut sample is broken JSON for oml mock

    static JsonArray Attributes(IESpace m, IEnumerable<IAttribute> attributes, object? id) => new(attributes.Select(a =>
    {
        var o = new JsonObject { ["name"] = a.Name, ["type"] = Model.Describe(m, a.DataType) };
        if (a.Length is { } length) o["length"] = length;
        if (a.IsMandatory) o["mandatory"] = true;
        if (ReferenceEquals(a, id)) o["identifier"] = true;
        // The name a REST structure uses on the wire ("Name in JSON"), when the build exposes it.
        foreach (var p in a.GetType().GetProperties()
            .Where(
                p => p.PropertyType == typeof(string) && p.Name.Contains("Json", StringComparison.OrdinalIgnoreCase)))
            if (p.GetValue(a) is string wire && wire.Length > 0 && wire != a.Name) { o["json"] = wire; break; }
        return (JsonNode)o;
    }).ToArray());

    // in: path, query, body or header. A consumed method keeps path and query inputs in its URL
    // (/credits?CustomerId={CustomerId}).
    static JsonArray Params(IESpace m, object? list, string placement, string? url) =>
        new((list as System.Collections.IEnumerable)?.Cast<object>().Select(p =>
    {
        var o = new JsonObject
        {
            ["name"] = Name(p),
            ["type"] = Model.Describe(m, Reflect.Get(p, "DataType") as ITypeSignature)
        };
        if (Reflect.Get(p, placement)?.ToString()?.Replace("Placement", "").ToLowerInvariant() is { } where)
        {
            var wireName = Reflect.Get(p, "OriginalName") as string is { Length: > 0 } w ? w : Name(p);
            o["in"] =
                where != "url" ? where : url is not null
                && url.IndexOf("{" + wireName + "}", StringComparison.Ordinal) is var at and >= 0
                && (url.IndexOf('?') < 0 || at < url.IndexOf('?')) ? "path" : "query";
        }
        if (Reflect.Get(p, "OriginalName") is string wire && wire.Length > 0 && wire != Name(p)) o["wire"] = wire;
        if (Reflect.Get(p, "IsMandatory") is true) o["mandatory"] = true;
        return (JsonNode)o;
    }).ToArray() ?? []);

    // Every flow of the module: actions, screen actions and preparations, process activities (automatic activities, and
    // the callbacks of processes and human activities). A flow is an owner with a Start node among its children.
    static IEnumerable<(IObjectSignature owner, string kind)> Flows(IESpace m)
    {
        var seen = new HashSet<IObjectSignature>();
        var pending = new Stack<IObjectSignature>(((IObjectSignature)m).Children);
        while (pending.TryPop(out var o))
        {
            if (o is IReference || !seen.Add(o)) continue;
            if (ElementPaths.Children(o).Any(c => c is IStartNode))
                yield return (o, Architecture.ElementKind(o) is var k && k != "Other" ? k : ElementPaths.Kind(o));
            foreach (var c in o.Children) pending.Push(c);
        }
    }

    // A Reactive screen action has no outputs, and the model throws NotImplementedException when asked for them.
    static object? Parameters(object owner, string property)
    {
        try { return Reflect.Get(owner, property); }
        catch (Exception e) when ((e as System.Reflection.TargetInvocationException)?.InnerException
            is NotImplementedException || e is NotImplementedException)
        { return null; }
    }

    static string Text(object? expression) => expression is IExpression e ? (e.Text ?? "").Trim() : "";

    static IEnumerable<object> Items(object? owner, string property) =>
        owner is null ? [] : (Reflect.Get(owner, property) as System.Collections.IEnumerable)?.Cast<object>() ?? [];

    // The client action a JavaScript node names as $actions.Name: the screen's or block's own action, else the module's
    // client action, else a referenced one. Null when none has that name.
    static object? JavaScriptTarget(IESpace m, IObjectSignature owner, string name)
    {
        bool Named(object a) => string.Equals(Name(a), name, StringComparison.Ordinal);
        if (owner.Parent is { } holder and not IESpace
            && Items(holder, "ScreenActions").FirstOrDefault(Named) is { } own) return own;
        return Items(m, "ClientActions").FirstOrDefault(Named)
            ?? m.References.SelectMany(r => Items(r, "ClientActions")).FirstOrDefault(Named);
    }

    // A call's target, and the target's path when it is an action inside a screen or block of this module (a screen
    // action): names like Refresh repeat across screens, so the map queries match such a call by its path, never by
    // name.
    static JsonObject Target(JsonObject call, object action)
    {
        call["target"] = Name(action);
        call["module"] = Owner(action);
        if (action is IObjectSignature sig)
        {
            for (var o = sig.Parent; o is not null and not IESpace; o = o.Parent) if (o is IReference) return call;
            if (CheckRules.PathOf(sig) is var path && path.Contains('/')) call["path"] = path;
        }
        return call;
    }

    // The calls a node makes that are not its own Action: functions and references in its expressions, and the $actions
    // of a JavaScript node.
    static void AddNodeUses(
        IESpace m,
        IObjectSignature owner,
        object node,
        Dictionary<object, List<(object action, string type)>> nodeUses,
        HashSet<object> placed,
        List<JsonObject> uses)
    {
        try
        {
            var scripted = new List<object>();
            try
            {
                if (Reflect.Property(node, "JavaScript") is not null
                    && ElementPaths.Kind(node).Contains("JavaScript", StringComparison.OrdinalIgnoreCase))
                    foreach (var name in JavaScriptSyntax.Actions(Describe.Text(Reflect.Get(node, "JavaScript")) ?? ""))
                        if (JavaScriptTarget(m, owner, name) is { } target) scripted.Add(target);
            }
            catch (Exception e) when (CannotRead(e)) { scripted.Clear(); }
            if (nodeUses.TryGetValue(node, out var used))
            {
                // A JavaScript node's $actions name is also a referer of the action: it is written once, as
                // "javascript".
                foreach (var (action, type) in used)
                    if (type != "reference" || !scripted.Any(t => ReferenceEquals(t, action)))
                        uses.Add(Target(new JsonObject { ["node"] = Name(node), ["type"] = type }, action));
                placed.Add(node);
            }
            foreach (var target in scripted)
                uses.Add(Target(new JsonObject { ["node"] = Name(node), ["type"] = "javascript" }, target));
        }
        catch (Exception e) when (e is System.Reflection.TargetInvocationException or NullReferenceException
            or InvalidCastException or InvalidOperationException
            or NotImplementedException)
        { } // unreadable node uses: skip node
    }

    static void AddCall(
        IESpace m,
        IObjectSignature node,
        object action,
        Dictionary<object, (string api, string method)> rest,
        JsonArray calls,
        HashSet<object> called)
    {
        var call = new JsonObject { ["node"] = Name(node), ["target"] = Name(action), ["module"] = Owner(action) };
        if (rest.TryGetValue(action, out var r))
        {
            call["type"] = "rest";
            call["api"] = r.api;
            call["target"] = r.method;
            call["module"] = Name(m);
        }
        else if (action is IObjectSignature { Parent: IEntitySignature entity })
        {
            call["type"] = "entity"; call["entity"] = Name(entity);
            var actionName = Name(action);
            call["op"] =
                actionName.StartsWith("CreateOrUpdate", StringComparison.Ordinal) ? "createOrUpdate"
                : actionName.StartsWith("Create", StringComparison.Ordinal) ? "create"
                : actionName.StartsWith("Update", StringComparison.Ordinal) ? "update"
                    : actionName.StartsWith("Delete", StringComparison.Ordinal) ? "delete" : "get";
        }
        else if (action is IObjectSignature { Parent: IProcessSignature process })
        {
            call["type"] = "launch";
            call["process"] = Name(process);
        }
        else call["type"] = "action";
        // The call is kept before its path and arguments are read: ActionUsesOf leaves a call node's own Action
        // to this record, so a path or an argument that cannot be read must never drop the call (the action
        // would look unused).
        calls.Add(call);
        called.Add(node);
        if (call["type"]?.GetValue<string>() == "action")
        {
            try { Target(call, action); }
            catch (Exception e) when (CannotRead(e) || e is ArgumentException) { } // call kept without target path when unreadable
        }
        var args = new JsonObject();
        try
        {
            // In the called action's parameter order: the model gives a node's arguments in no fixed order.
            foreach (var arg in ElementPaths.Ordered(
                (Reflect.Get(node, "Arguments") as System.Collections.IEnumerable)?.OfType<IObjectSignature>() ?? [],
                node))
            {
                string parameter;
                try { parameter = Name(Reflect.Get(arg, "Parameter")); }
                catch (Exception e) when (e is System.Reflection.TargetInvocationException or NullReferenceException)
                {
                    continue;
                } // a broken reference
                var value = Text(Reflect.Get(arg, "Value"));
                if (parameter.Length > 0 && value.Length > 0) args[parameter] = value;
            }
        }
        catch (Exception e) when (CannotRead(e)) { } // call kept without arguments when unreadable
        if (args.Count > 0) call["args"] = args;
    }

    static JsonObject? Flow(
        IESpace m,
        IObjectSignature owner,
        string kind,
        Dictionary<object, (string api, string method)> rest,
        Dictionary<object, List<(object action, string type)>> nodeUses,
        HashSet<object> placed,
        HashSet<object> called)
    {
        var calls = new JsonArray();
        var reads = new JsonArray();
        var assigns = new JsonArray();
        // Calls that are not call nodes: actions used as functions in the node's expressions ("function") or named by
        // it otherwise ("reference"), and client actions a JavaScript node calls through $actions ("javascript"). After
        // the node calls, in node and name order. placed: the nodes whose uses are written here.
        var uses = new List<JsonObject>();
        foreach (var node in ElementPaths.Children(owner).Where(c => c is IFlowNodeSignature))
        {
            AddNodeUses(m, owner, node, nodeUses, placed, uses);
            try
            {
                if (node is IAssignNode assign)
                {
                    foreach (var a in assign.Assignments)
                        assigns.Add(new JsonObject { ["to"] = Text(a.Variable), ["value"] = Text(a.Value) });
                    continue;
                }
                if (Reflect.Property(node, "AsDatabaseAggregate") is not null
                    && Reflect.Get(node, "AsDatabaseAggregate") is { } db)
                {
                    // Sources: an unordered collection in the model, so by name.
                    var sources =
                        (Reflect.Get(db, "Sources") as System.Collections.IEnumerable)?.Cast<object>()
                            .Select(s => Name(Reflect.Get(s, "Source"))).Where(s => s.Length > 0).Distinct()
                            .Order(StringComparer.Ordinal).ToArray() ?? [];
                    reads.Add(
                        new JsonObject
                        {
                            ["node"] = Name(node),
                            ["entities"] = new JsonArray(sources.Select(s => (JsonNode)JsonValue.Create(s)!).ToArray())
                        });
                    continue;
                }
                if (node is IExecuteServerActionNode or IExecuteClientActionNode
                    && Reflect.Get(node, "Action") is { } action)
                {
                    AddCall(m, node, action, rest, calls, called);
                }
            }
            catch (Exception e) when (e is System.Reflection.TargetInvocationException or NullReferenceException
                or InvalidCastException or InvalidOperationException
                or NotImplementedException)
            { } // unreadable flow node: skip node
        }
        foreach (var use in uses.OrderBy(u => u["node"]!.GetValue<string>(), StringComparer.Ordinal)
            .ThenBy(u => u["type"]!.GetValue<string>(), StringComparer.Ordinal)
                     .ThenBy(u => u["module"]!.GetValue<string>(), StringComparer.Ordinal)
                         .ThenBy(u => u["target"]!.GetValue<string>(), StringComparer.Ordinal))
            calls.Add(use);
        if (calls.Count == 0 && reads.Count == 0 && assigns.Count == 0) return null;
        // Its parameters, so a wrapper action (an API call behind a server action in another module) passes the lineage
        // on.
        static JsonArray Names(object? list) =>
            new(
                ((list as System.Collections.IEnumerable)?.Cast<object>() ?? []).Select(p => Name(p))
                    .Where(n => n.Length > 0).Select(n => (JsonNode)JsonValue.Create(n)!).ToArray());
        return new JsonObject
        {
            ["path"] = CheckRules.PathOf(owner),
            ["kind"] = kind,
            ["public"] = Reflect.Get(owner, "Public") is true ? true : null,
            ["inputs"] = Names(Parameters(owner, "InputParameters")),
            ["outputs"] = Names(Parameters(owner, "OutputParameters")),
            ["calls"] = calls,
            ["reads"] = reads,
            ["assigns"] = assigns,
        };
    }
}
