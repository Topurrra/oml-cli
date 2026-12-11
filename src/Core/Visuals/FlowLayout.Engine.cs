using System.Collections;
using System.Text.RegularExpressions;
using OmlCli.Core.Inspection;
using OmlCli.Shared;
using OutSystems.Model;
using OutSystems.Model.Logic.Nodes;
using OutSystems.Model.Processes.Nodes;
using L = OutSystems.Model.Logic.Nodes;

namespace OmlCli.Core.Visuals;

static partial class FlowLayout
{
    // Places a flow's nodes on cells (column, row) by the human rules, then turns cells into model units with the given
    // steps (a column is widened where two labels on one row would touch).
    sealed partial class Engine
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
        // flows of 3 to 8 cases: drawn the usual way, a 3- or 4-case Switch in a loop already has lines through nodes
        // or crossings, the fan none; with Ends both drawings are clean. No human flow measured has a Switch of 3 or
        // more.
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
                outs[i] =
                    Edges(nodes[i]).Where(e => ix.ContainsKey(e.target)).Select(e => (ix[e.target], e.kind)).Distinct()
                        .ToList();
            isIf = nodes.Select(x => x is L.IIfNode).ToArray();
            isLoop = nodes.Select(x => x is IForEachNode).ToArray();
            label = nodes.Select(x => LabelWidth(LabelOf(x))).ToArray();
            // Roots: Start, then handlers, then the rest; a depth-first walk from them finds the loop returns.
            roots.AddRange(
                Enumerable.Range(0, n).OrderBy(i => IsStart(nodes[i]) ? 0 : nodes[i] is IExceptionHandlerNode ? 1 : 2)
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

        // Shared Ends far from a path that reaches them: two or more columns or three or more rows away, by cell. With
        // the paths that should get their own End (all far ones but the nearest when none is near).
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
        public bool IsBack(IFlowNode a, IFlowNode b) =>
            ix.TryGetValue(a, out var i) && ix.TryGetValue(b, out var j) && back.Contains((i, j));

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
                    if (c == k - 1 && !reserved.Contains((c, r)) && !reserved.Contains((k, r))
                        && occ.TryGetValue((k, r), out var b))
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
        // body, a Switch in a loop). Repair them by moving one end of an offending link to a free cell nearby, while
        // that lowers the count.
        void Repair()
        {
            var links = new List<(int a, int b)>();
            for (var i = 0; i < n; i++)
                foreach (var (t, _) in Edges(nodes[i]).Where(e => ix.ContainsKey(e.target))
                    .Select(e => (ix[e.target], e.kind)).Distinct())
                    if (t != i) links.Add((i, t));
            if (links.Count == 0 || links.Count > 400) return;
            var half = IconPx / 2 * Px;
            (double x, double y) P(int i) => At(i);
            var pinned = fig.Keys.Concat(fig.Values.Select(f => f.anchor)).Concat(shaped).ToHashSet();   // a fan, lobes, a ring stay whole
            bool Cross((double x, double y) a, (double x, double y) b, (double x, double y) c, (double x, double y) d)
            {
                static double Ccw((double x, double y) p, (double x, double y) q, (double x, double y) r) =>
                    (r.y - p.y) * (q.x - p.x) - (q.y - p.y) * (r.x - p.x);
                double d1 = Ccw(c, d, a), d2 = Ccw(c, d, b), d3 = Ccw(a, b, c), d4 = Ccw(a, b, d);
                return (d1 > 0) != (d2 > 0) && (d3 > 0) != (d4 > 0) && Math.Abs(d1) > 1e-6 && Math.Abs(d2) > 1e-6
                    && Math.Abs(d3) > 1e-6 && Math.Abs(d4) > 1e-6;
            }
            bool Over((double x, double y) a, (double x, double y) b, (double x, double y) c)
            {
                double x0 = c.x - half, x1 = c.x + half, y0 = c.y - half, y1 = c.y + half, dx = b.x - a.x, dy =
                    b.y - a.y, t0 = 0, t1 = 1;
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
                        if (k != a && k != b && cell[k] is not null && Over(P(a), P(b), P(k)))
                        {
                            count++;
                            ends.UnionWith([a, b]);
                        }
                }
                return (count, ends);
            }
            var (bad, offenders) = Defects();
            for (var round = 0; round < 12 && bad > 0; round++)
            {
                (int node, (int c, int r) to, int count, int cost)? best = null;
                foreach (var v in offenders.Where(v => !IsStart(nodes[v]) && cell[v] is not null && !pinned.Contains(v))
                    .OrderBy(v => v))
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
                            if (count < bad
                                && (best is null || count < best.Value.count
                                || (count == best.Value.count && cost < best.Value.cost)))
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
                if ((i == b || reach[b][i]) && !(stop >= 0 && (i == stop || reach[stop][i])) && cell[i] is null)
                    count++;
            return count;
        }

        // A way out of the branch leaves the action or the screen (an End, a destination).
        bool Leaves(int b, int stop)
        {
            for (var i = 0; i < n; i++)
                if ((i == b || reach[b][i]) && !(stop >= 0 && (i == stop || reach[stop][i])) && fwd[i].Count == 0
                    && !backOut[i]
                    && (ElementPaths.Kind(nodes[i]) is var k
                        && ((nodes[i] is L.IEndNode && k != "UpdateScreen") || k.Contains("Destination")
                        || k.Contains("Redirect") || k.Contains("ExternalSite"))))
                    return true;
            return false;
        }

        // The developer's side branch of an If (an edit keeps it when the rules cannot tell): If -> its target on the
        // right.
        readonly Dictionary<int, int> prefer = new();
        public void Prefer(IFlowNode @if, IFlowNode target)
        {
            if (ix.TryGetValue(@if, out var a) && ix.TryGetValue(target, out var b)) prefer[a] = b;
        }

        // Every way out of the branch is a Raise (an error exit).
        bool RaisesOnly(int b, int stop)
        {
            var any = false;
            for (var i = 0; i < n; i++)
                if ((i == b || reach[b][i]) && !(stop >= 0 && (i == stop || reach[stop][i])) && fwd[i].Count == 0
                    && !backOut[i])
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
            while (occ.ContainsKey((c, r)) || (wide && occ.ContainsKey((c + 1, r))))
            {
                if (dir == Dir.Down) r++; else c++;
            }
            cell[i] = (c, r);
            occ[(c, r)] = i;
            journal.Add(i);
            return (c, r);
        }
    }
}
