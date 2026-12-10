using System.Collections;
using System.Text.RegularExpressions;
using OmlCli.Core.Inspection;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Logic.Nodes;
using OutSystems.Model.Processes.Nodes;
using L = OutSystems.Model.Logic.Nodes;

namespace OmlCli.Core.Visuals;

// Flow layout in the style the developers of real modules draw (measured on about 100 hand-drawn flows):
// - the main path runs straight down, one row step per statement;
// - at an If, the branch that exits (End, Raise) or holds a short body that rejoins goes right on the If's own row;
//   the branch that continues goes down. That is the branch's role, not True or False;
// - a side branch of up to four nodes runs right on its row (its End or Raise one column further), a longer one turns
//   down in its column; a rejoin is one link back to the join node on the main path;
// - a loop's Cycle target sits on the For Each's row, one column right; the next statement goes below the body's
//   return;
// - an exception handler sits on the Start row, right of the main flow, its End straight below;
// - comments keep their place next to their node;
// - a big Switch (FigureCases cases or more) whose branches are straight lines gets a figure: in a loop, when every
//   branch returns to the For Each, a fan (the branches on an arc around the Switch, running outward, the For Each at
//   its side, so no Switch-to-case line crosses a return); without a loop, when every branch ends in its own End, a
//   comb (one row per branch running right, steps in columns, the Switch on the middle row at the left).
// Coordinates are model units at the icon centre. Positions sit on Service Studio's snap grid: 7 grid steps are
// 1600 units, so one step is 228.57 units (not 228). The row and column steps are whole grid steps: the flow's own
// (inferred from its positions) when it has some, else 8 and 9 (1829 and 2057 units), the human default.
// Studio puts a new flow's Start at y 800, half a step off the grid (3.5 steps); every other node sits on whole steps
// from 0, as developers' nodes do: the rows run RowPhase steps further from Start (the first row 8.5 steps below it).
static class FlowLayout
{
    internal const int StartX = 3196, StartY = 800;
    internal const int NodeWidth = 914, NodeHeight = 928;
    internal const double Grid = 1600.0 / 7;          // Studio's snap grid
    internal const int RowSteps = 8, ColSteps = 9;      // the human default, in grid steps
    internal const double RowPhase = 0.5;               // rows below Start: this many grid steps further, onto the grid
    const double Px = 15;                               // model units per pixel (twips)
    const double IconPx = 34;

    static string Key(IObjectSignature o) => o.GlobalKey.ToString()!;
    internal static bool IsComment(IFlowNode n) => n is OutSystems.Model.Logic.Nodes.ICommentNode
        or OutSystems.Model.Processes.Nodes.ICommentNode;
    static bool IsStart(IFlowNode n) => n is L.IStartNode or OutSystems.Model.Processes.Nodes.IStartNode;
    internal static List<IFlowNode> Nodes(IObjectSignature owner) => owner.Children
        .OfType<IFlowNode>().Where(n => n is IActionNode or IProcessNode).Distinct().ToList();

    internal static IEnumerable<IObjectSignature> Flows(IObjectSignature root)
    {
        if (root is IReference) yield break;
        if (Nodes(root).Count > 0) yield return root;
        foreach (var child in root.Children.Distinct())
            foreach (var flow in Flows(child)) yield return flow;
    }

    // A flow as it was when the apply started: node positions (comments too) and links.
    internal sealed record FlowState(Dictionary<string, (int x, int y)> Pos, HashSet<(string from, string to, string kind)> Links);

    internal static Dictionary<string, FlowState> Capture(IESpace m) => Flows(m).ToDictionary(Key, f =>
    {
        var nodes = Nodes(f);
        var pos = new Dictionary<string, (int x, int y)>();
        foreach (var n in nodes) pos[Key(n)] = (n.HorizontalPosition, n.VerticalPosition);
        var links = new HashSet<(string, string, string)>();
        foreach (var n in nodes.Where(n => !IsComment(n)))
            foreach (var (t, kind) in Edges(n)) links.Add((Key(n), Key(t), kind));
        return new FlowState(pos, links);
    });

    // Returns how many flows tidyFlows laid out whole (the named ones; new flows and edit placement are not counted).
    internal static int Apply(IESpace m, Dictionary<string, FlowState> before, List<string>? requests, List<string> problems) =>
        Apply(m, before, requests, problems, out _);

    // endsAdded: End nodes the whole-flow layout added (tidyFlows and new flows), see SplitEnds.
    internal static int Apply(IESpace m, Dictionary<string, FlowState> before, List<string>? requests, List<string> problems, out int endsAdded)
    {
        endsAdded = 0;
        var flows = Flows(m).ToList();
        var selected = new HashSet<IObjectSignature>();
        foreach (var pattern in requests ?? new())
        {
            if (string.IsNullOrWhiteSpace(pattern)) { problems.Add("tidyFlows: empty path or pattern"); continue; }
            if (!pattern.Contains('*'))
            {
                try
                {
                    var owner = ElementPaths.Resolve(m, pattern, write: true);
                    if (!flows.Contains(owner)) throw new ModelError($"'{pattern}' is not an editable logic or process flow");
                    selected.Add(owner);
                }
                catch (ModelError e) { problems.Add("tidyFlows: " + e.Message); }
                continue;
            }
            var regex = new Regex("^" + Regex.Escape(pattern).Replace(@"\*", ".*") + "$", RegexOptions.CultureInvariant);
            string PathOf(IObjectSignature o) => o.Parent is { } p && !ReferenceEquals(p, m)
                ? PathOf(p) + "/" + ElementPaths.Segment(o, p) : ElementPaths.Segment(o, m);
            var matches = flows.Where(f => regex.IsMatch(Model.NameOf(f) ?? "") || regex.IsMatch(PathOf(f))).ToList();
            if (matches.Count == 0) problems.Add($"tidyFlows: no flows match '{pattern}'");
            selected.UnionWith(matches);
        }
        // apply.autoLayout off in the project configuration: flows that existed before this apply are
        // never laid out as a whole; their new nodes are still placed at the change.
        var keep = InternalEnv.Is(InternalEnv.FlowLayoutKeep);
        foreach (var flow in flows)
        {
            if (selected.Contains(flow)) { endsAdded += Layout(flow); continue; }
            if (!before.TryGetValue(Key(flow), out var old)) { endsAdded += Layout(flow, fresh: true); continue; }
            // An existing flow keeps the developer's positions: only new and moved nodes are placed, at the change, and
            // only what is below or beside the change moves to make room. A deletion leaves its gap.
            if (Changed(flow, old)) PlaceChanges(flow, old, keep);
        }
        return selected.Count;
    }

    static bool Changed(IObjectSignature flow, FlowState old)
    {
        var nodes = Nodes(flow);
        if (nodes.Count != old.Pos.Count || nodes.Any(n => !old.Pos.ContainsKey(Key(n)))) return true;
        var links = new HashSet<(string, string, string)>();
        foreach (var n in nodes.Where(n => !IsComment(n)))
            foreach (var (t, kind) in Edges(n)) links.Add((Key(n), Key(t), kind));
        return !links.SetEquals(old.Links);
    }

    internal static int Snap(double coordinate, double gridInterval) => (int)Math.Round(Math.Round(coordinate / gridInterval) * gridInterval);

    internal static IEnumerable<(IFlowNode target, string kind)> Edges(IFlowNode n)
    {
        // Node.Target getters can return null in this build; connectors retain the real endpoints.
        var links = n switch
        {
            IActionNode a => a.Connectors.Cast<IConnector>(),
            IProcessNode p => p.Connectors.Cast<IConnector>(),
            _ => Enumerable.Empty<IConnector>()
        };
        foreach (var link in links.OrderBy(l => l.GetType().Name == "Otherwise" ? 1 : 0)
                     // SwitchCondition is a wrapper; its Link child owns the case priority.
                     .ThenBy(l => Reflect.Get(Reflect.Get(l, "Link") ?? l, "Index") as int? ?? 0)
                     .ThenBy(l => Model.NameOf(l) ?? "", StringComparer.Ordinal)
                     .ThenBy(l => l.Target is { } t ? Model.NameOf(t) ?? "" : "", StringComparer.Ordinal)
                     .ThenBy(Key, StringComparer.Ordinal))
            if (link.Target is { } target && !IsComment(target))
                yield return (target, link.GetType().Name);
    }

    // ---------- steps ----------

    internal readonly record struct Steps(double Row, double Col, int HandlerGap)
    {
        public double R => Row * Grid;
        public double C => Col * Grid;
    }

    static readonly Steps Default = new(RowSteps, ColSteps, 2);

    // The flow's own row and column steps: the median vertical step of its vertical links and the median horizontal step
    // of its horizontal links, in whole grid steps. A flow oml laid out before (every step a multiple of 2660) has none.
    // A link from Start counts without the RowPhase Layout adds below Start.
    static Steps Infer(IEnumerable<((int x, int y) a, (int x, int y) b, bool fromStart)> links)
    {
        var rows = new List<double>();
        var cols = new List<double>();
        int all = 0, old = 0;
        foreach (var (a, b, fromStart) in links)
        {
            double dx = b.x - a.x, dy = b.y - a.y - (fromStart && Math.Abs(b.y - a.y) > Grid / 2 ? RowPhase * Grid : 0);
            foreach (var d in new[] { Math.Abs(dx), Math.Abs(dy) })
                if (d > Grid / 2) { all++; if (Math.Abs(d / 2660 - Math.Round(d / 2660)) * 2660 <= 3) old++; }
            if (Math.Abs(dx) <= Grid / 2 && dy > Grid * 3) rows.Add(dy / Grid);
            else if (Math.Abs(dy) <= Grid / 2 && dx > Grid * 3 && dx < Grid * 13) cols.Add(dx / Grid);
        }
        if (all == 0 || old * 10 >= all * 6) return Default;
        static double Median(List<double> v) { v.Sort(); return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2; }
        // Half steps: an author who alternates 7 and 8 steps draws at 7.5.
        var row = rows.Count >= 1 ? Math.Clamp(Math.Round(Median(rows) * 2) / 2, 6, 10) : RowSteps;
        var col = cols.Count >= 1 ? Math.Clamp(Math.Round(Median(cols) * 2) / 2, 6, 11) : ColSteps;
        return new Steps(row, col, 2);
    }

    // For an edit: the most common vertical step between linked nodes (and horizontal step of links on one row), exact.
    // A vertical link from Start is half a step longer or shorter (RowPhase): it counts only when there is no other.
    static Steps EditSteps(FlowState old, Steps inferred, HashSet<string> starts)
    {
        var dys = new List<int>(); var dxs = new List<int>(); var fromStart = new List<int>();
        foreach (var (f, t, _) in old.Links)
        {
            if (!old.Pos.TryGetValue(f, out var a) || !old.Pos.TryGetValue(t, out var b)) continue;
            if (b.y - a.y >= NodeHeight) (starts.Contains(f) ? fromStart : dys).Add(b.y - a.y);
            if (b.x - a.x >= NodeWidth && Math.Abs(b.y - a.y) < NodeHeight / 2) dxs.Add(b.x - a.x);
        }
        if (dys.Count == 0) dys.AddRange(fromStart.Select(d => (int)Math.Round(d - RowPhase * Grid)));
        static int? Mode(List<int> v) => v.Count == 0 ? null : v.GroupBy(d => d).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
        var row = Mode(dys) is int r && r <= 6 * 2660 ? r / Grid : inferred.Row;
        var col = Mode(dxs) is int c && c <= 6 * 2660 ? c / Grid : inferred.Col;
        return new Steps(row, col, inferred.HandlerGap);
    }

    static Steps InferCurrent(List<IFlowNode> nodes) => Infer(nodes.Where(n => !IsComment(n))
        .SelectMany(n => Edges(n).Select(e => ((n.HorizontalPosition, n.VerticalPosition), (e.target.HorizontalPosition, e.target.VerticalPosition), IsStart(n)))));

    static Steps InferOld(FlowState old, HashSet<string> starts) => Infer(old.Links
        .Where(l => old.Pos.ContainsKey(l.from) && old.Pos.ContainsKey(l.to)).Select(l => (old.Pos[l.from], old.Pos[l.to], starts.Contains(l.from))));

    // A row's y below a Start at startY (Start's row plus whole row steps): RowPhase steps further, on the grid.
    internal static int OnGrid(double y) => Snap(y + RowPhase * Grid, Grid);

    // Whether y is half a step off the grid, as Studio's Start at 800 is.
    static bool HalfOff(int y) => Math.Abs(Math.Abs(y / Grid - Math.Floor(y / Grid)) - 0.5) * Grid <= 2;

    // ---------- labels (as `oml flow` names a node; widths as the gallery's renderer measures them) ----------

    internal static string LabelOf(IFlowNode n) => Model.NameOf(n) is { Length: > 0 } name ? name : ElementPaths.Kind(n);

    static double TextWidth(string s, double size = 11)
    {
        double w = 0;
        foreach (var ch in s)
            w += "iljtfrI.,:;'!|()[]{} ".Contains(ch) ? 0.30 : "mwMW".Contains(ch) ? 0.86 : char.IsUpper(ch) ? 0.66
                : char.IsDigit(ch) ? 0.57 : ch == '_' ? 0.50 : 0.55;
        return w * size;
    }

    // Label width in pixels: words wrap at 110 px, a long single word stays on one line.
    internal static double LabelWidth(string label)
    {
        var lines = new List<string>();
        var line = "";
        foreach (var w in label.Split(' '))
        {
            var cand = line.Length > 0 ? line + " " + w : w;
            if (line.Length > 0 && TextWidth(cand) > 110) { lines.Add(line); line = w; }
            else line = cand;
        }
        lines.Add(line);
        return lines.Take(3).Max(l => TextWidth(l));
    }

    static (double w, double h) CommentSize(string text)
    {
        var lines = new List<string>();
        foreach (var para in text.Replace("\r", "").Split('\n'))
        {
            var line = "";
            foreach (var word0 in para.Split(' '))
            {
                var word = word0;
                while (word.Length > 34) { if (line.Length > 0) { lines.Add(line); line = ""; } lines.Add(word[..34]); word = word[34..]; }
                if (line.Length + word.Length + (line.Length > 0 ? 1 : 0) > 34) { lines.Add(line); line = word; }
                else line = line.Length > 0 ? line + " " + word : word;
            }
            lines.Add(line);
        }
        while (lines.Count > 0 && lines[^1].Length == 0) lines.RemoveAt(lines.Count - 1);
        if (lines.Count == 0) lines.Add("");
        if (lines.Count > 8) lines = lines.Take(8).ToList();
        return (Math.Max(80, lines.Max(l => TextWidth(l, 10)) + 14) * Px, (10 + 13 * lines.Count) * Px);
    }

    static string CommentText(IFlowNode c) => Reflect.Get(c, "Text") as string ?? Reflect.Get(c, "Comment") as string ?? Model.NameOf(c) ?? "";

    // The boxes a node takes: icon, and the label under it.
    static IEnumerable<(double x0, double y0, double x1, double y1)> Boxes(IFlowNode n, int x, int y)
    {
        var r = IconPx / 2 * Px;
        yield return (x - r, y - r, x + r, y + r);
        var w = LabelWidth(LabelOf(n)) * Px;
        yield return (x - w / 2, y + r + 3 * Px, x + w / 2, y + r + (3 + 13 * 2) * Px);
    }

    static bool Hit((double x0, double y0, double x1, double y1) a, (double x0, double y0, double x1, double y1) b)
        => !(a.x1 <= b.x0 || b.x1 <= a.x0 || a.y1 <= b.y0 || b.y1 <= a.y0);

    // ---------- whole-flow layout (new flows, tidyFlows) ----------

    // A flow's nodes in flow order: a walk from each Start, then each exception handler (by node key), following Edges in
    // their fixed order; then the nodes no walk reaches (comments too), by node key. The model lists a flow's nodes in
    // another order on each load, and the layout breaks ties by that order: in this order the same flow is drawn the
    // same way every time.
    static List<IFlowNode> FlowOrder(List<IFlowNode> nodes)
    {
        var inFlow = nodes.ToHashSet();
        var seen = new HashSet<IFlowNode>();
        var result = new List<IFlowNode>();
        var roots = nodes.Where(n => !IsComment(n) && IsStart(n)).OrderBy(Key, StringComparer.Ordinal)
            .Concat(nodes.Where(n => n is IExceptionHandlerNode).OrderBy(Key, StringComparer.Ordinal));
        foreach (var root in roots)
        {
            var todo = new Stack<IFlowNode>();
            todo.Push(root);
            while (todo.TryPop(out var x))
            {
                if (!inFlow.Contains(x) || !seen.Add(x)) continue;
                result.Add(x);
                foreach (var (t, _) in Edges(x).Reverse()) todo.Push(t);
            }
        }
        result.AddRange(nodes.Where(n => !seen.Contains(n)).OrderBy(Key, StringComparer.Ordinal));
        return result;
    }

    // Returns how many End nodes the layout added (an End shared by paths it would sit far from: each gets its own).
    internal static int Layout(IObjectSignature owner) => Layout(owner, fresh: false);

    static int Layout(IObjectSignature owner, bool fresh, bool split = true)
    {
        var all = FlowOrder(Nodes(owner));
        var nodes = all.Where(n => !IsComment(n)).ToList();
        if (nodes.Count == 0) return 0;
        var steps = fresh ? Default : InferCurrent(nodes);
        var engine = new Engine(nodes);
        if (!fresh) steps = steps with { HandlerGap = engine.HandlerGap(steps) };
        engine.Run(steps);
        if (split && SplitEnds(owner, engine.FarEnds()) is var added && added > 0) return added + Layout(owner, fresh, split: false);
        // Each comment keeps its offset to its nearest node (it moves with it); in a new flow it goes beside the Start row
        // (RowPhase steps lower, on the grid), right of the flow.
        var comments = all.Where(IsComment).ToList();
        var anchors = fresh ? new() : comments.ToDictionary(c => c, c => nodes.OrderBy(n => Dist(n, c)).First())
            .ToDictionary(p => p.Key, p => (node: p.Value, dx: p.Key.HorizontalPosition - p.Value.HorizontalPosition, dy: p.Key.VerticalPosition - p.Value.VerticalPosition));
        // A figure can reach above the Start row or left of the Start column: then the flow moves down and right to begin
        // there, still on the grid. Start stays half a step off the grid where Studio puts it; the rest go RowPhase
        // steps further, onto whole steps.
        var at = nodes.ToDictionary(n => n, engine.Position);
        int minX = Math.Min(0, at.Values.Min(p => p.x)), minY = Math.Min(0, at.Values.Min(p => p.y));
        foreach (var n in nodes)
        {
            var (x, y) = at[n];
            n.HorizontalPosition = StartX + (minX < 0 ? Snap(x - minX, Grid) : x);
            var row = StartY + (minY < 0 ? Snap(y - minY, Grid) : y);
            n.VerticalPosition = IsStart(n) ? row : OnGrid(row);
        }
        var start = nodes.FirstOrDefault(IsStart) ?? nodes[0];
        var placedComments = new List<(double x0, double y0, double x1, double y1)>();
        foreach (var c in comments)
        {
            var (w, h) = CommentSize(CommentText(c));
            int x, y;
            if (anchors.TryGetValue(c, out var a)) { x = a.node.HorizontalPosition + a.dx; y = a.node.VerticalPosition + a.dy; }
            else if (Annotates(c, nodes) is { } node && LeftOf(node, w, h, nodes, placedComments) is { } left) (x, y) = left;
            else { x = start.HorizontalPosition + Math.Max(Snap(1773, Grid), Snap(w / 2 + 30 * Px, Grid)); y = IsStart(start) ? OnGrid(start.VerticalPosition) : start.VerticalPosition; }
            for (var i = 0; i < 80 && Blocked(x, y, w, h, nodes, placedComments); i++) x += Snap(Grid, 1);
            c.HorizontalPosition = x;
            c.VerticalPosition = y;
            placedComments.Add((x - w / 2, y - h / 2, x + w / 2, y + h / 2));
        }
        return 0;
    }

    // ---------- an End per path where a shared End sits far away ----------

    // An End that several paths reach, placed two or more columns or three or more rows from one of them, draws a long
    // line across the flow; the owner's pick: "we can use more than 1 End node if needed". Each far path gets its own
    // End (the near ones keep the old End; when all are far, the nearest does). Only plain logic-flow Ends without a
    // description are split; a link that cannot be moved leaves that End shared. Whole-flow layout only (new flows,
    // tidyFlows): an edit keeps the developer's Ends.
    static int SplitEnds(IObjectSignature owner, List<(IFlowNode end, List<IFlowNode> far)> far)
    {
        if (far.Count == 0 || !Reflect.HasGeneric(owner, "CreateNode", 2)) return 0;
        var added = 0;
        foreach (var (end, paths) in far)
        {
            if (end is not L.IEndNode || ElementPaths.Kind(end) != "End" || Reflect.Get(end, "Description") is string { Length: > 0 }) continue;
            foreach (var p in paths)
            {
                // The node's own typed target property for each link to the End (as the builder links nodes); a link
                // without one (a Switch case) leaves this path on the shared End.
                var props = Edges(p).Where(e => ReferenceEquals(e.target, end)).Select(e => e.kind switch
                {
                    "True" => "TrueTarget",
                    "False" => "FalseTarget",
                    "Sequence" => "Target",
                    "Otherwise" => "OtherwiseTarget",
                    _ => null,
                }).Distinct().ToList();
                if (props.Count == 0 || props.Any(x => x is null)) continue;
                var setters = props.Select(x => Reflect.Property(p, x!, writable: true)).ToList();
                if (setters.Any(x => x is null || !x.PropertyType.IsInstanceOfType(end))) continue;
                var made = (IFlowNode)Reflect.CallGeneric(owner, "CreateNode", typeof(L.IEndNode), "End", Model.Services().NewKey())!;
                foreach (var x in setters) x!.SetValue(p, made);
                added++;
            }
        }
        return added;
    }

    // Whether a comment box (centred at x, y) would touch a node, its label or a comment placed already.
    static bool Blocked(int x, int y, double w, double h, List<IFlowNode> nodes, List<(double x0, double y0, double x1, double y1)> placed)
    {
        var box = (x - w / 2, y - h / 2, x + w / 2, y + h / 2);
        return nodes.Any(n => (Math.Abs(n.HorizontalPosition - x) < NodeWidth && Math.Abs(n.VerticalPosition - y) < NodeHeight)
                || Boxes(n, n.HorizontalPosition, n.VerticalPosition).Any(b => Hit(b, box)))
            || placed.Any(b => Hit(b, box));
    }

    // ---------- new comments next to the node they annotate ----------

    // A comment the spec ties to a node (the node that follows it in the spec's flow list): comment key -> node key.
    // Filled by the builder while it builds, read once by the layout at the end of the apply.
    static readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> annotated = new();

    internal static void Annotate(object comment, object node)
    {
        if (comment is not IFlowNode c || node is not IFlowNode n || !IsComment(c) || IsComment(n)) return;
        if (annotated.Count > 10000) annotated.Clear();
        annotated[Key(c)] = Key(n);
    }

    static IFlowNode? Annotates(IFlowNode comment, List<IFlowNode> nodes) =>
        annotated.TryRemove(Key(comment), out var key) ? nodes.FirstOrDefault(n => Key(n) == key) : null;

    // A new comment's place left of its node, on the node's row (as developers put notes, in the margin beside the step):
    // right next to the node when that is free, else left of the row's leftmost node; null when neither fits.
    static (int x, int y)? LeftOf(IFlowNode node, double w, double h, List<IFlowNode> nodes, List<(double x0, double y0, double x1, double y1)> placed)
    {
        var y = node.VerticalPosition;
        int? Try(IFlowNode beside)
        {
            var reach = Math.Max(IconPx / 2 * Px, LabelWidth(LabelOf(beside)) * Px / 2) + 10 * Px + w / 2;
            var x = (int)Math.Round(Math.Floor((beside.HorizontalPosition - reach) / Grid) * Grid);
            // Nothing of the flow between the note and the node it sits beside.
            bool Between(int at) => nodes.Any(o => o != beside && Math.Abs(o.VerticalPosition - y) < NodeHeight
                && o.HorizontalPosition > at - w / 2 && o.HorizontalPosition < beside.HorizontalPosition);
            for (var i = 0; i < 40 && x - w / 2 >= 0; i++, x -= Snap(Grid, 1))
            {
                if (Between(x)) return null;
                if (!Blocked(x, y, w, h, nodes, placed)) return x;
            }
            return null;
        }
        if (Try(node) is int near) return (near, y);
        var leftmost = nodes.Where(o => Math.Abs(o.VerticalPosition - y) < NodeHeight).OrderBy(o => o.HorizontalPosition).First();
        return leftmost != node && Try(leftmost) is int margin ? (margin, y) : null;
    }

    static double Dist(IFlowNode a, IFlowNode b) => Math.Sqrt(Math.Pow(a.HorizontalPosition - b.HorizontalPosition, 2) + Math.Pow(a.VerticalPosition - b.VerticalPosition, 2));

    // ---------- edits: place new and moved nodes at the change ----------

    static void PlaceChanges(IObjectSignature owner, FlowState old, bool keep)
    {
        var all = FlowOrder(Nodes(owner));
        var nodes = all.Where(n => !IsComment(n)).ToList();
        var key = nodes.ToDictionary(n => n, n => Key(n));
        var kept = nodes.Where(n => old.Pos.ContainsKey(key[n])).ToHashSet();
        var fresh = nodes.Where(n => !kept.Contains(n)).ToHashSet();
        if (!kept.Any(n => !IsStart(n) && n is not L.IEndNode))
        {
            // Nothing of the old flow is left but its Start: the flow was written again.
            if (!keep) Layout(owner, fresh: false, split: false);
            return;
        }
        var preds = nodes.ToDictionary(n => n, _ => new List<IFlowNode>());
        foreach (var n in nodes) foreach (var (t, _) in Edges(n)) if (preds.TryGetValue(t, out var list)) list.Add(n);
        var oldPreds = new Dictionary<string, List<string>>();
        foreach (var (f, t, _) in old.Links) { if (!oldPreds.TryGetValue(t, out var l)) oldPreds[t] = l = new(); l.Add(f); }
        var present = key.Values.ToHashSet();

        // Moved: a kept node whose nearest kept predecessors (through deleted, new or other moved nodes) are none of the
        // old ones. Taking a statement out of one place and putting it in another moves only it.
        HashSet<string> OldAnc(string k, HashSet<string> through)
        {
            var seen = new HashSet<string>(); var result = new HashSet<string>(); var todo = new Stack<string>(); todo.Push(k);
            while (todo.TryPop(out var x))
                foreach (var p in oldPreds.GetValueOrDefault(x) ?? new())
                    if (seen.Add(p)) { if (!present.Contains(p) || through.Contains(p)) todo.Push(p); else result.Add(p); }
            return result;
        }
        HashSet<string> NewAnc(IFlowNode n, HashSet<IFlowNode> through)
        {
            var seen = new HashSet<IFlowNode>(); var result = new HashSet<string>(); var todo = new Stack<IFlowNode>(); todo.Push(n);
            while (todo.TryPop(out var x))
                foreach (var p in preds[x])
                    if (seen.Add(p)) { if (fresh.Contains(p) || through.Contains(p)) todo.Push(p); else result.Add(key[p]); }
            return result;
        }
        var moved = kept.Where(n => !IsStart(n) && n is not IExceptionHandlerNode && oldPreds.ContainsKey(key[n]) && preds[n].Count > 0
            && !OldAnc(key[n], new()).Overlaps(NewAnc(n, new()))).ToHashSet();
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var n in moved.ToList())
            {
                var others = moved.Where(o => o != n).ToHashSet();
                if (OldAnc(key[n], others.Select(o => key[o]).ToHashSet()).Overlaps(NewAnc(n, others))) { moved.Remove(n); changed = true; }
            }
        }
        var place = fresh.Concat(moved).ToHashSet();
        if (place.Count == 0) return;

        // The developer's own row and column steps, exactly (their most common vertical and horizontal link), so new rows
        // line up with the old ones; else the inferred or default steps.
        var starts = nodes.Where(IsStart).Select(n => key[n]).ToHashSet();
        var steps = EditSteps(old, InferOld(old, starts), starts);
        var engine = new Engine(nodes, snap: false, figures: false);
        foreach (var n in kept.Where(n => n is L.IIfNode))
            foreach (var (t, _) in Edges(n))
                if (kept.Contains(t) && t.HorizontalPosition - n.HorizontalPosition > Grid * 2 && Math.Abs(t.VerticalPosition - n.VerticalPosition) < Grid * 2)
                    engine.Prefer(n, t);
        engine.Run(steps);
        var ideal = nodes.ToDictionary(n => n, n => engine.Position(n));
        var at = nodes.Where(n => !place.Contains(n)).ToDictionary(n => n, n => (x: n.HorizontalPosition, y: n.VerticalPosition));
        var origin = at.ToDictionary(p => p.Key, p => p.Value);
        foreach (var n in moved) origin[n] = old.Pos[key[n]];
        var R = (int)Math.Round(steps.R); var C = (int)Math.Round(steps.C);

        // Groups: the nodes to place, connected among themselves.
        var groups = new List<List<IFlowNode>>();
        var left = place.ToHashSet();
        while (left.Count > 0)
        {
            var seed = left.OrderBy(n => ideal[n].y).ThenBy(n => ideal[n].x).First();
            var g = new List<IFlowNode>(); var todo = new Stack<IFlowNode>(); todo.Push(seed); left.Remove(seed);
            while (todo.TryPop(out var x))
            {
                g.Add(x);
                foreach (var y in Edges(x).Select(e => e.target).Concat(preds[x])) if (left.Remove(y)) todo.Push(y);
            }
            groups.Add(g);
        }
        foreach (var g in groups.OrderBy(g => g.Min(n => ideal[n].y)).ThenBy(g => g.Min(n => ideal[n].x)))
        {
            var members = g.ToHashSet();
            var entries = g.SelectMany(n => preds[n].Where(at.ContainsKey).Select(p => (p, n))).ToList();
            var pos = new Dictionary<IFlowNode, (int x, int y)>();
            if (entries.Count > 0)
            {
                var anchor = entries.OrderBy(e => engine.Order(e.p)).First().p;
                foreach (var n in g) pos[n] = (at[anchor].x + ideal[n].x - ideal[anchor].x, at[anchor].y + ideal[n].y - ideal[anchor].y);
                Align(at[anchor].y, IsStart(anchor));
                // A group the flow runs straight down through goes in the column the flow goes on in (the node it leads to).
                var through = g.SelectMany(n => Edges(n).Where(e => at.ContainsKey(e.target) && !engine.IsBack(n, e.target)
                    && ideal[e.target].x == ideal[n].x && ideal[e.target].y > ideal[n].y && at[e.target].y > at[anchor].y).Select(e => (n, s: e.target))).FirstOrDefault();
                if (through.s is not null && ideal[anchor].x == ideal[through.n].x)
                {
                    var dx = at[through.s].x - pos[through.n].x;
                    foreach (var n in g) pos[n] = (pos[n].x + dx, pos[n].y);
                }
            }
            else
            {
                // A new handler (or a part nothing leads to): on the Start row, right of the flow.
                var root = g.OrderBy(n => engine.Order(n)).First();
                var start = at.Keys.FirstOrDefault(IsStart);
                var y0 = start is not null ? at[start].y : at.Values.Min(p => p.y);
                var x0 = at.Values.Max(p => p.x) + steps.HandlerGap * C;
                foreach (var n in g) pos[n] = (x0 + ideal[n].x - ideal[root].x, y0 + ideal[n].y - ideal[root].y);
                Align(y0, start is not null);
            }
            // A node on the grid that moves down to make room stays on it (R is a whole step rounded to a unit).
            static int Down(int y, int d) => Math.Abs(y - Snap(y, Grid)) <= 1 ? Math.Max(y, Snap(y + d, Grid)) : y + d;
            // On the grid: rows placed from a Start half a step off it go RowPhase steps further (as Layout places them);
            // rows placed from a node on the grid snap to it (the exact row step can be a unit off a whole step).
            void Align(int fromY, bool fromStart)
            {
                if (fromStart && HalfOff(fromY)) foreach (var n in g) pos[n] = (pos[n].x, OnGrid(pos[n].y));
                else if (Math.Abs(fromY - Snap(fromY, Grid)) <= 1) foreach (var n in g) pos[n] = (pos[n].x, Snap(pos[n].y, Grid));
            }
            // Make room: what the group leads to (and what follows it) moves down, or right for a group on a side row.
            // Found through nodes not placed yet as well (a later group), so nothing below is left behind.
            var exits = g.SelectMany(n => Edges(n).Where(e => at.ContainsKey(e.target) && !engine.IsBack(n, e.target)).Select(e => (n, s: e.target))).ToList();
            var follow = new HashSet<IFlowNode>();
            {
                var seen = new HashSet<IFlowNode>(g);
                var todo = new Stack<IFlowNode>(g.SelectMany(n => Edges(n).Where(e => !engine.IsBack(n, e.target)).Select(e => e.target)));
                while (todo.TryPop(out var x))
                    if (seen.Add(x))
                    {
                        if (at.ContainsKey(x)) follow.Add(x);
                        foreach (var (t, _) in Edges(x)) if (!engine.IsBack(x, t)) todo.Push(t);
                    }
                foreach (var e in entries) follow.Remove(e.p);
            }
            var top = g.Min(n => pos[n].y) - R / 2;
            if (exits.Count > 0)
            {
                var horizontal = exits.All(e => Math.Abs(ideal[e.s].y - ideal[e.n].y) < R / 2 && ideal[e.s].x > ideal[e.n].x);
                if (horizontal)
                {
                    var dx = exits.Max(e => pos[e.n].x + ideal[e.s].x - ideal[e.n].x - at[e.s].x);
                    if (dx > 0)
                    {
                        var rowY = exits.Select(e => at[e.s].y).ToList();
                        var minX = exits.Min(e => at[e.s].x);
                        foreach (var x in follow.Where(f => rowY.Any(y => Math.Abs(at[f].y - y) < R / 2) && at[f].x >= minX).ToList())
                            at[x] = (at[x].x + dx, at[x].y);
                    }
                }
                else
                {
                    var down = exits.Where(e => ideal[e.s].y > ideal[e.n].y).ToList();
                    var dy = down.Count == 0 ? 0 : down.Max(e => pos[e.n].y + ideal[e.s].y - ideal[e.n].y - at[e.s].y);
                    if (dy > 0)
                        foreach (var x in follow.Where(f => at[f].y >= top).ToList()) at[x] = (at[x].x, Down(at[x].y, dy));
                }
            }
            // Clear of everything already there: what follows the group moves down a row; anything else, the group steps
            // right a column.
            IFlowNode? Clash()
            {
                foreach (var n in g)
                    foreach (var (o, p) in at)
                        if (Math.Abs(pos[n].y - p.y) < NodeHeight
                            && Math.Abs(pos[n].x - p.x) < Math.Max(NodeWidth, (LabelWidth(LabelOf(n)) + LabelWidth(LabelOf(o))) / 2 * Px + 6 * Px))
                            return o;
                return null;
            }
            for (var i = 0; i < 16 && Clash() is { } hit; i++)
            {
                if (follow.Contains(hit) && at[hit].y >= top)
                    foreach (var x in follow.Where(f => at[f].y >= top).ToList()) at[x] = (at[x].x, Down(at[x].y, R));
                else
                    foreach (var n in g) pos[n] = (pos[n].x + C, pos[n].y);
            }
            foreach (var n in g) at[n] = pos[n];
        }
        foreach (var (n, p) in at)
        {
            n.HorizontalPosition = p.x;
            n.VerticalPosition = p.y;
        }
        // A comment moves with the node it sits beside. A new one that annotates a node goes left of it, on its row.
        var placedComments = new List<(double x0, double y0, double x1, double y1)>();
        foreach (var c in all.Where(IsComment))
        {
            var (w, h) = CommentSize(CommentText(c));
            if (!old.Pos.TryGetValue(Key(c), out var cp)) continue;
            var near = nodes.Where(n => origin.ContainsKey(n)).OrderBy(n => Math.Pow(origin[n].x - cp.x, 2) + Math.Pow(origin[n].y - cp.y, 2)).FirstOrDefault();
            if (near is not null)
            {
                c.HorizontalPosition = cp.x + near.HorizontalPosition - origin[near].x;
                c.VerticalPosition = cp.y + near.VerticalPosition - origin[near].y;
            }
            placedComments.Add((c.HorizontalPosition - w / 2, c.VerticalPosition - h / 2, c.HorizontalPosition + w / 2, c.VerticalPosition + h / 2));
        }
        foreach (var c in all.Where(c => IsComment(c) && !old.Pos.ContainsKey(Key(c))))
        {
            var (w, h) = CommentSize(CommentText(c));
            if (Annotates(c, nodes) is not { } node || LeftOf(node, w, h, nodes, placedComments) is not { } spot) continue;
            (c.HorizontalPosition, c.VerticalPosition) = spot;
            placedComments.Add((spot.x - w / 2, spot.y - h / 2, spot.x + w / 2, spot.y + h / 2));
        }
    }

    // ---------- the layout engine ----------

    // Places a flow's nodes on cells (column, row) by the human rules, then turns cells into model units with the given
    // steps (a column is widened where two labels on one row would touch).
    sealed class Engine
    {
        enum Dir { Down, Right }
        const int HorizontalMax = 4;      // a side branch of up to this many nodes runs right on its row
        readonly List<IFlowNode> nodes;
        readonly Dictionary<IFlowNode, int> ix;
        readonly int n;
        readonly List<(int to, string kind)>[] fwd;
        readonly List<int>[] preds, backFrom;
        readonly HashSet<(int, int)> back = new();
        readonly int[] order;
        readonly BitArray[] reach;
        readonly bool[] isIf, isLoop, backOut;
        readonly double[] label;
        readonly List<int> roots = new();
        readonly (int c, int r)?[] cell;
        readonly Dictionary<(int c, int r), int> occ = new();
        readonly List<int> journal = new();
        bool strict, failed;
        int work;
        double[] colX = Array.Empty<double>();
        Steps steps;
        readonly bool snap;
        // Figures (fan, comb): a Switch with at least this many cases (Otherwise not counted). Measured on loop and End
        // flows of 3 to 8 cases: drawn the usual way, a 3- or 4-case Switch in a loop already has lines through nodes or
        // crossings, the fan none; with Ends both drawings are clean. No human flow measured has a Switch of 3 or more.
        internal const int FigureCases = 3;
        readonly bool figures;
        readonly List<(int to, string kind)>[] outs;
        // A fan node's place (the Switch's too): an offset in model units from its For Each; the cells a fan covers are
        // kept free.
        readonly Dictionary<int, (int anchor, double dx, double dy)> fig = new();
        readonly HashSet<(int c, int r)> reserved = new();

        public Engine(List<IFlowNode> nodes, bool snap = true, bool figures = true)
        {
            this.nodes = nodes;
            this.snap = snap;
            this.figures = figures;
            n = nodes.Count;
            ix = new Dictionary<IFlowNode, int>();
            for (var i = 0; i < n; i++) ix[nodes[i]] = i;
            outs = new List<(int to, string kind)>[n];
            for (var i = 0; i < n; i++)
                outs[i] = Edges(nodes[i]).Where(e => ix.ContainsKey(e.target)).Select(e => (ix[e.target], e.kind)).Distinct().ToList();
            isIf = nodes.Select(x => x is L.IIfNode).ToArray();
            isLoop = nodes.Select(x => x is IForEachNode).ToArray();
            label = nodes.Select(x => LabelWidth(LabelOf(x))).ToArray();
            // Roots: Start, then handlers, then the rest; a depth-first walk from them finds the loop returns.
            roots.AddRange(Enumerable.Range(0, n).OrderBy(i => IsStart(nodes[i]) ? 0 : nodes[i] is IExceptionHandlerNode ? 1 : 2)
                .ThenBy(i => Model.NameOf(nodes[i]) ?? nodes[i].GetType().Name, StringComparer.Ordinal)
                .ThenBy(i => Key(nodes[i]), StringComparer.Ordinal));
            var state = new int[n];
            var post = new List<int>();
            void Dfs(int v)
            {
                state[v] = 1;
                foreach (var (t, _) in outs[v].OrderBy(e => e.kind == "Cycle" ? 1 : 0))
                {
                    if (state[t] == 1) { back.Add((v, t)); continue; }
                    if (state[t] == 0) Dfs(t);
                }
                state[v] = 2;
                post.Add(v);
            }
            foreach (var root in roots) if (state[root] == 0) Dfs(root);
            fwd = new List<(int, string)>[n];
            backOut = new bool[n];
            preds = Enumerable.Range(0, n).Select(_ => new List<int>()).ToArray();
            backFrom = Enumerable.Range(0, n).Select(_ => new List<int>()).ToArray();
            for (var i = 0; i < n; i++)
            {
                fwd[i] = outs[i].Where(e => !back.Contains((i, e.to))).ToList();
                foreach (var (t, _) in fwd[i]) preds[t].Add(i);
                foreach (var (t, _) in outs[i]) if (back.Contains((i, t))) { backFrom[t].Add(i); backOut[i] = true; }
            }
            order = new int[n];
            var topo = Enumerable.Reverse(post).ToList();
            for (var k = 0; k < topo.Count; k++) order[topo[k]] = k;
            reach = new BitArray[n];
            foreach (var v in post)   // successors first
            {
                var r = new BitArray(n);
                foreach (var (t, _) in fwd[v]) { r.Or(reach[t]); r[t] = true; }
                reach[v] = r;
            }
            cell = new (int, int)?[n];
        }

        public int Order(IFlowNode node) => order[ix[node]];

        // Shared Ends far from a path that reaches them: two or more columns or three or more rows away, by cell. With the
        // paths that should get their own End (all far ones but the nearest when none is near).
        public List<(IFlowNode end, List<IFlowNode> far)> FarEnds()
        {
            var result = new List<(IFlowNode, List<IFlowNode>)>();
            for (var j = 0; j < n; j++)
            {
                if (nodes[j] is not L.IEndNode || fwd[j].Count > 0 || backOut[j] || cell[j] is not { } e) continue;
                var ps = preds[j].Distinct().Where(p => cell[p] is not null).ToList();
                if (ps.Count < 2) continue;
                int D(int p) => Math.Abs(cell[p]!.Value.c - e.c) + Math.Abs(cell[p]!.Value.r - e.r);
                bool Far(int p) => Math.Abs(cell[p]!.Value.c - e.c) >= 2 || Math.Abs(cell[p]!.Value.r - e.r) >= 3;
                var far = ps.Where(Far).OrderBy(D).ThenBy(p => order[p]).ToList();
                if (far.Count == 0) continue;
                if (far.Count == ps.Count) far.RemoveAt(0);
                if (far.Count > 0) result.Add((nodes[j], far.Select(p => nodes[p]).ToList()));
            }
            return result;
        }
        public bool IsBack(IFlowNode a, IFlowNode b) => ix.TryGetValue(a, out var i) && ix.TryGetValue(b, out var j) && back.Contains((i, j));

        // The developer's gap between the main flow and the handlers, in columns.
        public int HandlerGap(Steps s)
        {
            var start = roots.FirstOrDefault(i => IsStart(nodes[i]), -1);
            var handler = roots.FirstOrDefault(i => nodes[i] is IExceptionHandlerNode, -1);
            if (start < 0 || handler < 0) return s.HandlerGap;
            var main = Enumerable.Range(0, n).Where(i => i == start || reach[start][i]).ToList();
            var gap = (nodes[handler].HorizontalPosition - main.Max(i => nodes[i].HorizontalPosition)) / s.C;
            return gap < 0.5 ? s.HandlerGap : Math.Clamp((int)Math.Round(gap), 1, 4);
        }

        public void Run(Steps s)
        {
            steps = s;
            foreach (var root in roots)
            {
                if (cell[root] is not null) continue;
                if (occ.Count == 0) Chain(root, 0, 0, Dir.Down, -1, -1);
                else Chain(root, occ.Keys.Max(k => k.c) + s.HandlerGap, 0, Dir.Down, -1, -1);
            }
            Repair();
            var maxCol = occ.Count == 0 ? 0 : occ.Keys.Max(k => k.c);
            colX = new double[maxCol + 1];
            for (var k = 1; k <= maxCol; k++)
            {
                var need = Math.Max(s.C, minGap.GetValueOrDefault(k));
                foreach (var ((c, r), a) in occ)
                    if (c == k - 1 && !reserved.Contains((c, r)) && !reserved.Contains((k, r)) && occ.TryGetValue((k, r), out var b))
                        need = Math.Max(need, Math.Ceiling(((label[a] + label[b]) / 2 + 8) * Px / Grid) * Grid);
                colX[k] = colX[k - 1] + need;
            }
        }

        public (int x, int y) Position(IFlowNode node)
        {
            var i = ix[node];
            var on = fig.TryGetValue(i, out var f);   // a fan node: off the cells, at its offset from the For Each
            var (c, r) = cell[on ? f.anchor : i] ?? (0, 0);
            var x = colX[Math.Min(c, colX.Length - 1)] + (on ? f.dx : 0);
            var y = (r + halfRow.GetValueOrDefault(i)) * steps.R + (on ? f.dy : 0);
            return snap ? (Snap(x, Grid), Snap(y, Grid)) : ((int)Math.Round(x), (int)Math.Round(y));
        }

        // Links that cross, or pass over a node's icon, are rare after the rules above (a loop return from deep in a
        // body, a Switch in a loop). Repair them by moving one end of an offending link to a free cell nearby, while that
        // lowers the count.
        void Repair()
        {
            var links = new List<(int a, int b)>();
            for (var i = 0; i < n; i++)
                foreach (var (t, _) in Edges(nodes[i]).Where(e => ix.ContainsKey(e.target)).Select(e => (ix[e.target], e.kind)).Distinct())
                    if (t != i) links.Add((i, t));
            if (links.Count == 0 || links.Count > 400) return;
            var half = IconPx / 2 * Px;
            (double x, double y) P(int i) => At(i);
            var pinned = fig.Keys.Concat(fig.Values.Select(f => f.anchor)).Concat(shaped).ToHashSet();   // a fan, lobes, a ring stay whole
            bool Cross((double x, double y) a, (double x, double y) b, (double x, double y) c, (double x, double y) d)
            {
                static double Ccw((double x, double y) p, (double x, double y) q, (double x, double y) r) => (r.y - p.y) * (q.x - p.x) - (q.y - p.y) * (r.x - p.x);
                double d1 = Ccw(c, d, a), d2 = Ccw(c, d, b), d3 = Ccw(a, b, c), d4 = Ccw(a, b, d);
                return (d1 > 0) != (d2 > 0) && (d3 > 0) != (d4 > 0) && Math.Abs(d1) > 1e-6 && Math.Abs(d2) > 1e-6 && Math.Abs(d3) > 1e-6 && Math.Abs(d4) > 1e-6;
            }
            bool Over((double x, double y) a, (double x, double y) b, (double x, double y) c)
            {
                double x0 = c.x - half, x1 = c.x + half, y0 = c.y - half, y1 = c.y + half, dx = b.x - a.x, dy = b.y - a.y, t0 = 0, t1 = 1;
                foreach (var (p, q) in new[] { (-dx, a.x - x0), (dx, x1 - a.x), (-dy, a.y - y0), (dy, y1 - a.y) })
                {
                    if (p == 0) { if (q < 0) return false; continue; }
                    var t = q / p;
                    if (p < 0) { if (t > t1) return false; t0 = Math.Max(t0, t); }
                    else { if (t < t0) return false; t1 = Math.Min(t1, t); }
                }
                return t0 < t1;
            }
            (int count, HashSet<int> ends) Defects()
            {
                var count = 0; var ends = new HashSet<int>();
                for (var i = 0; i < links.Count; i++)
                {
                    var (a, b) = links[i];
                    for (var j = i + 1; j < links.Count; j++)
                    {
                        var (c, d) = links[j];
                        if (a == c || a == d || b == c || b == d) continue;
                        if (Cross(P(a), P(b), P(c), P(d))) { count++; ends.UnionWith([a, b, c, d]); }
                    }
                    for (var k = 0; k < n; k++)
                        if (k != a && k != b && cell[k] is not null && Over(P(a), P(b), P(k))) { count++; ends.UnionWith([a, b]); }
                }
                return (count, ends);
            }
            var (bad, offenders) = Defects();
            for (var round = 0; round < 12 && bad > 0; round++)
            {
                (int node, (int c, int r) to, int count, int cost)? best = null;
                foreach (var v in offenders.Where(v => !IsStart(nodes[v]) && cell[v] is not null && !pinned.Contains(v)).OrderBy(v => v))
                {
                    var from = cell[v]!.Value;
                    for (var dc = -1; dc <= 2; dc++)
                        for (var dr = -1; dr <= 2; dr++)
                        {
                            var to = (c: from.c + dc, r: from.r + dr);
                            if ((dc == 0 && dr == 0) || to.c < 0 || to.r < 0 || occ.ContainsKey(to)) continue;
                            occ.Remove(from); occ[to] = v; cell[v] = to;
                            var (count, _) = Defects();
                            occ.Remove(to); occ[from] = v; cell[v] = from;
                            var cost = Math.Abs(dc) + Math.Abs(dr);
                            if (count < bad && (best is null || count < best.Value.count || (count == best.Value.count && cost < best.Value.cost)))
                                best = (v, to, count, cost);
                        }
                }
                if (best is not { } m) break;
                occ.Remove(cell[m.node]!.Value); occ[m.to] = m.node; cell[m.node] = m.to;
                (bad, offenders) = Defects();
            }
        }

        bool Reaches(int a, int b) => b >= 0 && (a == b || reach[a][b]);

        // Nodes of the branch from b up to the join (not counting the join and what follows it), not placed yet.
        int Size(int b, int stop)
        {
            var count = 0;
            for (var i = 0; i < n; i++)
                if ((i == b || reach[b][i]) && !(stop >= 0 && (i == stop || reach[stop][i])) && cell[i] is null) count++;
            return count;
        }

        // A way out of the branch leaves the action or the screen (an End, a destination).
        bool Leaves(int b, int stop)
        {
            for (var i = 0; i < n; i++)
                if ((i == b || reach[b][i]) && !(stop >= 0 && (i == stop || reach[stop][i])) && fwd[i].Count == 0 && !backOut[i]
                    && (ElementPaths.Kind(nodes[i]) is var k && ((nodes[i] is L.IEndNode && k != "UpdateScreen") || k.Contains("Destination") || k.Contains("Redirect") || k.Contains("ExternalSite"))))
                    return true;
            return false;
        }

        // The developer's side branch of an If (an edit keeps it when the rules cannot tell): If -> its target on the right.
        readonly Dictionary<int, int> prefer = new();
        public void Prefer(IFlowNode @if, IFlowNode target) { if (ix.TryGetValue(@if, out var a) && ix.TryGetValue(target, out var b)) prefer[a] = b; }

        // Every way out of the branch is a Raise (an error exit).
        bool RaisesOnly(int b, int stop)
        {
            var any = false;
            for (var i = 0; i < n; i++)
                if ((i == b || reach[b][i]) && !(stop >= 0 && (i == stop || reach[stop][i])) && fwd[i].Count == 0 && !backOut[i])
                {
                    if (nodes[i] is not L.IRaiseExceptionNode) return false;
                    any = true;
                }
            return any;
        }

        // The first node every branch reaches.
        int Join(IEnumerable<int> branches)
        {
            BitArray? common = null;
            foreach (var b in branches)
            {
                var r = new BitArray(reach[b]) { [b] = true };
                common = common is null ? r : common.And(r);
            }
            var best = -1;
            if (common is null) return -1;
            for (var i = 0; i < n; i++) if (common[i] && (best < 0 || order[i] < order[best])) best = i;
            return best;
        }

        (int c, int r) Put(int i, int c, int r, Dir dir, int from)
        {
            work++;
            // An If or a For Each going down needs its row free to the right, for its side branch or loop body.
            var wide = dir == Dir.Down && ((isIf[i] && fwd[i].Count == 2) || isLoop[i]);
            if (strict)
            {
                if (wide) while (occ.ContainsKey((c + 1, r)) && !occ.ContainsKey((c, r))) r++;
                if (occ.ContainsKey((c, r)) || Blocked(from, c, r)) failed = true;
                else occ[(c, r)] = i;
                cell[i] = (c, r);
                journal.Add(i);
                return (c, r);
            }
            while (occ.ContainsKey((c, r)) || (wide && occ.ContainsKey((c + 1, r)))) { if (dir == Dir.Down) r++; else c++; }
            cell[i] = (c, r);
            occ[(c, r)] = i;
            journal.Add(i);
            return (c, r);
        }

        bool Blocked(int from, int c, int r)
        {
            if (from < 0 || cell[from] is not { } f) return false;
            if (f.r == r) { for (var x = Math.Min(f.c, c) + 1; x < Math.Max(f.c, c); x++) if (occ.ContainsKey((x, r))) return true; }
            else if (f.c == c) { for (var y = Math.Min(f.r, r) + 1; y < Math.Max(f.r, r); y++) if (occ.ContainsKey((c, y))) return true; }
            return false;
        }

        void Undo(int mark)
        {
            for (var k = journal.Count - 1; k >= mark; k--)
            {
                var i = journal[k];
                if (cell[i] is { } p && occ.TryGetValue(p, out var o) && o == i) occ.Remove(p);
                cell[i] = null;
            }
            journal.RemoveRange(mark, journal.Count - mark);
        }

        // Runs a placement in strict mode (no cell taken twice, no straight link through a node); undoes it when it fails.
        bool Try(Action place)
        {
            var (s, f) = (strict, failed);
            strict = true; failed = false;
            var mark = journal.Count;
            place();
            var ok = !failed;
            if (!ok) Undo(mark);
            (strict, failed) = (s, f);
            return ok;
        }

        // Places a branch at the first column from `col` where it fits.
        int Fit(int col, Action<int> place)
        {
            for (var cc = col; cc < col + 40 && work < 200000; cc++)
                if (Try(() => place(cc))) return cc;
            place(col);   // nothing fits: the first column, nodes stepping past taken cells
            return col;
        }

        void Chain(int i, int c, int r, Dir dir, int stop, int from)
        {
            while (i >= 0 && i != stop && cell[i] is null)
            {
                if (strict && failed) return;
                (c, r) = Put(i, c, r, dir, from);
                // The loop's next node goes straight down from the For Each: its link must not run through a node.
                if (isLoop[i]) { var loop = i; (i, c, r) = Loop(i, c, r, stop); dir = Dir.Down; from = cell[loop] is { } lc && lc.c == c ? loop : -1; continue; }
                var outs = fwd[i];
                if (outs.Count == 0) return;
                if (outs.Count >= 2)
                {
                    (i, c, r) = isIf[i] && outs.Count == 2 ? If(i, c, r, dir, stop) : Fan(i, c, r, stop);
                    dir = Dir.Down; from = -1;
                    continue;
                }
                // The other branch returns into a loop: go on down; but a short plain path to an End or Raise runs right
                // along the If's row (the owner's pick: a loop body's exit path laid along the For Each's row).
                if (isIf[i]) dir = ExitRow(i, outs[0].to) ? Dir.Right : Dir.Down;
                from = i;
                i = outs[0].to;
                (c, r) = dir == Dir.Down ? (c, r + 1) : (c + 1, r);
            }
        }

        (int next, int c, int r) If(int i, int c, int r, Dir dir, int stop)
        {
            var t = fwd[i].FirstOrDefault(e => e.kind == "True", fwd[i][0]).to;
            var f = fwd[i].First(e => e.to != t).to;
            if (Checks(i, t, f, c, r, stop)) return (-1, 0, 0);
            var join = Join([t, f]);
            var to = join >= 0 ? join : stop;
            bool Exit(int b) => to < 0 || !Reaches(b, to);
            bool et = Exit(t), ef = Exit(f);
            int side;
            if (et != ef) side = et ? t : f;                                       // the branch that exits
            else if (!et && t != to && f != to && Plain(t, to) != Plain(f, to) && (Plain(t, to) ? f : t) is var other
                     && Size(other, to) > HorizontalMax && !isIf[other] && !preds[i].Any(p => isIf[p]))
                side = other;   // a plain chain that rejoins stays on the trunk; the long branch with logic goes aside (not in a run of checks)
            else if (!et) side = t == to ? f : f == to ? t : Size(t, to) <= Size(f, to) ? t : f;   // the body; the shorter body
            else
            {
                // Both end (human flows: the error branch right 18 of 18, else the shorter one right 25 of 25; of equal
                // ones, the branch that stays (no End or destination) right 1 of 1, else True right 4 of 4): the one
                // that only raises; else the shorter; else the one that does not leave; else the developer's side (an
                // edit); else True.
                bool rt = RaisesOnly(t, to), rf = RaisesOnly(f, to);
                int st = Size(t, to), sf = Size(f, to);
                bool lt = Leaves(t, to), lf = Leaves(f, to);
                side = rt != rf ? (rt ? t : f) : st != sf ? (st < sf ? t : f) : lt != lf ? (lt ? f : t)
                    : prefer.TryGetValue(i, out var p) && (p == t || p == f) ? p : t;
            }
            var cont = side == t ? f : t;
            if (cont != to && cell[cont] is null) Chain(cont, c, r + 1, Dir.Down, to, i);
            if (side != to && cell[side] is null)
            {
                // Two bodies that rejoin run side by side, each down its column; else a short side branch runs right on
                // the If's row and a long one turns down.
                var parallel = !et && !ef && t != to && f != to;
                var d = !parallel && Size(side, to) <= HorizontalMax ? Dir.Right : Dir.Down;
                Fit(c + 1, cc => Chain(side, cc, r, d, to, i));
            }
            if (join < 0 || join == stop || cell[join] is not null) return (-1, 0, 0);
            if (MiddleEnd(join, c)) return (-1, 0, 0);
            return (join, c, JoinRow(join, c, r + 1));
        }

        // A plain chain from b to the join: every node leads on to one node only and only the node before it leads to it,
        // none decides or loops.
        bool Plain(int b, int to)
        {
            for (var x = b; ; x = fwd[x][0].to)
            {
                if (x == to) return true;
                if (cell[x] is not null || isIf[x] || isLoop[x] || outs[x].Count != 1 || fwd[x].Count != 1 || preds[x].Distinct().Count() != 1) return false;
            }
        }

        // A short plain path to an End or Raise (up to HorizontalMax nodes); null when the path from b is not that.
        List<int>? EndPath(int b, int max)
        {
            var line = new List<int>();
            for (var x = b; line.Count < max; x = fwd[x][0].to)
            {
                if (cell[x] is not null || isIf[x] || isLoop[x] || outs[x].Count > 1 || backOut[x] || preds[x].Distinct().Count() != 1) return null;
                line.Add(x);
                if (fwd[x].Count == 0) return nodes[x] is L.IEndNode or L.IRaiseExceptionNode ? line : null;
            }
            return null;
        }

        // An If in a loop body whose other branch returns to the loop, and whose branch on is a short plain path to an End
        // or Raise: that path runs right along the If's row.
        bool ExitRow(int i, int on) => outs[i].Count == 2 && outs[i].Any(e => back.Contains((i, e.to))) && EndPath(on, HorizontalMax) is not null;

        // An End (or Raise) that branches from three side-by-side columns reach, one in each: it sits in the middle column
        // under the middle branch, the other two level with it on either side (they move down their columns when nothing
        // is below them there and each only leads to it).
        bool MiddleEnd(int j, int c)
        {
            if (nodes[j] is not (L.IEndNode or L.IRaiseExceptionNode) || fwd[j].Count > 0 || backOut[j]) return false;
            var ps = preds[j].Distinct().ToList();
            if (ps.Count != 3 || ps.Any(p => cell[p] is null || fig.ContainsKey(p) || halfRow.ContainsKey(p))) return false;
            if (ps.Select(p => cell[p]!.Value.c).Distinct().Count() != 3) return false;
            var byCol = ps.ToDictionary(p => cell[p]!.Value.c);
            if (byCol.Count != 3 || !byCol.TryGetValue(c, out var value) || !byCol.ContainsKey(c + 1) || !byCol.ContainsKey(c + 2)) return false;
            var m = cell[byCol[c + 1]]!.Value;
            var row = Math.Max(m.r + 1, Math.Max(cell[value]!.Value.r, cell[byCol[c + 2]]!.Value.r));
            for (var rr = m.r + 1; rr <= row; rr++) if (occ.ContainsKey((c + 1, rr))) return false;
            foreach (var p in new[] { value, byCol[c + 2] })
            {
                var (pc, pr) = cell[p]!.Value;
                if (pr == row) continue;
                if (outs[p].Count != 1 || isIf[p] || isLoop[p] || preds[p].Any(q => cell[q] is not { } qc || qc.c != pc || qc.r >= pr)) return false;
                if (occ.Keys.Any(k => k.c == pc && k.r > pr)) return false;
            }
            foreach (var p in new[] { value, byCol[c + 2] })
            {
                var at = cell[p]!.Value;
                if (at.r == row) continue;
                occ.Remove(at); occ[(at.c, row)] = p; cell[p] = (at.c, row);
            }
            occ[(c + 1, row)] = j; cell[j] = (c + 1, row); journal.Add(j);
            return true;
        }

        // Checks that fail into one shared exit (a Raise or an End that only they lead to): the checks run straight down
        // the main column, the exit sits right of them on the middle check's row, and each check's failure links right to
        // it (a short line up, across or down; no line spans more than half the checks). Without this rule the shared
        // exit is a join: the path that goes on steps a column right at each check (a staircase).
        readonly Dictionary<int, int> sharedExits = new();   // exit -> the first check

        bool Checks(int i, int t, int f, int c, int r, int stop)
        {
            bool Terminal(int x) => fwd[x].Count == 0 && !backOut[x] && nodes[x] is L.IRaiseExceptionNode or L.IEndNode;
            bool Later(int x) => sharedExits.TryGetValue(x, out var head) && head != i;
            var exit = Later(t) ? t : Later(f) ? f : -1;
            if (exit >= 0)
            {
                // A later check of a chain: its failure goes to the exit placed by the first; the flow goes on down.
                var next = exit == t ? f : t;
                if (cell[next] is null && next != stop) Chain(next, c, r + 1, Dir.Down, stop, i);
                return true;
            }
            foreach (var x in new[] { f, t })
            {
                if (!Terminal(x) || cell[x] is not null) continue;
                var checks = new List<int> { i };
                var cur = x == t ? f : t;
                for (var k = 0; k < n && cur >= 0 && cur != stop && cell[cur] is null; k++)
                {
                    if (isIf[cur] && fwd[cur].Count == 2 && fwd[cur].Any(e => e.to == x)) { checks.Add(cur); cur = fwd[cur].First(e => e.to != x).to; }
                    else if (!isIf[cur] && !isLoop[cur] && fwd[cur].Count == 1) cur = fwd[cur][0].to;
                    else break;
                }
                if (checks.Count < 2 || !preds[x].All(checks.Contains)) continue;
                sharedExits[x] = i;
                var first = x == t ? f : t;
                if (cell[first] is null && first != stop) Chain(first, c, r + 1, Dir.Down, stop, i);
                var rows = checks.Where(k => cell[k] is { } p && p.c == c).Select(k => cell[k]!.Value.r).OrderBy(v => v).ToList();
                var row = rows.Count > 0 ? rows[(rows.Count - 1) / 2] : r;
                // The free cell right of the checks nearest that row (a check's own side cell is kept free when it can be).
                var spot = Enumerable.Range(0, 2 * rows.Count + 2).Select(d => row + (d % 2 == 0 ? d / 2 : -(d + 1) / 2))
                    .Where(rr => rr >= 0 && !occ.ContainsKey((c + 1, rr))).DefaultIfEmpty(row).First();
                Put(x, c + 1, spot, Dir.Right, -1);
                return true;
            }
            return false;
        }

        // A Switch (or a process decision): the branches side by side on the next row, the join below them.
        (int next, int c, int r) Fan(int i, int c, int r, int stop)
        {
            var targets = fwd[i].Select(e => e.to).Distinct().ToList();
            var join = Join(targets);
            var to = join >= 0 ? join : stop;
            if (join < 0 && Comb(i, c, r)) return (-1, 0, 0);
            var col = c;
            foreach (var b in targets)
            {
                if (b == to || cell[b] is not null) continue;
                var mark = journal.Count;
                Fit(col, cc => Chain(b, cc, r + 1, Dir.Down, to, i));
                col = Math.Max(col, journal.Skip(mark).Where(k => cell[k] is not null).Select(k => cell[k]!.Value.c).DefaultIfEmpty(col).Max()) + 1;
            }
            if (join < 0 || join == stop || cell[join] is not null) return (-1, 0, 0);
            return (join, c, JoinRow(join, c, r + 1));
        }

        (int next, int c, int r) Loop(int i, int c, int r, int stop)
        {
            var body = fwd[i].Where(e => e.kind == "Cycle").Select(e => e.to).FirstOrDefault(-1);
            var next = fwd[i].Where(e => e.to != body).Select(e => e.to).FirstOrDefault(-1);
            var to = next >= 0 ? next : stop;
            var fanned = body >= 0 && body != to && cell[body] is null && Spread(i, body, c, r);
            if (!fanned && body >= 0 && body != to && cell[body] is null && (Lobes(i, body, ref c, ref r) || HalfRing(i, body, ref c, ref r))) { }
            else if (!fanned && body >= 0 && body != to && cell[body] is null)
            {
                // A short straight body: right on the For Each row, then back along the next row (a snake); else down
                // the side column.
                var line = new List<int> { body };
                while (line.Count <= 4 && fwd[line[^1]].Count == 1 && !isLoop[line[^1]] && fwd[line[^1]][0].to != to) line.Add(fwd[line[^1]][0].to);
                var straight = line.Count is >= 3 and <= 4 && fwd[line[^1]].Count == 0 && back.Contains((line[^1], i)) && line.All(x => !isLoop[x] && fwd[x].Count <= 1);
                if (straight)
                    Fit(c + 1, cc =>
                    {
                        var top = (line.Count + 1) / 2;
                        for (var k = 0; k < line.Count; k++)
                            Put(line[k], k < top ? cc + k : cc + top - 1 - (k - top), k < top ? r : r + 1, Dir.Right, k == 0 ? i : line[k - 1]);
                    });
                else Fit(c + 1, cc => Chain(body, cc, r, Dir.Down, to, i));
            }
            var row = r + 1;
            // After a fan the flow goes on right below the For Each: the returns come in from the right.
            if (!fanned) foreach (var p in backFrom[i]) if (cell[p] is { } pc) row = Math.Max(row, pc.r);
            if (next < 0 || next == stop || cell[next] is not null) return (-1, 0, 0);
            while (occ.ContainsKey((c, row))) row++;
            return (next, c, row);
        }

        // Nodes drawn half a row off their cell (a half-height ring): the row offset, in rows.
        readonly Dictionary<int, double> halfRow = new();
        // Nodes the shapes below place as a whole: Repair leaves them where they are.
        readonly HashSet<int> shaped = new();

        void Set(int k, int c, int r)
        {
            occ[(c, r)] = k; cell[k] = (c, r); journal.Add(k); shaped.Add(k);
        }

        // Moves a For Each just placed down its column, a row at a time, until `free` holds (at most `rows` times);
        // false (and the For Each back where it was) when it does not. The cell below must be free each time.
        bool Lower(int f, ref int r, int c, int rows, Func<int, bool> free)
        {
            var r0 = r;
            for (var k = 0; ; k++)
            {
                if (free(r)) break;
                if (k == rows || occ.ContainsKey((c, r + 1)) || occ.ContainsKey((c + 1, r + 1))) { Move(f, c, r, r0); r = r0; return false; }
                Move(f, c, r, r + 1); r++;
            }
            return true;
        }

        // A node on the row, between the columns, with a way on not placed yet (an If above the For Each whose side branch
        // comes later): the row is kept for it.
        bool Waiting(int f, int row, int c0, int c1)
        {
            for (var cc = c0; cc <= c1; cc++)
                if (occ.TryGetValue((cc, row), out var k) && !reserved.Contains((cc, row)) && fwd[k].Any(e => e.to != f && cell[e.to] is null)) return true;
            return false;
        }

        void Move(int f, int c, int from, int to)
        {
            if (from == to) return;
            if (occ.TryGetValue((c, from), out var o) && o == f) occ.Remove((c, from));
            occ[(c, to)] = f; cell[f] = (c, to);
        }

        // A loop body that starts with a decision (If, or Switch) with exactly two branches that hold nodes, each returning
        // to the For Each (any other branch goes straight back): the lobes. The decision sits on the For Each's row, as far
        // right as the longer branch is long; its first branch (True, the first case) runs from straight above it back
        // left along the row above, its second from straight below it along the row below, each last node returning to the
        // For Each. The first node of a branch may be an If whose other way is a short path to an End or Raise: that path
        // runs right on its row. When the row above is taken, the For Each moves down (up to two rows).
        bool Lobes(int f, int d, ref int c, ref int r)
        {
            if (!(isIf[d] && fwd[d].Count == 2) && nodes[d] is not L.ISwitchNode) return false;
            if (preds[d].Distinct().Count() != 1 || outs[d].Any(e => back.Contains((d, e.to)) && e.to != f)) return false;
            var heads = fwd[d].Select(e => e.to).Distinct().ToList();
            if (isIf[d])
            {
                var t = fwd[d].FirstOrDefault(e => e.kind == "True", fwd[d][0]).to;
                heads = [t, fwd[d].FirstOrDefault(e => e.to != t, fwd[d][0]).to];
            }
            if (heads.Count != 2 || heads[0] == heads[1]) return false;
            var paths = new List<(List<int> path, List<int> exit)>();
            foreach (var h in heads)
            {
                if (LobePath(h, f) is not { } p) return false;
                paths.Add(p);
            }
            var len = Math.Max(paths[0].path.Count, paths[1].path.Count);
            var c0 = c;
            var cells = new List<(int k, int c, int r)>();
            List<(int k, int c, int r)> Want(int row)
            {
                var w = new List<(int k, int c, int r)> { (d, c0 + len, row) };
                for (var s = 0; s < 2; s++)
                {
                    var rr = row + (s == 0 ? -1 : 1);
                    var (path, exit) = paths[s];
                    for (var j = 0; j < path.Count; j++) w.Add((path[j], c0 + len - j, rr));
                    for (var j = 0; j < exit.Count; j++) w.Add((exit[j], c0 + len + 1 + j, rr));
                }
                return w;
            }
            var right = c0 + len + 1 + Math.Max(paths[0].exit.Count, paths[1].exit.Count);
            bool Free(int row) => row >= 1 && Want(row).All(w => !occ.ContainsKey((w.c, w.r)))
                && Enumerable.Range(c0 + 1, len - 1).All(cc => !occ.ContainsKey((cc, row))) && !Waiting(f, row - 1, c0, right);
            if (!Lower(f, ref r, c, 2, Free)) return false;
            foreach (var (k, wc, wr) in Want(r)) Set(k, wc, wr);
            shaped.Add(f);
            return true;
        }

        // A lobe: from h, nodes that each lead on to one node (the first may be an If with a short way out to an End or
        // Raise), up to the last, which returns to the For Each f; null when the branch is not that.
        (List<int> path, List<int> exit)? LobePath(int h, int f)
        {
            var path = new List<int>();
            var exit = new List<int>();
            for (var x = h; path.Count < 3;)
            {
                if (cell[x] is not null || isLoop[x] || nodes[x] is L.ISwitchNode || preds[x].Distinct().Count() != 1) return null;
                path.Add(x);
                var on = fwd[x].Select(e => e.to).Distinct().ToList();
                if (isIf[x])
                {
                    if (path.Count > 1) return null;
                    var way = on.Select(t => EndPath(t, 2)).FirstOrDefault(p => p is not null);
                    if (way is null) return null;
                    exit = way;
                    on = on.Where(t => t != way[0]).ToList();
                    if (on.Count == 0) return back.Contains((x, f)) && outs[x].Count == 2 ? (path, exit) : null;
                    if (on.Count != 1) return null;
                }
                else if (outs[x].Count != 1) return null;
                if (on.Count == 0) return back.Contains((x, f)) ? (path, exit) : null;
                x = on[0];
            }
            return null;
        }

        // A two-node body of a For Each that several paths join: a half-height ring, the first node half a row above the
        // For Each's row, the second half a row below, both one column right (the cells above, beside and below kept free).
        bool HalfRing(int f, int a, ref int c, ref int r)
        {
            if (preds[f].Distinct().Count() < 2) return false;
            if (isIf[a] || isLoop[a] || nodes[a] is L.ISwitchNode || outs[a].Count != 1 || fwd[a].Count != 1 || preds[a].Distinct().Count() != 1) return false;
            var b = fwd[a][0].to;
            if (cell[b] is not null || isIf[b] || isLoop[b] || nodes[b] is L.ISwitchNode || outs[b].Count != 1 || fwd[b].Count != 0
                || !back.Contains((b, f)) || preds[b].Distinct().Count() != 1) return false;
            var cc = c;
            bool Free(int row) => row >= 1 && !occ.ContainsKey((cc + 1, row - 1)) && !occ.ContainsKey((cc + 1, row)) && !occ.ContainsKey((cc + 1, row + 1))
                && !Waiting(f, row - 1, cc, cc + 1);
            if (!Lower(f, ref r, c, 3, Free)) return false;
            Set(a, c + 1, r - 1); halfRow[a] = 0.5;
            Set(b, c + 1, r + 1); halfRow[b] = -0.5;
            occ[(c + 1, r)] = f; reserved.Add((c + 1, r));
            shaped.Add(f);
            return true;
        }

        // A big Switch's branch as a straight line: from b on, each node has one way on and only its predecessor leads to
        // it; null when the branch is not that.
        List<int>? Line(int b)
        {
            var line = new List<int>();
            for (var x = b; line.Count < 16; x = fwd[x][0].to)
            {
                if (cell[x] is not null || isIf[x] || isLoop[x] || outs[x].Count > 1 || preds[x].Distinct().Count() != 1) return null;
                line.Add(x);
                if (fwd[x].Count == 0) return line;
            }
            return null;
        }

        bool Big(int s) => figures && !strict && nodes[s] is L.ISwitchNode && outs[s].Count(e => e.kind != "Otherwise") >= FigureCases;

        // The fan: a Switch in a loop whose branches are straight lines that each return to the For Each. The Switch sits
        // on the For Each's row, X grid steps right of it; its branches run outward from it on an arc that opens toward
        // the For Each, the first node of each at radius r1, each next one a row step further out, and each branch's
        // last node returns to the For Each from the right. So a return never crosses a Switch-to-case line (with the
        // arc opening away from the For Each, as first drawn, every return from an inner branch crosses them). With an
        // odd count the slot on the axis stays empty, so the For Each-Switch line runs through no node. The arc's span,
        // the room between first nodes and X are chosen by the drawing they give (overlaps, lines through nodes,
        // crossings, then the narrowest); the flow goes on below the For Each.
        bool Spread(int f, int s, int c, int r)
        {
            if (!Big(s)) return false;
            if (outs[s].Any(e => back.Contains((s, e.to)) && e.to != f)) return false;
            var lines = new List<List<int>>();
            foreach (var b in fwd[s].Select(e => e.to).Distinct())
            {
                if (Line(b) is not { } line || !back.Contains((line[^1], f))) return false;
                lines.Add(line);
            }
            if (lines.Count < 2) return false;
            // In grid steps from the For Each: what is placed already (and the next node, right below), its links.
            var fx = (c * steps.Col, r * steps.Row);
            var others = new List<(double x, double y, double w)>();
            var otherAt = new Dictionary<int, int>();
            for (var k = 0; k < n; k++)
                if (cell[k] is not null && k != f)
                {
                    var (ax, ay) = At(k);
                    otherAt[k] = others.Count;
                    others.Add((ax / Grid - fx.Item1, ay / Grid - fx.Item2, label[k] * Px / Grid));
                }
            var nextOn = fwd[f].Where(e => e.kind != "Cycle").Select(e => e.to).FirstOrDefault(-1);
            if (nextOn >= 0 && cell[nextOn] is null) others.Add((0, steps.Row, label[nextOn] * Px / Grid));
            var fixedLinks = new List<((double, double) a, (double, double) b)>();
            foreach (var (a, ia) in otherAt)
                foreach (var (t, _) in outs[a])
                    if (otherAt.TryGetValue(t, out var it)) fixedLinks.Add(((others[ia].x, others[ia].y), (others[it].x, others[it].y)));
            if (nextOn >= 0 && cell[nextOn] is null) fixedLinks.Add(((0, 0), (0, steps.Row)));
            var aboveF = preds[f].Where(p => otherAt.ContainsKey(p)).Select(p => others[otherAt[p]]).ToList();
            foreach (var p in aboveF) fixedLinks.Add(((p.x, p.y), (0, 0)));
            var otherwise = outs[s].Any(e => e.to == f);

            ((int sc, int thr, int crs, double size) score, double x, List<(int k, double x, double y)> at)? best = null;
            foreach (var span in new[] { 150.0, 120, 180 })
                foreach (var chord in new[] { 5.0, 6 })
                {
                    var m = lines.Count + lines.Count % 2;
                    var step = span / (m - 1);
                    var angles = Enumerable.Range(0, m).Select(k => (-span / 2 + k * step) * Math.PI / 180).ToList();
                    if (lines.Count % 2 == 1) angles.RemoveAt(m / 2);
                    // Neighbouring first nodes at least `chord` grid steps apart, and no nearer the Switch than a column step.
                    var r1 = Math.Max(steps.Col, chord / (2 * Math.Sin(step / 2 * Math.PI / 180)));
                    var rT = r1 + (lines.Max(l => l.Count) - 1) * steps.Row;
                    for (var X = Math.Ceiling(rT + 4); X <= Math.Ceiling(rT) + 24; X++)
                    {
                        var at = new List<(int k, double x, double y)>();
                        for (var b = 0; b < lines.Count; b++)
                            for (var j = 0; j < lines[b].Count; j++)
                            {
                                var radius = r1 + j * steps.Row;
                                at.Add((lines[b][j], Math.Round(X - radius * Math.Cos(angles[b])), Math.Round(radius * Math.Sin(angles[b]))));
                            }
                        var score = Score(f, s, X, lines, at, others, fixedLinks, otherwise);
                        var key = (score.sc, score.thr, score.crs, X + span / 1000);
                        if (best is null || key.CompareTo(best.Value.score) < 0) best = (key, X, at);
                    }
                }
            if (best is not { } pick || pick.score.sc > 0) return false;
            // The cells the fan covers, its labels too, must be free; they are kept free for what is placed later.
            var half = pick.at.Max(p => label[p.k]) * Px / Grid / 2;
            int c1 = c + (int)Math.Ceiling((pick.x + half) / steps.Col);
            int r0 = r + (int)Math.Floor(pick.at.Min(p => p.y) / steps.Row), r9 = r + (int)Math.Ceiling(pick.at.Max(p => p.y) / steps.Row);
            var box = new List<(int c, int r)>();
            for (var cc = c + 1; cc <= c1; cc++) for (var rr = r0; rr <= r9; rr++) box.Add((cc, rr));
            if (box.Any(occ.ContainsKey)) return false;
            foreach (var p in box) { occ[p] = f; reserved.Add(p); }
            foreach (var (k, x, y) in pick.at.Prepend((s, pick.x, 0)))
            {
                cell[k] = (c + (int)Math.Round(x / steps.Col), r + (int)Math.Round(y / steps.Row));
                fig[k] = (f, x * Grid, y * Grid);
                journal.Add(k);
            }
            return true;
        }

        // A fan drawing's faults, in grid steps from the For Each: Switch-to-case lines crossed by a return, and node or
        // label overlaps (sc); lines through a node (thr); crossings (crs).
        (int sc, int thr, int crs) Score(int f, int s, double X, List<List<int>> lines, List<(int k, double x, double y)> at,
            List<(double x, double y, double w)> others, List<((double, double) a, (double, double) b)> fixedLinks, bool otherwise)
        {
            var pos = at.ToDictionary(p => p.k, p => (p.x, p.y));
            pos[f] = (0, 0); pos[s] = (X, 0);
            var links = new List<((double, double) a, (double, double) b, int kind)>();   // 1 case, 2 return, 0 other
            links.Add((pos[f], pos[s], 0));
            if (otherwise) links.Add((pos[s], pos[f], 0));
            foreach (var line in lines)
            {
                links.Add((pos[s], pos[line[0]], 1));
                for (var j = 1; j < line.Count; j++) links.Add((pos[line[j - 1]], pos[line[j]], 0));
                links.Add((pos[line[^1]], pos[f], 2));
            }
            var boxes = new List<((double, double, double, double) icon, (double, double, double, double) label, bool fan)>();
            const double ih = 255 / Grid, l0 = 300 / Grid, l1 = 690 / Grid;
            foreach (var (k, (x, y)) in pos)
            {
                var w = label[k] * Px / Grid / 2;
                boxes.Add(((x - ih, y - ih, x + ih, y + ih), (x - w, y + l0, x + w, y + l1), k != f));
            }
            foreach (var o in others) boxes.Add(((o.x - ih, o.y - ih, o.x + ih, o.y + ih), (o.x - o.w / 2, o.y + l0, o.x + o.w / 2, o.y + l1), false));
            int sc = 0, thr = 0, crs = 0;
            static bool Same((double, double) p, (double, double) q) => Math.Abs(p.Item1 - q.Item1) < 1e-9 && Math.Abs(p.Item2 - q.Item2) < 1e-9;
            var all = links.Select(l => (l.a, l.b, l.kind, fan: true)).Concat(fixedLinks.Select(l => (l.a, l.b, kind: 0, fan: false))).ToList();
            for (var i = 0; i < all.Count; i++)
            {
                for (var j = i + 1; j < all.Count; j++)
                {
                    var (p, q) = (all[i], all[j]);
                    if (!p.fan && !q.fan) continue;
                    if (Same(p.a, q.a) || Same(p.a, q.b) || Same(p.b, q.a) || Same(p.b, q.b)) continue;
                    if (!Crosses(p.a, p.b, q.a, q.b)) continue;
                    crs++;
                    if (p.kind + q.kind == 3 && p.kind != q.kind) sc++;
                }
                foreach (var bx in boxes)
                {
                    if (!all[i].fan && !bx.fan) continue;
                    var cx = (bx.icon.Item1 + bx.icon.Item3) / 2; var cy = (bx.icon.Item2 + bx.icon.Item4) / 2;
                    if (Same(all[i].a, (cx, cy)) || Same(all[i].b, (cx, cy))) continue;
                    if (Passes(all[i].a, all[i].b, bx.icon)) thr++;
                }
            }
            for (var i = 0; i < boxes.Count; i++)
                for (var j = i + 1; j < boxes.Count; j++)
                {
                    if (!boxes[i].fan && !boxes[j].fan) continue;
                    var (a, b) = (boxes[i], boxes[j]);
                    double ax = (a.icon.Item1 + a.icon.Item3) / 2, ay = (a.icon.Item2 + a.icon.Item4) / 2, bx = (b.icon.Item1 + b.icon.Item3) / 2, by = (b.icon.Item2 + b.icon.Item4) / 2;
                    if ((Math.Abs(ax - bx) < NodeWidth / Grid && Math.Abs(ay - by) < NodeHeight / Grid)
                        || Hit(a.label, b.label) || Hit(a.label, b.icon) || Hit(a.icon, b.label)) sc++;
                }
            return (sc, thr, crs);
        }

        static bool Crosses((double x, double y) a, (double x, double y) b, (double x, double y) c, (double x, double y) d)
        {
            static double Ccw((double x, double y) p, (double x, double y) q, (double x, double y) r) => (r.y - p.y) * (q.x - p.x) - (q.y - p.y) * (r.x - p.x);
            double d1 = Ccw(c, d, a), d2 = Ccw(c, d, b), d3 = Ccw(a, b, c), d4 = Ccw(a, b, d);
            return (d1 > 0) != (d2 > 0) && (d3 > 0) != (d4 > 0) && Math.Abs(d1) > 1e-6 && Math.Abs(d2) > 1e-6 && Math.Abs(d3) > 1e-6 && Math.Abs(d4) > 1e-6;
        }

        // A straight line through a box (Liang-Barsky).
        static bool Passes((double x, double y) a, (double x, double y) b, (double x0, double y0, double x1, double y1) box)
        {
            double dx = b.x - a.x, dy = b.y - a.y, t0 = 0, t1 = 1;
            foreach (var (p, q) in new[] { (-dx, a.x - box.x0), (dx, box.x1 - a.x), (-dy, a.y - box.y0), (dy, box.y1 - a.y) })
            {
                if (p == 0) { if (q < 0) return false; continue; }
                var t = q / p;
                if (p < 0) { if (t > t1) return false; t0 = Math.Max(t0, t); }
                else { if (t < t0) return false; t1 = Math.Min(t1, t); }
            }
            return t0 < t1;
        }

        // A node's place in model units on the plain cell grid (no column widening), for the drawing checks.
        (double x, double y) At(int i)
        {
            var on = fig.TryGetValue(i, out var f);
            return cell[on ? f.anchor : i] is { } p ? (p.c * steps.C + (on ? f.dx : 0), (p.r + halfRow.GetValueOrDefault(i)) * steps.R + (on ? f.dy : 0)) : (0, 0);
        }

        // The comb: a Switch whose branches are straight lines that each end (End or Raise). One row per branch, in case
        // order, each running right with its steps in columns; the Switch at the left on the middle row, right of the node
        // before it when that node leads only to it (a flow that begins with the Switch: Start, Switch, the rows).
        bool Comb(int s, int c, int r)
        {
            if (!Big(s)) return false;
            var lines = new List<List<int>>();
            foreach (var b in fwd[s].Select(e => e.to).Distinct())
            {
                if (Line(b) is not { } line || backOut[line[^1]] || nodes[line[^1]] is not (L.IEndNode or L.IRaiseExceptionNode)) return false;
                lines.Add(line);
            }
            if (lines.Count < 2) return false;
            var (sc, sr) = (c, r);
            var before = preds[s].Distinct().ToList();
            if (before.Count == 1 && cell[before[0]] == (c, r - 1) && outs[before[0]].Count == 1 && !occ.ContainsKey((c + 1, r - 1)))
                (sc, sr) = (c + 1, r - 1);
            var mid = (lines.Count - 1) / 2;
            var want = new List<(int k, int c, int r)>();
            for (var b = 0; b < lines.Count; b++)
                for (var j = 0; j < lines[b].Count; j++) want.Add((lines[b][j], sc + 1 + j, sr + b - mid));
            if (want.Any(w => occ.ContainsKey((w.c, w.r)))) return false;
            if ((sc, sr) != (c, r)) { occ.Remove((c, r)); cell[s] = (sc, sr); occ[(sc, sr)] = s; }
            foreach (var (k, wc, wr) in want) Put(k, wc, wr, Dir.Right, -1);
            CaseRoom(s, sc, sr, lines.Select(l => l[0]).ToList(), mid);
            return true;
        }

        // The least room between a column and the one before it (model units), where labels on connectors need it.
        readonly Dictionary<int, double> minGap = new();

        // The comb's case conditions are shown on the Switch-to-case connectors, at their middle, on one line, in the
        // label font. The first case column moves right (in grid steps) until no condition text touches a node, a node's
        // label or another condition: a long condition on a steep diagonal would sit over the row next to it.
        void CaseRoom(int s, int sc, int sr, List<int> firsts, int mid)
        {
            var text = CaseTexts(nodes[s]);
            const double ih = IconPx / 2 * Px, l0 = IconPx / 2 * Px + 3 * Px, l1 = IconPx / 2 * Px + (3 + 13 * 2) * Px;
            (double, double, double, double) Icon(double x, double y) => (x - ih, y - ih, x + ih, y + ih);
            (double, double, double, double) Label(int k, double x, double y) => (x - label[k] * Px / 2, y + l0, x + label[k] * Px / 2, y + l1);
            // What sits left of the case column on the comb's rows (the Switch, the node before it), at the plain steps.
            var fixedBoxes = new List<(double, double, double, double)>();
            int top = sr - mid - 1, bottom = sr + firsts.Count - mid;
            foreach (var ((cc, rr), k) in occ)
                if (cc >= sc - 1 && cc <= sc && rr >= top && rr <= bottom && !reserved.Contains((cc, rr)))
                {
                    double x = (cc - sc) * steps.C, y = (rr - sr) * steps.R;
                    fixedBoxes.Add(Icon(x, y)); fixedBoxes.Add(Label(k, x, y));
                }
            double best = steps.C;
            var fewest = int.MaxValue;
            for (var g = steps.C; g <= steps.C + 16 * Grid; g += Grid)
            {
                var boxes = new List<(double, double, double, double)>(fixedBoxes);
                for (var b = 0; b < firsts.Count; b++)
                {
                    var y = (b - mid) * steps.R;
                    boxes.Add(Icon(g, y)); boxes.Add(Label(firsts[b], g, y));
                }
                var labels = new List<(double, double, double, double)>();
                for (var b = 0; b < firsts.Count; b++)
                {
                    var w = (TextWidth(text.GetValueOrDefault(nodes[firsts[b]], "")) + 8) * Px / 2;
                    var (x, y) = (g / 2, (b - mid) * steps.R / 2);
                    labels.Add((x - w, y - 8 * Px, x + w, y + 8 * Px));
                }
                var count = labels.Sum(a => boxes.Count(o => Hit(a, o))) + labels.SelectMany((a, i) => labels.Skip(i + 1).Where(o => Hit(a, o))).Count();
                if (count < fewest) { (fewest, best) = (count, g); }
                if (count == 0) break;
            }
            if (best > steps.C) minGap[sc + 1] = Math.Max(minGap.GetValueOrDefault(sc + 1), best);
        }

        // The text Studio shows on each of a Switch's connectors, by the node it leads to: the case condition, Otherwise.
        static Dictionary<IFlowNode, string> CaseTexts(IFlowNode sw)
        {
            var result = new Dictionary<IFlowNode, string>();
            foreach (var c in Describe.List(sw, "Conditions"))
                if (Describe.CaseTarget(c) is IFlowNode t) result.TryAdd(t, Describe.Expr(c, "Value"));
            if (Describe.Target(sw, "Otherwise") is IFlowNode o) result.TryAdd(o, "Otherwise");
            return result;
        }

        // The join's row: below its predecessors in its column, level with or below those in side columns, on a free
        // cell that a link back from a side column reaches without crossing a node.
        int JoinRow(int j, int c, int row)
        {
            foreach (var p in preds[j])
                if (cell[p] is { } pc) row = Math.Max(row, pc.c == c ? pc.r + 1 : pc.r);
            for (var k = 0; k < 200; k++, row++)
            {
                if (occ.ContainsKey((c, row))) continue;
                var clear = true;
                foreach (var p in preds[j])
                    if (cell[p] is { } pc && pc.r == row && pc.c != c)
                        for (var x = Math.Min(pc.c, c) + 1; x < Math.Max(pc.c, c); x++) if (occ.ContainsKey((x, row))) clear = false;
                if (clear) break;
            }
            return row;
        }
    }
}
