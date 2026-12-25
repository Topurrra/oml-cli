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
static partial class FlowLayout
{
    internal const int StartX = 3196, StartY = 800;
    internal const int NodeWidth = 914, NodeHeight = 928;
    internal const double Grid = 1600.0 / 7;          // Studio's snap grid
    internal const int RowSteps = 8, ColSteps = 8;      // compact 8x8 default (1829 x 1829, closer to ODC's 1773)
    internal const double RowPhase = 0.5;               // rows below Start: this many grid steps further, onto the grid
    internal const double ArrowClearance = 500;         // ODC ArrowClearance: min distance from edge segment to unrelated node
    internal const int MinNodeDistance = 1300;          // ODC DefaultMinDistanceBetweenNodes: min Euclidean spacing between nodes
    internal const int CanvasMargin = 600;              // ODC CanvasMargin: min top/left canvas margin
    const double Px = 15;                               // model units per pixel (twips)
    const double IconPx = 34;


    internal static IEnumerable<IObjectSignature> Flows(IObjectSignature root)
    {
        if (root is IReference) yield break;
        if (Nodes(root).Count > 0) yield return root;
        foreach (var child in root.Children.Distinct())
            foreach (var flow in Flows(child)) yield return flow;
    }

    // A flow as it was when the apply started: node positions (comments too) and links.
    internal sealed record FlowState(
        Dictionary<string, (int x, int y)> Pos, HashSet<(string from, string to, string kind)> Links);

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
    internal static int Apply(
        IESpace m, Dictionary<string, FlowState> before, List<string>? requests, List<string> problems) =>
        Apply(m, before, requests, problems, out _);

    // endsAdded: End nodes the whole-flow layout added (tidyFlows and new flows), see SplitEnds.
    internal static int Apply(
        IESpace m,
        Dictionary<string, FlowState> before,
        List<string>? requests,
        List<string> problems,
        out int endsAdded)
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
                    if (!flows.Contains(owner))
                        throw new ModelError($"'{pattern}' is not an editable logic or process flow");
                    selected.Add(owner);
                }
                catch (ModelError e) { problems.Add("tidyFlows: " + e.Message); }
                continue;
            }
            var regex =
                new Regex("^" + Regex.Escape(pattern).Replace(@"\*", ".*") + "$", RegexOptions.CultureInvariant);
            string PathOf(IObjectSignature o) => o.Parent is { } p && !ReferenceEquals(p, m)
                ? PathOf(p) + "/" + ElementPaths.Segment(o, p) : ElementPaths.Segment(o, m);
            var matches = flows.Where(f => regex.IsMatch(Model.NameOf(f) ?? "") || regex.IsMatch(PathOf(f))).ToList();
            if (matches.Count == 0) problems.Add($"tidyFlows: no flows match '{pattern}'");
            selected.UnionWith(matches);
        }
        // apply.autoLayout off in the project configuration: flows that existed before this apply are
        // never laid out as a whole; their new nodes are still placed at the change.
        var keep = ProjectSettings.Current.FlowLayoutKeep;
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

    internal static int Snap(double coordinate, double gridInterval) =>
        (int)Math.Round(Math.Round(coordinate / gridInterval) * gridInterval);


    internal readonly record struct Steps(double Row, double Col, int HandlerGap)
    {
        public double R => Row * Grid;
        public double C => Col * Grid;
    }

    static readonly Steps Default = new(RowSteps, ColSteps, 2);

    // The flow's own row and column steps: the median vertical step of its vertical links and the median horizontal
    // step of its horizontal links, in whole grid steps. A flow oml laid out before (every step a multiple of 2660) has
    // none. A link from Start counts without the RowPhase Layout adds below Start.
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
        static double Median(List<double> v)
        {
            v.Sort();
            return v.Count % 2 == 1 ? v[v.Count / 2] : (v[v.Count / 2 - 1] + v[v.Count / 2]) / 2;
        }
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
        static int? Mode(List<int> v) =>
            v.Count == 0 ? null : v.GroupBy(d => d).OrderByDescending(g => g.Count()).ThenBy(g => g.Key).First().Key;
        var row = Mode(dys) is int r && r <= 6 * 2660 ? r / Grid : inferred.Row;
        var col = Mode(dxs) is int c && c <= 6 * 2660 ? c / Grid : inferred.Col;
        return new Steps(row, col, inferred.HandlerGap);
    }

    static Steps InferCurrent(List<IFlowNode> nodes) => Infer(nodes.Where(n => !IsComment(n))
        .SelectMany(
            n =>
                Edges(n)
                    .Select(
                        e =>
                            (
                                (n.HorizontalPosition, n.VerticalPosition),
                                (e.target.HorizontalPosition, e.target.VerticalPosition),
                                IsStart(n)))));

    static Steps InferOld(FlowState old, HashSet<string> starts) => Infer(old.Links
        .Where(l => old.Pos.ContainsKey(l.from) && old.Pos.ContainsKey(l.to))
            .Select(l => (old.Pos[l.from], old.Pos[l.to], starts.Contains(l.from))));

    // A row's y below a Start at startY (Start's row plus whole row steps): RowPhase steps further, on the grid.
    internal static int OnGrid(double y) => Snap(y + RowPhase * Grid, Grid);

    // Whether y is half a step off the grid, as Studio's Start at 800 is.
    static bool HalfOff(int y) => Math.Abs(Math.Abs(y / Grid - Math.Floor(y / Grid)) - 0.5) * Grid <= 2;

    internal static string LabelOf(IFlowNode n) =>
        Model.NameOf(n) is { Length: > 0 } name ? name : ElementPaths.Kind(n);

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
                while (word.Length > 34)
                {
                    if (line.Length > 0)
                    {
                        lines.Add(line);
                        line = "";
                    }
                    lines.Add(word[..34]); word = word[34..];
                }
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

    static string CommentText(IFlowNode c) =>
        Reflect.Get(c, "Text") as string ?? Reflect.Get(c, "Comment") as string ?? Model.NameOf(c) ?? "";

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

    // A flow's nodes in flow order: a walk from each Start, then each exception handler (by node key), following Edges
    // in their fixed order; then the nodes no walk reaches (comments too), by node key. The model lists a flow's nodes
    // in another order on each load, and the layout breaks ties by that order: in this order the same flow is drawn the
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
        if (split && SplitEnds(owner, engine.FarEnds()) is var added && added > 0)
            return added + Layout(owner, fresh, split: false);
        // Each comment keeps its offset to its nearest node (it moves with it); in a new flow it goes beside the Start
        // row (RowPhase steps lower, on the grid), right of the flow.
        var comments = all.Where(IsComment).ToList();
        var anchors = fresh ? new() : comments.ToDictionary(c => c, c => nodes.OrderBy(n => Dist(n, c)).First())
            .ToDictionary(
                p => p.Key,
                p =>
                    (
                        node: p.Value,
                        dx: p.Key.HorizontalPosition - p.Value.HorizontalPosition,
                        dy: p.Key.VerticalPosition - p.Value.VerticalPosition));
        // A figure can reach above the Start row or left of the Start column: then the flow moves down and right to
        // begin there, still on the grid. Start stays half a step off the grid where Studio puts it; the rest go
        // RowPhase steps further, onto whole steps.
        var at = nodes.ToDictionary(n => n, engine.Position);
        var gridScore = ScoreLayout(nodes, at);
        var hasBranch = nodes.Any(n => Edges(n).Count() >= 2);
        if (!gridScore.IsClean || (nodes.Count > 12 && hasBranch))
        {
            var layered = LayeredLayout(nodes, steps);
            var layeredScore = ScoreLayout(nodes, layered);
            if (layeredScore.Penalty < gridScore.Penalty)
                at = layered;
        }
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
            if (anchors.TryGetValue(c, out var a))
            {
                x = a.node.HorizontalPosition + a.dx;
                y = a.node.VerticalPosition + a.dy;
            }
            else if (Annotates(c, nodes) is { } node && LeftOf(node, w, h, nodes, placedComments) is { } left)
                (x, y) = left;
            else
            {
                x = start.HorizontalPosition + Math.Max(Snap(1773, Grid), Snap(w / 2 + 30 * Px, Grid));
                y = IsStart(start) ? OnGrid(start.VerticalPosition) : start.VerticalPosition;
            }
            for (var i = 0; i < 80 && Blocked(x, y, w, h, nodes, placedComments); i++) x += Snap(Grid, 1);
            c.HorizontalPosition = x;
            c.VerticalPosition = y;
            placedComments.Add((x - w / 2, y - h / 2, x + w / 2, y + h / 2));
        }
        ShiftOntoCanvas(all);
        return 0;
    }

    // ODC CanvasMargin clamp: ensures no node sits closer than CanvasMargin (600) to the top/left canvas edge.
    // Does nothing when all nodes are already >= CanvasMargin so StartY invariants remain untouched.
    internal static bool ShiftOntoCanvas(IEnumerable<IFlowNode> allNodes)
    {
        var list = allNodes as IList<IFlowNode> ?? allNodes.ToList();
        if (list.Count == 0) return false;
        var minX = list.Min(n => n.HorizontalPosition);
        var minY = list.Min(n => n.VerticalPosition);
        var dx = minX < CanvasMargin ? (int)Math.Ceiling((CanvasMargin - minX) / Grid) * (int)Math.Round(Grid) : 0;
        var dy = minY < CanvasMargin ? (int)Math.Ceiling((CanvasMargin - minY) / Grid) * (int)Math.Round(Grid) : 0;
        if (dx == 0 && dy == 0) return false;
        foreach (var n in list)
        {
            n.HorizontalPosition += dx;
            n.VerticalPosition += dy;
        }
        return true;
    }

    // A shared End can draw a connector across the flow. Give distant paths their own End and let nearby paths
    // share the original. If all paths are distant, keep the nearest one attached. Only plain logic-flow Ends without a
    // description are split; a link that cannot be moved leaves that End shared. Whole-flow layout only (new flows,
    // tidyFlows): an edit keeps the developer's Ends.
    static int SplitEnds(IObjectSignature owner, List<(IFlowNode end, List<IFlowNode> far)> far)
    {
        if (far.Count == 0 || !Reflect.HasGeneric(owner, "CreateNode", 2)) return 0;
        var added = 0;
        foreach (var (end, paths) in far)
        {
            if (end is not L.IEndNode || ElementPaths.Kind(end) != "End"
                || Reflect.Get(end, "Description") is string { Length: > 0 }) continue;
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
                var made =
                    (IFlowNode)Reflect.CallGeneric(
                        owner, "CreateNode", typeof(L.IEndNode), "End", Model.Services().NewKey())!;
                foreach (var x in setters) x!.SetValue(p, made);
                added++;
            }
        }
        return added;
    }

    // Whether a comment box (centred at x, y) would touch a node, its label or a comment placed already.
    static bool Blocked(
        int x,
        int y,
        double w,
        double h,
        List<IFlowNode> nodes,
        List<(double x0, double y0, double x1, double y1)> placed)
    {
        var box = (x - w / 2, y - h / 2, x + w / 2, y + h / 2);
        return nodes.Any(
            n => (Math.Abs(n.HorizontalPosition - x) < NodeWidth && Math.Abs(n.VerticalPosition - y) < NodeHeight)
                || Boxes(n, n.HorizontalPosition, n.VerticalPosition).Any(b => Hit(b, box)))
            || placed.Any(b => Hit(b, box));
    }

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

    // A new comment's place left of its node, on the node's row (as developers put notes, in the margin beside the
    // step): right next to the node when that is free, else left of the row's leftmost node; null when neither fits.
    static (int x, int y)? LeftOf(
        IFlowNode node,
        double w,
        double h,
        List<IFlowNode> nodes,
        List<(double x0, double y0, double x1, double y1)> placed)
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
        var leftmost =
            nodes.Where(o => Math.Abs(o.VerticalPosition - y) < NodeHeight).OrderBy(o => o.HorizontalPosition).First();
        return leftmost != node && Try(leftmost) is int margin ? (margin, y) : null;
    }

    static double Dist(IFlowNode a, IFlowNode b) =>
        Math.Sqrt(
            Math.Pow(a.HorizontalPosition - b.HorizontalPosition, 2) + Math.Pow(
                a.VerticalPosition - b.VerticalPosition, 2));
}
