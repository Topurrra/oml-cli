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
    }
}
