using System.Reflection;
using ServiceStudioBridge.Layout;

namespace ServiceStudioBridge;

/// <summary>
/// layoutFlows: reads an open module's logic flows into the plain flowchart model (Layout/Flow.cs),
/// runs the layout (Layout/FlowLayout.cs), and writes the positions and note texts that changed
/// back to the module as one undoable command. Only the public Model API (OutSystems.Model.V1) and
/// Service Studio's public Command are used, all looked up by name.
/// </summary>
internal static partial class Studio
{
    /// <summary>The Model API members layoutFlows reads and writes, resolved once.</summary>
    private sealed class FlowMembers
    {
        public required Type ESpace;
        public required IReadOnlyList<FlowSource> Sources; // each flow-bearing type, with its descendants call and its Nodes
        public required IReadOnlyList<string> Missing;     // the flow kinds this Model API lacks (they can't be read)
        public required IReadOnlyList<SkippedSource> Skipped; // the flow kinds layout doesn't read (processes)
        public required PropertyInfo X, Y, Text, Parent;
        public required (Type Type, NodeKind Kind)[] Kinds;
        public required PropertyInfo True, False, Cycle, Next, Conditions, Otherwise;
        public required PropertyInfo NodeConnectors, NoteConnectors, ConnectorTarget;
        public required MethodInfo Execute;                // Command.Execute(PresenterContext, string, Action)
    }

    private static FlowMembers? flowMembers;

    /// <summary>A model type whose objects hold a flow (Nodes), and IObjectSignature.GetAllDescendantsOfType of
    /// it.</summary>
    private sealed record FlowSource(string What, Type Type, MethodInfo Descendants, PropertyInfo Nodes);

    /// <summary>A model type whose flows layout doesn't read (their nodes are not logic nodes): the module's flows of
    /// it are named under NotRead.</summary>
    private sealed record SkippedSource(string What, MethodInfo Descendants);

    /// <summary>
    /// The model types that hold logic flows, by name: IAction (server, client and service actions, Reactive and Mobile
    /// screen and block actions), and the ones that are not IAction: the Traditional Web screen and block actions
    /// (UI.Web.IScreenAction) and preparations (UI.Web.IPreparation), Reactive and Mobile data actions
    /// (UI.Mobile.IDataAction), a UI flow's or theme's exception handler flow (UI.IOnExceptionAction: OnException), the
    /// module's system events (Logic.ISystemEvent: OnApplicationReady and others) and process callbacks
    /// (Logic.ICallback: OnProcessStart and others). IAction is required; a Model API without one of the others gives
    /// the kinds it can't read under Missing, so an answer says so rather than leaving those flows out in silence.
    /// Skipped: processes, whose flows hold process activities, not logic nodes; layout doesn't read them, and an
    /// answer names the module's processes under NotRead. </summary>
    private static (List<FlowSource> Sources, List<string> Missing, List<SkippedSource> Skipped) FlowSources(
        Type signature, Func<string, Type?> modelType)
    {
        var descendants =
            signature.GetMethod("GetAllDescendantsOfType")
            ?? throw new BridgeException("IObjectSignature.GetAllDescendantsOfType is missing");
        var sources = new List<FlowSource>();
        var missing = new List<string>();
        var skipped = new List<SkippedSource>();
        if (modelType("OutSystems.Model.Processes.IProcess") is { } process)
        {
            skipped.Add(
                new SkippedSource(
                    "process flows (Processes: their activities are not logic nodes, so layout doesn't read or move them)",
                    descendants.MakeGenericMethod(process)));
        }

        foreach (var (name, what, required) in new[]
        {
            ("OutSystems.Model.Logic.IAction", "actions", true),
            ("OutSystems.Model.UI.Web.IScreenAction", "Traditional Web screen and block actions", false),
            ("OutSystems.Model.UI.Web.IPreparation", "Traditional Web screen and block preparations", false),
            ("OutSystems.Model.UI.Mobile.IDataAction", "Reactive and Mobile data actions", false),
            (
                "OutSystems.Model.UI.IOnExceptionAction",
                "exception handler flows (OnException of a UI flow or theme)",
                false),
            (
                "OutSystems.Model.Logic.ISystemEvent",
                "system events (OnApplicationReady, OnSessionStart and others)",
                false),
            ("OutSystems.Model.Logic.ICallback", "process callbacks (OnProcessStart, OnOpen and others)", false),
        })
        {
            var type = modelType(name);
            var nodes = type == null ? null : new[]
            {
                type
            }.Concat(type.GetInterfaces()).Select(t => t.GetProperty("Nodes")).FirstOrDefault(p => p != null);
            if (type == null || nodes == null)
            {
                if (required)
                {
                    throw new BridgeException($"{name}{(type == null ? "" : ".Nodes")} is missing");
                }

                missing.Add($"{what} ({name}{(type == null ? "" : ".Nodes")} is missing in this Service Studio build)");
                continue;
            }

            sources.Add(new FlowSource(what, type, descendants.MakeGenericMethod(type), nodes));
        }

        return (sources, missing, skipped);
    }

    /// <summary>The flows an answer leaves out, each with why: the kinds this build can't read, and the module's flows
    /// of a skipped kind ("2 process flows (...)").</summary>
    private static List<string> NotReadOf(
        object eSpace, IReadOnlyList<string> missing, IEnumerable<SkippedSource> skipped)
    {
        var notRead = missing.ToList();
        foreach (var source in skipped)
        {
            var count = Reflect.Enumerate(source.Descendants.Invoke(eSpace, null)).Count;
            if (count > 0)
            {
                notRead.Add($"{count} {source.What}");
            }
        }

        return notRead;
    }

    /// <summary>Every flow of the module, each once, with its nodes: the sources in order (actions first), each
    /// source's in model order.</summary>
    private static List<(object Flow, List<object> Nodes)> FlowElements(object eSpace, IEnumerable<FlowSource> sources)
    {
        var seen = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var flows = new List<(object Flow, List<object> Nodes)>();
        foreach (var source in sources)
        {
            foreach (var flow in Reflect.Enumerate(source.Descendants.Invoke(eSpace, null)))
            {
                if (seen.Add(flow))
                {
                    flows.Add((flow, Reflect.Enumerate(source.Nodes.GetValue(flow))));
                }
            }
        }

        return flows;
    }

    /// <summary>A node's name as Service Studio shows it: its Name, else its Label (Assign, If, Switch, For Each and
    /// others have only a Label); null for none (Start, End).</summary>
    private static string? NodeName(object node) =>
        (Reflect.TryGet(node, "Name") as string) is { Length: > 0 } name ? name
        : (Reflect.TryGet(node, "Label") as string) is { Length: > 0 } label ? label
        : null;

    /// <summary>The names in flows that match no flow path (empty when every one matches).</summary>
    private static List<string> UnmatchedFlows(IEnumerable<string> paths, IEnumerable<string> only)
    {
        var all = paths.ToList();
        return only.Where(o => !all.Any(p => FlowNamed(p, o))).ToList();
    }

    /// <summary>The refusal of flows names that match no flow: the names, and every flow path of the module to pick
    /// from.</summary>
    private static BridgeException NoSuchFlows(
        string module, IReadOnlyCollection<string> unmatched, List<string> paths) =>
        // Said without a tool's name (oml studio passes it on to people), with an example from the module itself.
        new(
            $"{module} has no logic flow {string.Join(", ", unmatched)}. Names are paths or flow names, as each flow's path gives them"
            + (paths.Count > 0 ? $" (\"{paths.First()}\"); " : "; ")
            + (paths.Count == 0 ? "the module has no logic flow at all."
                : $"its {paths.Count} flow{(paths.Count == 1 ? "" : "s")}: {string.Join(", ", paths)}.")
            + " Leave flows empty for every flow.");

    private static FlowMembers LayoutMembers()
    {
        if (flowMembers != null)
        {
            return flowMembers;
        }

        var espace = Reflect.FindType("OutSystems.Model.IESpace", "OutSystems.Model.V1");
        Type ModelType(string name) => espace.Assembly.GetType(name) ?? throw new BridgeException($"{name} is missing");
        // An interface declares its own properties only: look through the ones it extends too.
        PropertyInfo Property(Type type, string name) =>
            new[] { type }.Concat(type.GetInterfaces()).Select(t => t.GetProperty(name)).FirstOrDefault(p => p != null)
            ?? throw new BridgeException($"{type.Name}.{name} is missing");

        var signature = ModelType("OutSystems.Model.IObjectSignature");
        var (sources, missing, skipped) = FlowSources(signature, n => espace.Assembly.GetType(n));
        var node = ModelType("OutSystems.Model.Logic.Nodes.IActionNode");
        var flowNode = ModelType("OutSystems.Model.IFlowNode");
        var comment = ModelType("OutSystems.Model.Logic.Nodes.ICommentNode");
        var ifNode = ModelType("OutSystems.Model.Logic.Nodes.IIfNode");
        var forEach = ModelType("OutSystems.Model.Logic.Nodes.IForEachNode");
        var switchNode = ModelType("OutSystems.Model.Logic.Nodes.ISwitchNode");
        var command = Reflect.FindType("ServiceStudio.Commands.Command", "ServiceStudio.Framework");

        return flowMembers = new FlowMembers
        {
            ESpace = espace,
            Sources = sources,
            Missing = missing,
            Skipped = skipped,
            X = Property(flowNode, "HorizontalPosition"),
            Y = Property(flowNode, "VerticalPosition"),
            Text = Property(comment, "Text"),
            Parent = Property(signature, "Parent"),
            Kinds =
            [
                (ModelType("OutSystems.Model.Logic.Nodes.IStartNode"), NodeKind.Start),
                (ModelType("OutSystems.Model.Logic.Nodes.IEndNode"), NodeKind.End),
                (ModelType("OutSystems.Model.Logic.Nodes.IRaiseExceptionNode"), NodeKind.Raise),
                (ModelType("OutSystems.Model.Logic.Nodes.IExceptionHandlerNode"), NodeKind.ExceptionHandler),
                (ifNode, NodeKind.If),
                (forEach, NodeKind.ForEach),
                (switchNode, NodeKind.Switch),
                (comment, NodeKind.Comment),
            ],
            True = Property(ifNode, "TrueTarget"),
            False = Property(ifNode, "FalseTarget"),
            Cycle = Property(forEach, "CycleTarget"),
            Next = Property(forEach, "Target"),
            Conditions = Property(switchNode, "Conditions"),
            Otherwise = Property(switchNode, "OtherwiseTarget"),
            NodeConnectors = Property(node, "Connectors"),
            // ICommentNode re-declares Connectors as its links to nodes.
            NoteConnectors = Property(comment, "Connectors"),
            ConnectorTarget = Property(ModelType("OutSystems.Model.Logic.IActionConnector"), "Target"),
            Execute = command.GetMethods(BindingFlags.Public | BindingFlags.Static)
                .Single(
                    m =>
                        m.Name == "Execute" && m.GetParameters() is { Length: 3 } p
                        && p[1].ParameterType == typeof(string) && p[2].ParameterType == typeof(System.Action)),
        };
    }

    /// <summary>
    /// Lays out the logic flows of a module open in Service Studio. flows names some, by path or
    /// name, comma-separated; empty lays out all. A dry run changes nothing and says what would move.
    /// </summary>
    public static object LayoutFlows(string? host, string module, string? flows, bool dryRun)
    {
        var (connection, tab, name) = ResolveOpenModule(host, module);
        if (tab == null)
        {
            throw NotOpen(module, connection);
        }

        module = name;
        var eSpace =
            Reflect.Get(tab, "OwnerESpace")
            ?? throw new BridgeException($"Service Studio's tab for {module} has no module loaded yet.");

        // Positions changed in the live module while Service Studio's MCP server has a working copy
        // checked out would be put back by its next omlMerge, which keeps the working copy's side.
        string? warning = null;
        switch (EditSessionOn(eSpace, out var sessionProblem))
        {
            case true when !dryRun:
                throw new BridgeException(
                    $"Service Studio's MCP server has an edit session (or unmerged changes) on {module}, and its next omlMerge "
                    + "would put the old positions back. Lay the flows out once the session has ended: after its last merge and endOmlEditSession.");
            case null:
                warning =
                    $"oml studio couldn't check for an edit session on {module} ({sessionProblem}). If one is open, its next omlMerge puts the old positions back.";
                break;
        }

        var m = LayoutMembers();
        var only =
            (flows ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        // Read in Service Studio's context; lay out outside it, so the window stays responsive.
        var model = new List<Flow>();
        var read = new List<(object Node, FlowNode Copy, int X, int Y, string? Text)>();
        var notRead = new List<string>();
        InContext(
            tab,
            $"Reading the flows of {module}",
            () => { ReadFlows(m, eSpace, model, read); notRead = NotReadOf(eSpace, m.Missing, m.Skipped); },
            wait: true);
        var report = FlowLayout.Arrange(model, only);

        var changed =
            read.Where(
                r => r.Copy.X != r.X || r.Copy.Y != r.Y || r.Copy.Kind == NodeKind.Comment && r.Copy.Text != r.Text)
                    .ToList();
        if (!dryRun && changed.Count > 0)
        {
            InContext(tab, $"Laying out the flows of {module}", () =>
            {
                System.Action write = () =>
                {
                    foreach (var (node, copy, x, y, text) in changed)
                    {
                        if (copy.X != x || copy.Y != y)
                        {
                            m.X.SetValue(node, copy.X);
                            m.Y.SetValue(node, copy.Y);
                        }

                        if (copy.Kind == NodeKind.Comment && copy.Text != text)
                        {
                            m.Text.SetValue(node, copy.Text);
                        }
                    }
                };
                m.Execute.Invoke(null, [Reflect.Call(tab, "GetPresenterContext"), "Layout Flows", write]);
            }, wait: true);
        }

        return Scoped(connection, new
        {
            Module = module,
            Status = dryRun ? "dryRun" : changed.Count == 0 ? "unchanged" : "laidOut",
            FlowsScanned = report.Scanned,
            FlowsChanged = report.Changing,
            NodesMoved = report.Moving,
            NotesWrapped = report.Wrapping,
            Flows = report.Lines.ToList(),
            Note = !dryRun && changed.Count > 0 ? "Unsaved in Service Studio, as one undoable step (Layout Flows)."
                : null,
            NotRead = notRead.Count > 0 ? notRead : null,
            Warning = warning,
        });
    }

    /// <summary>
    /// getFlowLayout: where every node and comment note of an open module's logic flows sits, as
    /// the module holds it. Read only: no edit session check is needed, and nothing is written.
    /// </summary>
    public static object GetFlowLayout(string? host, string module, string? flows)
    {
        var (connection, tab, name) = ResolveOpenModule(host, module);
        if (tab == null)
        {
            throw NotOpen(module, connection);
        }

        module = name;
        var eSpace =
            Reflect.Get(tab, "OwnerESpace")
            ?? throw new BridgeException($"Service Studio's tab for {module} has no module loaded yet.");
        var m = LayoutMembers();
        var model = new List<Flow>();
        var read = new List<(object Node, FlowNode Copy, int X, int Y, string? Text)>();
        var notRead = new List<string>();
        InContext(
            tab,
            $"Reading the flows of {module}",
            () => { ReadFlows(m, eSpace, model, read); notRead = NotReadOf(eSpace, m.Missing, m.Skipped); },
            wait: true);

        // Kind and name of each real node, by its copy: the model's own interface names, not the layout's few kinds.
        var details =
            read.ToDictionary(r => r.Copy, r => (Kind: KindName(r.Node, r.Copy.Kind), Name: NodeName(r.Node)));
        return Scoped(
            connection,
            FlowLayoutAnswer(module, model, copy => details[copy].Kind, copy => details[copy].Name, notRead, flows));
    }

    /// <summary>
    /// getFlowLayout's answer from the flows read (the self-test hands in its own): kindOf and nameOf give a node
    /// copy's kind and name, missing the flow kinds this build can't read, flows the names asked for (comma-separated;
    /// empty: every flow). A name that matches no flow is refused, before any row is built.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1859:Use concrete types when possible for improved performance",
        Justification = "Read-only list contract on parameter")]
    private static object FlowLayoutAnswer(
        string module,
        IReadOnlyList<Flow> model,
        Func<FlowNode, string> kindOf,
        Func<FlowNode, string?> nameOf,
        IReadOnlyList<string> missing, string? flows)
    {
        var only =
            (flows ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        // Every name must match a flow: a typo next to a good name is refused too, never dropped in silence.
        if (UnmatchedFlows(model.Select(f => f.Path), only) is { Count: > 0 } unmatched)
        {
            throw NoSuchFlows(module, unmatched, model.Select(f => f.Path).ToList());
        }

        var rows = new List<object>();
        int nodes = 0, comments = 0;
        foreach (var flow in model.Where(f => only.Length == 0 || only.Any(o => FlowNamed(f.Path, o))))
        {
            var index = flow.Nodes.Select((n, i) => (n, i)).ToDictionary(x => x.n, x => x.i);
            int? Link(FlowNode? target) => target != null && index.TryGetValue(target, out var i) ? i : null;
            var nodeRows = new List<object>();
            var commentRows = new List<object>();
            foreach (var node in flow.Nodes)
            {
                var (kind, nodeName) = (kindOf(node), nameOf(node));
                if (node.Kind == NodeKind.Comment)
                {
                    var (width, height) = NoteSize(node.Text);
                    commentRows.Add(new
                    {
                        Index = index[node],
                        X = node.X,
                        Y = node.Y,
                        Width = (int?)null,
                        Height = (int?)null,
                        EstimatedWidth = width,
                        EstimatedHeight = height,
                        node.Text,
                        LinksTo = node.Targets.Select(Link).Where(i => i != null).ToList(),
                    });
                }
                else
                {
                    nodeRows.Add(new
                    {
                        Index = index[node],
                        Kind = kind,
                        Name = nodeName,
                        X = node.X,
                        Y = node.Y,
                        Width = (int?)null,
                        Height = (int?)null,
                        // In branch order; null is a branch that leads nowhere.
                        Targets = node.Targets.Select(Link).ToList(),
                    });
                }
            }

            nodes += nodeRows.Count;
            comments += commentRows.Count;
            rows.Add(new { flow.Path, Nodes = nodeRows, Comments = commentRows });
        }

        return new
        {
            Module = module,
            FlowCount = rows.Count,
            NodeCount = nodes,
            CommentCount = comments,
            Units = "Service Studio's model units (X and Y: the top-left corner of a node's icon or of a note).",
            SizeNote = "The model holds no width or height for a node or a note, so Width and Height are null. A node's icon is "
                + $"{IconUnits} units square; a note's EstimatedWidth and EstimatedHeight come from its text the way a layout places it, not from Service Studio's drawing.",
            NotRead = missing.Count > 0 ? missing.ToList() : null,
            NotReadNote = missing.Count > 0
                ? "The module's flows of these kinds are not in Flows (each says why), and FlowCount does not count them." : null,
            Flows = rows,
        };
    }

    private const int IconUnits = 430;

    private static bool FlowNamed(string path, string wanted) =>
        string.Equals(path, wanted, StringComparison.OrdinalIgnoreCase)
        || string.Equals(path.TrimStart('/'), wanted.TrimStart('/'), StringComparison.OrdinalIgnoreCase)
        || string.Equals(path[(path.LastIndexOf('/') + 1)..], wanted, StringComparison.OrdinalIgnoreCase);

    /// <summary>The node's kind as the model names it (IIfNode: If), else the layout's kind.</summary>
    private static string KindName(object node, NodeKind kind)
    {
        if (kind != NodeKind.Other)
        {
            return kind.ToString();
        }

        var named = node.GetType().GetInterfaces()
            .Where(
                i =>
                    i.Namespace == "OutSystems.Model.Logic.Nodes" && i.Name.Length > 5 && i.Name.StartsWith('I')
                    && i.Name.EndsWith("Node", StringComparison.Ordinal) && i.Name != "IActionNode")
            .Select(i => i.Name[1..^4])
            .FirstOrDefault();
        return named ?? "Other";
    }

    /// <summary>A note's size from its text, as layoutFlows places notes: 320 + 68 per character of the longest line
    /// (at most 100), 320 + 175 per line.</summary>
    private static (int Width, int Height) NoteSize(string? text)
    {
        var lines = (text ?? string.Empty).Replace("\r", string.Empty).Split('\n');
        return (320 + 68 * Math.Min(100, lines.Max(l => l.Length)), 320 + 175 * lines.Length);
    }

    /// <summary>Every flow's nodes into the model (actions, and Traditional Web screen and block actions and
    /// preparations), with each real node and its values as read.</summary>
    private static void ReadFlows(
        FlowMembers m, object eSpace, List<Flow> model, List<(object, FlowNode, int, int, string?)> read)
    {
        foreach (var (action, nodes) in FlowElements(eSpace, m.Sources))
        {
            var flow = new Flow { Path = PathOf(m, action) };
            var copies = new Dictionary<object, FlowNode>(ReferenceEqualityComparer.Instance);
            foreach (var node in nodes)
            {
                var kind = m.Kinds.FirstOrDefault(k => k.Type.IsInstanceOfType(node)).Kind;
                var copy = new FlowNode
                {
                    Kind = kind,
                    X = (int)m.X.GetValue(node)!,
                    Y = (int)m.Y.GetValue(node)!,
                    Text = kind == NodeKind.Comment ? m.Text.GetValue(node) as string : null,
                };
                copies[node] = copy;
                flow.Nodes.Add(copy);
                read.Add((node, copy, copy.X, copy.Y, copy.Text));
            }

            foreach (var node in nodes)
            {
                var copy = copies[node];
                copy.Targets.AddRange(
                    TargetsOf(m, node, copy.Kind)
                        .Select(t => t != null && copies.TryGetValue(t, out var target) ? target : null));
            }

            model.Add(flow);
        }
    }

    /// <summary>A node's targets in branch order, as FlowNode.Targets describes it.</summary>
    private static IEnumerable<object?> TargetsOf(FlowMembers m, object node, NodeKind kind) => kind switch
    {
        NodeKind.If => [m.True.GetValue(node), m.False.GetValue(node)],
        NodeKind.ForEach => [m.Cycle.GetValue(node), m.Next.GetValue(node)],
        NodeKind.Switch => Reflect.Enumerate(m.Conditions.GetValue(node)).Select(c => m.ConnectorTarget.GetValue(c))
            .Append(m.Otherwise.GetValue(node)),
        NodeKind.Comment => Reflect.Enumerate(m.NoteConnectors.GetValue(node))
            .Select(c => m.ConnectorTarget.GetValue(c)),
        _ => Reflect.Enumerate(m.NodeConnectors.GetValue(node)).Select(c => m.ConnectorTarget.GetValue(c)),
    };

    /// <summary>An element's name in a flow path: its Name; a Traditional Web preparation has none and is
    /// "Preparation", as Service Studio shows it.</summary>
    private static string PathName(object element) =>
        (Reflect.TryGet(element, "Name") as string) is { Length: > 0 } name ? name
        : element.GetType().GetInterfaces().Any(i => i.Name == "IPreparation")
            || element.GetType().Name.EndsWith("Preparation", StringComparison.Ordinal) ? "Preparation"
        // A UI flow's or theme's exception handler flow, as oml flow and Service Studio name it.
        : element.GetType().GetInterfaces().Any(i => i.Name == "IOnExceptionAction") ? "OnException"
        : "?";

    /// <summary>An unnamed element's name in a flow path from its parent: the property that holds it (a process
    /// callback: OnProcessStart, OnOpen); null for none.</summary>
    private static string? SlotName(object parent, object element)
    {
        foreach (var property in new[]
        {
            parent.GetType()
        }.Concat(parent.GetType().GetInterfaces()).SelectMany(t => t.GetProperties())
            .Where(
                p =>
                    p.GetIndexParameters().Length == 0 && p.PropertyType != typeof(object)
                    && p.PropertyType.IsInstanceOfType(element)))
        {
            try
            {
                if (ReferenceEquals(property.GetValue(parent), element))
                {
                    return property.Name;
                }
            }
            catch (Exception ex) when (ex is TargetInvocationException or NotSupportedException
                or InvalidOperationException)
            { } // A getter that refuses (not loaded, not supported) holds nothing to name.
        }

        return null;
    }

    /// <summary>"/Name/Name": the element's names up to the module, as the old layout lambda printed them.</summary>
    private static string PathOf(FlowMembers m, object element)
    {
        var path = string.Empty;
        for (var e = element; e != null && !m.ESpace.IsInstanceOfType(e); e = m.Parent.GetValue(e))
        {
            var name = PathName(e);
            if (name == "?" && m.Parent.GetValue(e) is { } parent)
            {
                name = SlotName(parent, e) ?? name;
            }

            path = "/" + name + path;
        }

        return path;
    }
}
