using OutSystems.Model;
using OutSystems.Model.Logic.Nodes;
using L = OutSystems.Model.Logic.Nodes;

namespace OmlCli.Core.Visuals;

static partial class FlowLayout
{
    // Deterministic quality score for a flow layout: bounding-box overlaps, straight edges cutting through
    // unrelated nodes, and crossing forward-edge segments. Lower is better.
    internal readonly record struct LayoutScore(int Overlaps, int ThroughNodes, int Crossings)
    {
        public int Penalty => Overlaps * 100 + ThroughNodes * 20 + Crossings * 5;
        public bool IsClean => Overlaps == 0 && ThroughNodes == 0 && Crossings == 0;
    }

    internal static LayoutScore ScoreLayout(
        List<IFlowNode> nodes, IReadOnlyDictionary<IFlowNode, (int x, int y)> pos)
    {
        if (nodes.Count <= 1) return default;
        var boxes = new (double x0, double y0, double x1, double y1)[nodes.Count];
        for (var i = 0; i < nodes.Count; i++)
        {
            var (x, y) = pos[nodes[i]];
            var list = Boxes(nodes[i], x, y).ToList();
            boxes[i] = (
                list.Min(b => b.x0),
                list.Min(b => b.y0),
                list.Max(b => b.x1),
                list.Max(b => b.y1));
        }

        var overlaps = 0;
        for (var i = 0; i < nodes.Count; i++)
            for (var j = i + 1; j < nodes.Count; j++)
                if (Hit(boxes[i], boxes[j])) overlaps++;

        var ix = new Dictionary<IFlowNode, int>(nodes.Count);
        for (var i = 0; i < nodes.Count; i++) ix[nodes[i]] = i;

        var segments = new List<(int u, int v, double x1, double y1, double x2, double y2)>();
        for (var u = 0; u < nodes.Count; u++)
        {
            var (x1, y1) = pos[nodes[u]];
            foreach (var (target, _) in Edges(nodes[u]))
            {
                if (!ix.TryGetValue(target, out var v) || u == v) continue;
                var (x2, y2) = pos[target];
                segments.Add((u, v, x1, y1, x2, y2));
            }
        }

        var through = 0;
        foreach (var s in segments)
        {
            for (var k = 0; k < nodes.Count; k++)
            {
                if (k == s.u || k == s.v) continue;
                if (SegmentHitsRect(s.x1, s.y1, s.x2, s.y2, boxes[k])) through++;
            }
        }

        var crossings = 0;
        for (var i = 0; i < segments.Count; i++)
        {
            var a = segments[i];
            for (var j = i + 1; j < segments.Count; j++)
            {
                var b = segments[j];
                if (a.u == b.u || a.u == b.v || a.v == b.u || a.v == b.v) continue;
                if (SegmentsCross(a.x1, a.y1, a.x2, a.y2, b.x1, b.y1, b.x2, b.y2)) crossings++;
            }
        }

        return new LayoutScore(overlaps, through, crossings);
    }

    static bool SegmentHitsRect(
        double x1, double y1, double x2, double y2, (double x0, double y0, double x1, double y1) r)
    {
        // Liang-Barsky clip test (shrink bounds slightly so boundary tangents don't false-positive).
        var dx = x2 - x1;
        var dy = y2 - y1;
        double t0 = 0, t1 = 1;
        bool Clip(double p, double q)
        {
            if (Math.Abs(p) < 1e-9) return q >= 0;
            var t = q / p;
            if (p < 0)
            {
                if (t > t1) return false;
                if (t > t0) t0 = t;
            }
            else
            {
                if (t < t0) return false;
                if (t < t1) t1 = t;
            }
            return true;
        }
        if (!Clip(-dx, x1 - r.x0) || !Clip(dx, r.x1 - x1) || !Clip(-dy, y1 - r.y0) || !Clip(dy, r.y1 - y1))
            return false;
        return t1 > t0;
    }

    static bool SegmentsCross(
        double ax, double ay, double bx, double by, double cx, double cy, double dx, double dy)
    {
        static double Cross(double ux, double uy, double vx, double vy) => ux * vy - uy * vx;
        var d1 = Cross(dx - cx, dy - cy, ax - cx, ay - cy);
        var d2 = Cross(dx - cx, dy - cy, bx - cx, by - cy);
        var d3 = Cross(bx - ax, by - ay, cx - ax, cy - ay);
        var d4 = Cross(bx - ax, by - ay, dx - ax, dy - ay);
        return ((d1 > 0 && d2 < 0) || (d1 < 0 && d2 > 0))
            && ((d3 > 0 && d4 < 0) || (d3 < 0 && d4 > 0));
    }

    // Sugiyama layered layout:
    // 1. Break cycles with DFS from Start (then exception handlers, then other roots).
    // 2. Assign DAG layers with longest path; keep exception handler subgraphs in a right-hand lane;
    //    pin converging leaf End nodes to the bottom layer when helpful.
    // 3. Insert virtual dummy nodes for edges spanning > 1 layer.
    // 4. Minimize crossings via 8 alternating top-down/bottom-up barycenter sweeps + adjacent swaps.
    // 5. Assign grid-snapped coordinates respecting label widths and centering on neighbors.
    internal static Dictionary<IFlowNode, (int x, int y)> LayeredLayout(List<IFlowNode> nodes, Steps steps)
    {
        var n = nodes.Count;
        var ix = new Dictionary<IFlowNode, int>(n);
        for (var i = 0; i < n; i++) ix[nodes[i]] = i;

        var rawOut = new List<(int to, string kind)>[n];
        for (var i = 0; i < n; i++)
            rawOut[i] = Edges(nodes[i]).Where(e => ix.ContainsKey(e.target))
                .Select(e => (ix[e.target], e.kind)).Distinct().ToList();

        var roots = Enumerable.Range(0, n)
            .OrderBy(i => IsStart(nodes[i]) ? 0 : nodes[i] is IExceptionHandlerNode ? 1 : 2)
            .ThenBy(i => i)
            .ToList();

        // Partition exception-handler components into their own lane to the right of the main flow.
        var handlerNodes = new HashSet<int>();
        var mainNodes = new HashSet<int>();
        void MarkReach(int root, HashSet<int> set, HashSet<int>? avoid = null)
        {
            var st = new Stack<int>();
            st.Push(root);
            while (st.TryPop(out var v))
            {
                if (avoid is not null && avoid.Contains(v)) continue;
                if (!set.Add(v)) continue;
                foreach (var (t, _) in rawOut[v]) st.Push(t);
            }
        }
        foreach (var r in roots.Where(i => IsStart(nodes[i]))) MarkReach(r, mainNodes);
        foreach (var r in roots.Where(i => nodes[i] is IExceptionHandlerNode)) MarkReach(r, handlerNodes, mainNodes);
        var mainList = Enumerable.Range(0, n).Where(i => !handlerNodes.Contains(i)).ToList();
        var handlerList = Enumerable.Range(0, n).Where(handlerNodes.Contains).ToList();

        var result = new Dictionary<IFlowNode, (int x, int y)>(n);
        var mainPos = LayoutComponent(nodes, mainList, rawOut, steps);
        foreach (var (idx, p) in mainPos) result[nodes[idx]] = p;

        if (handlerList.Count > 0)
        {
            var hPos = LayoutComponent(nodes, handlerList, rawOut, steps);
            var minMainX = mainPos.Count > 0 ? mainPos.Values.Min(p => p.x) : 0;
            var maxMainX = mainPos.Count > 0 ? mainPos.Values.Max(p => p.x) : 0;
            var offsetX = Snap(Math.Max(minMainX, maxMainX) + steps.C * Math.Max(1, steps.HandlerGap), Grid);
            var minHX = hPos.Values.Min(p => p.x);
            foreach (var (idx, p) in hPos) result[nodes[idx]] = (p.x - minHX + offsetX, p.y);
        }

        return result;
    }

    static Dictionary<int, (int x, int y)> LayoutComponent(
        List<IFlowNode> allNodes, List<int> subset, List<(int to, string kind)>[] rawOut, Steps steps)
    {
        if (subset.Count == 0) return new();
        var local = new Dictionary<int, int>(subset.Count);
        for (var i = 0; i < subset.Count; i++) local[subset[i]] = i;
        var count = subset.Count;

        var outs = new List<(int to, string kind)>[count];
        for (var i = 0; i < count; i++)
            outs[i] = rawOut[subset[i]].Where(e => local.ContainsKey(e.to))
                .Select(e => (local[e.to], e.kind)).ToList();

        // Step 1: Cycle breaking via DFS.
        var state = new int[count];
        var backEdges = new HashSet<(int, int)>();
        var orderRoots = Enumerable.Range(0, count)
            .OrderBy(i => IsStart(allNodes[subset[i]]) ? 0 : allNodes[subset[i]] is IExceptionHandlerNode ? 1 : 2)
            .ThenBy(i => i)
            .ToList();
        void Dfs(int v)
        {
            state[v] = 1;
            foreach (var (t, _) in outs[v].OrderBy(e => e.kind == "Cycle" ? 1 : 0))
            {
                if (state[t] == 1) { backEdges.Add((v, t)); continue; }
                if (state[t] == 0) Dfs(t);
            }
            state[v] = 2;
        }
        foreach (var r in orderRoots) if (state[r] == 0) Dfs(r);

        var fwd = Enumerable.Range(0, count).Select(_ => new List<int>()).ToArray();
        var pred = Enumerable.Range(0, count).Select(_ => new List<int>()).ToArray();
        for (var i = 0; i < count; i++)
            foreach (var (t, _) in outs[i])
                if (!backEdges.Contains((i, t)) && i != t && !fwd[i].Contains(t))
                {
                    fwd[i].Add(t);
                    pred[t].Add(i);
                }

        // Longest-path layering on the DAG.
        var layer = new int[count];
        var indeg = Enumerable.Range(0, count).Select(i => pred[i].Count).ToArray();
        var q = new Queue<int>(Enumerable.Range(0, count).Where(i => indeg[i] == 0));
        var topo = new List<int>(count);
        while (q.TryDequeue(out var v))
        {
            topo.Add(v);
            foreach (var t in fwd[v])
            {
                if (layer[t] < layer[v] + 1) layer[t] = layer[v] + 1;
                if (--indeg[t] == 0) q.Enqueue(t);
            }
        }
        foreach (var v in Enumerable.Range(0, count).Where(i => !topo.Contains(i))) topo.Add(v);

        // Pin leaf End nodes with multiple predecessors or deep branches cleanly to maxLayer.
        var maxLayer = layer.Length > 0 ? layer.Max() : 0;
        if (maxLayer >= 2)
        {
            for (var i = 0; i < count; i++)
            {
                if (fwd[i].Count == 0 && pred[i].Count >= 2 && allNodes[subset[i]] is L.IEndNode)
                    layer[i] = maxLayer;
            }
        }

        // Step 2: Virtual dummy nodes for multi-layer edges.
        var total = count;
        var vLayer = layer.ToList();
        var vFwd = fwd.Select(l => new List<int>()).ToArray().ToList();
        var vPred = pred.Select(l => new List<int>()).ToArray().ToList();
        var vWidth = Enumerable.Range(0, count)
            .Select(i => Math.Max(NodeWidth, LabelWidth(LabelOf(allNodes[subset[i]])) * Px + 16 * Px))
            .ToList();

        for (var u = 0; u < count; u++)
        {
            foreach (var v in fwd[u])
            {
                var span = vLayer[v] - vLayer[u];
                if (span <= 1)
                {
                    vFwd[u].Add(v);
                    vPred[v].Add(u);
                    continue;
                }
                var cur = u;
                for (var ly = vLayer[u] + 1; ly < vLayer[v]; ly++)
                {
                    var dummy = total++;
                    vLayer.Add(ly);
                    vFwd.Add([]);
                    vPred.Add([]);
                    vWidth.Add(NodeWidth * 0.6);
                    vFwd[cur].Add(dummy);
                    vPred[dummy].Add(cur);
                    cur = dummy;
                }
                vFwd[cur].Add(v);
                vPred[v].Add(cur);
            }
        }

        var numLayers = vLayer.Max() + 1;
        var layers = Enumerable.Range(0, numLayers).Select(_ => new List<int>()).ToArray();
        for (var i = 0; i < total; i++) layers[vLayer[i]].Add(i);

        // Step 3: Crossing minimization (8 alternating barycenter sweeps + adjacent swap polish).
        var posInLayer = new int[total];
        void RefreshPos(int ly)
        {
            for (var k = 0; k < layers[ly].Count; k++) posInLayer[layers[ly][k]] = k;
        }
        for (var ly = 0; ly < numLayers; ly++) RefreshPos(ly);

        int LayerCrossings(int lyA, int lyB)
        {
            var edges = new List<(int a, int b)>();
            foreach (var u in layers[lyA])
                foreach (var v in vFwd[u])
                    if (vLayer[v] == lyB) edges.Add((posInLayer[u], posInLayer[v]));
            var c = 0;
            for (var i = 0; i < edges.Count; i++)
                for (var j = i + 1; j < edges.Count; j++)
                    if ((edges[i].a < edges[j].a && edges[i].b > edges[j].b)
                        || (edges[i].a > edges[j].a && edges[i].b < edges[j].b))
                        c++;
            return c;
        }

        void Sweep(int ly, bool down)
        {
            var list = layers[ly];
            if (list.Count <= 1) return;
            var scores = new Dictionary<int, double>(list.Count);
            foreach (var u in list)
            {
                var neigh = down ? vPred[u] : vFwd[u];
                var valid = neigh.Where(v => vLayer[v] == (down ? ly - 1 : ly + 1)).ToList();
                scores[u] = valid.Count > 0 ? valid.Average(v => (double)posInLayer[v]) : posInLayer[u];
            }
            list.Sort((a, b) =>
            {
                var cmp = scores[a].CompareTo(scores[b]);
                return cmp != 0 ? cmp : posInLayer[a].CompareTo(posInLayer[b]);
            });
            RefreshPos(ly);

            // Adjacent swap refinement.
            var adj = down ? ly - 1 : ly + 1;
            if (adj < 0 || adj >= numLayers) return;
            var best = down ? LayerCrossings(adj, ly) : LayerCrossings(ly, adj);
            for (var pass = 0; pass < 2 && best > 0; pass++)
            {
                var improved = false;
                for (var k = 0; k + 1 < list.Count; k++)
                {
                    (list[k], list[k + 1]) = (list[k + 1], list[k]);
                    posInLayer[list[k]] = k;
                    posInLayer[list[k + 1]] = k + 1;
                    var cur = down ? LayerCrossings(adj, ly) : LayerCrossings(ly, adj);
                    if (cur < best) { best = cur; improved = true; }
                    else
                    {
                        (list[k], list[k + 1]) = (list[k + 1], list[k]);
                        posInLayer[list[k]] = k;
                        posInLayer[list[k + 1]] = k + 1;
                    }
                }
                if (!improved) break;
            }
        }

        for (var sweep = 0; sweep < 8; sweep++)
        {
            for (var ly = 1; ly < numLayers; ly++) Sweep(ly, down: true);
            for (var ly = numLayers - 2; ly >= 0; ly--) Sweep(ly, down: false);
        }

        // Step 4: Grid-snapped coordinate assignment centering children/parents while preventing label overlaps.
        var xs = new double[total];
        for (var ly = 0; ly < numLayers; ly++)
        {
            var list = layers[ly];
            double cur = 0;
            for (var k = 0; k < list.Count; k++)
            {
                var u = list[k];
                if (k > 0)
                {
                    var prev = list[k - 1];
                    var minGap = Math.Max(steps.C, (vWidth[prev] + vWidth[u]) * 0.5);
                    cur += minGap;
                }
                xs[u] = cur;
            }
            if (list.Count > 1)
            {
                var shift = xs[list[list.Count / 2]];
                foreach (var u in list) xs[u] -= shift;
            }
        }

        // Two relaxation passes aligning nodes smoothly to parent/child averages without violating minGap.
        for (var iter = 0; iter < 2; iter++)
        {
            for (var ly = 1; ly < numLayers; ly++)
            {
                var list = layers[ly];
                for (var k = 0; k < list.Count; k++)
                {
                    var u = list[k];
                    var ps = vPred[u].Where(p => vLayer[p] == ly - 1).ToList();
                    if (ps.Count > 0) xs[u] = ps.Average(p => xs[p]);
                }
                EnforceSpacing(list, xs, vWidth, steps.C);
            }
            for (var ly = numLayers - 2; ly >= 0; ly--)
            {
                var list = layers[ly];
                for (var k = 0; k < list.Count; k++)
                {
                    var u = list[k];
                    var ch = vFwd[u].Where(c => vLayer[c] == ly + 1).ToList();
                    if (ch.Count > 0) xs[u] = (xs[u] + ch.Average(c => xs[c])) * 0.5;
                }
                EnforceSpacing(list, xs, vWidth, steps.C);
            }
        }

        var startLocal = Enumerable.Range(0, count).FirstOrDefault(i => IsStart(allNodes[subset[i]]), 0);
        var anchorX = xs[startLocal];
        var anchorLayer = vLayer[startLocal];
        var coords = new Dictionary<int, (int x, int y)>(count);
        for (var i = 0; i < count; i++)
        {
            var x = Snap(xs[i] - anchorX, Grid);
            var y = Snap((vLayer[i] - anchorLayer) * steps.R, Grid);
            coords[subset[i]] = (x, y);
        }
        return coords;
    }

    static void EnforceSpacing(List<int> list, double[] xs, List<double> widths, double colStep)
    {
        for (var k = 1; k < list.Count; k++)
        {
            var prev = list[k - 1];
            var cur = list[k];
            var minGap = Math.Max(colStep, (widths[prev] + widths[cur]) * 0.5);
            if (xs[cur] < xs[prev] + minGap) xs[cur] = xs[prev] + minGap;
        }
        // Pull left cleanly if pushing right shifted everything off-center.
        if (list.Count > 0)
        {
            var mid = list[list.Count / 2];
            var shift = xs[mid];
            if (list.Count == 1) return;
            var leftLimit = xs[list[0]];
            if (Math.Abs(shift) > colStep * 4 && Math.Abs(leftLimit) > colStep * 4)
                for (var k = 0; k < list.Count; k++) xs[list[k]] -= shift;
        }
    }
}
