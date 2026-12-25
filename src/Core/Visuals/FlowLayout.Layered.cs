using OutSystems.Model;
using OutSystems.Model.Logic.Nodes;
using L = OutSystems.Model.Logic.Nodes;

namespace OmlCli.Core.Visuals;

static partial class FlowLayout
{
    // Deterministic quality score for a flow layout: bounding-box overlaps, straight edges cutting through
    // unrelated node icons, crossing edge segments, and slanted spine edges. Lower is better.
    internal readonly record struct LayoutScore(int Overlaps, int ThroughNodes, int Crossings, int SlantedSpines)
    {
        public int Penalty => Overlaps * 100 + ThroughNodes * 20 + Crossings * 10 + SlantedSpines * 8;
        public bool IsClean => Overlaps == 0 && ThroughNodes == 0 && Crossings == 0 && SlantedSpines == 0;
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
        var inDeg = new int[nodes.Count];
        var outDeg = new int[nodes.Count];
        for (var i = 0; i < nodes.Count; i++) ix[nodes[i]] = i;

        var segments = new List<(int u, int v, double x1, double y1, double x2, double y2)>();
        for (var u = 0; u < nodes.Count; u++)
        {
            var (x1, y1) = pos[nodes[u]];
            foreach (var (target, _) in Edges(nodes[u]))
            {
                if (!ix.TryGetValue(target, out var v) || u == v) continue;
                outDeg[u]++;
                inDeg[v]++;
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
                var (nx, ny) = pos[nodes[k]];
                if (DistanceToSegment(nx, ny, s.x1, s.y1, s.x2, s.y2) < ArrowClearance)
                    through++;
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

        var slanted = 0;
        foreach (var s in segments)
        {
            if (s.y2 <= s.y1 || Math.Abs(s.x2 - s.x1) <= 1) continue;
            if (IsStart(nodes[s.u]) || (outDeg[s.u] == 1 && inDeg[s.v] == 1))
                slanted++;
        }

        return new LayoutScore(overlaps, through, crossings, slanted);
    }

    // Exact Euclidean distance from point (px, py) to line segment (ax, ay)-(bx, by), matching ODC GridLayout.DistanceToSegment.
    internal static double DistanceToSegment(
        double px, double py, double ax, double ay, double bx, double by)
    {
        var dx = bx - ax;
        var dy = by - ay;
        var lenSq = dx * dx + dy * dy;
        if (lenSq < 1e-9) return Math.Sqrt((px - ax) * (px - ax) + (py - ay) * (py - ay));
        var t = Math.Clamp(((px - ax) * dx + (py - ay) * dy) / lenSq, 0.0, 1.0);
        var projX = ax + t * dx;
        var projY = ay + t * dy;
        var ex = px - projX;
        var ey = py - projY;
        return Math.Sqrt(ex * ex + ey * ey);
    }

    // Detects every forward edge whose segment passes within ArrowClearance (500) of an unrelated node.
    internal static List<(IFlowNode from, IFlowNode to, IFlowNode hit)> ArrowsOverNodes(
        List<IFlowNode> nodes, IReadOnlyDictionary<IFlowNode, (int x, int y)> pos)
    {
        var hits = new List<(IFlowNode from, IFlowNode to, IFlowNode hit)>();
        var inSet = nodes.ToHashSet();
        foreach (var u in nodes)
        {
            if (!pos.TryGetValue(u, out var p1)) continue;
            foreach (var (v, _) in Edges(u))
            {
                if (!inSet.Contains(v) || ReferenceEquals(u, v) || !pos.TryGetValue(v, out var p2)) continue;
                foreach (var k in nodes)
                {
                    if (ReferenceEquals(k, u) || ReferenceEquals(k, v) || !pos.TryGetValue(k, out var pk)) continue;
                    if (DistanceToSegment(pk.x, pk.y, p1.x, p1.y, p2.x, p2.y) < ArrowClearance)
                        hits.Add((u, v, k));
                }
            }
        }
        return hits;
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

    // Sugiyama layered layout tuned for OutSystems logic flows:
    // 1. Break cycles with DFS from Start (then exception handlers, then other roots).
    // 2. Fold short If side branches (1-2 nodes rejoining the next node, or single exit) horizontally
    //    to the right on the If's exact row so the main spine stays straight and compact.
    // 3. Assign DAG layers with longest path; keep exception handler subgraphs in a right-hand lane;
    //    pin converging leaf End nodes cleanly to the bottom layer.
    // 4. Minimize crossings via 8 alternating top-down/bottom-up barycenter sweeps + adjacent swaps.
    // 5. Assign symmetric, grid-snapped coordinates centered on x = 0 so single-node spine layers
    //    (Start, Switch, converging If, End) stay plumb with zero slant.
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

        // Step 2: Pre-fold short If side branches (1-2 nodes rejoining the other target, or 1 exit node).
        var foldedTo = new Dictionary<int, (int owner, int colOffset)>();
        var foldedSet = new HashSet<int>();
        for (var u = 0; u < count; u++)
        {
            if (allNodes[subset[u]] is not L.IIfNode || fwd[u].Count != 2 || foldedSet.Contains(u)) continue;
            var a = fwd[u][0];
            var b = fwd[u][1];

            List<int>? TryFoldChain(int branchStart, int joinTarget)
            {
                if (foldedSet.Contains(branchStart)) return null;
                var chain = new List<int>();
                var cur = branchStart;
                for (var step = 0; step < 2; step++)
                {
                    if (cur == joinTarget || allNodes[subset[cur]] is L.IIfNode or IForEachNode or ISwitchNode)
                        return null;
                    if (pred[cur].Count != 1 || pred[cur][0] != (step == 0 ? u : chain[^1]))
                        return null;
                    if (fwd[cur].Count == 0)
                    {
                        // Single exit node (e.g., early RaiseException / End).
                        if (step == 0 && allNodes[subset[joinTarget]] is not L.IEndNode)
                        {
                            chain.Add(cur);
                            return chain;
                        }
                        return null;
                    }
                    if (fwd[cur].Count != 1) return null;
                    chain.Add(cur);
                    var next = fwd[cur][0];
                    if (next == joinTarget) return chain;
                    cur = next;
                }
                return null;
            }

            var foldChain = TryFoldChain(a, b) ?? TryFoldChain(b, a);
            if (foldChain is null || foldChain.Count == 0) continue;
            for (var k = 0; k < foldChain.Count; k++)
            {
                var fn = foldChain[k];
                foldedSet.Add(fn);
                foldedTo[fn] = (u, k + 1);
            }
        }

        // Build DAG subset excluding folded side-branch nodes.
        var active = Enumerable.Range(0, count).Where(i => !foldedSet.Contains(i)).ToList();
        var aFwd = Enumerable.Range(0, count).Select(_ => new List<int>()).ToArray();
        var aPred = Enumerable.Range(0, count).Select(_ => new List<int>()).ToArray();
        foreach (var u in active)
            foreach (var v in fwd[u])
                if (!foldedSet.Contains(v))
                {
                    aFwd[u].Add(v);
                    aPred[v].Add(u);
                }

        // Longest-path layering on the active DAG.
        var layer = new int[count];
        var indeg = Enumerable.Range(0, count).Select(i => aPred[i].Count).ToArray();
        var q = new Queue<int>(active.Where(i => indeg[i] == 0));
        var topo = new List<int>(active.Count);
        while (q.TryDequeue(out var v))
        {
            topo.Add(v);
            foreach (var t in aFwd[v])
            {
                if (layer[t] < layer[v] + 1) layer[t] = layer[v] + 1;
                if (--indeg[t] == 0) q.Enqueue(t);
            }
        }
        foreach (var v in active.Where(i => !topo.Contains(i))) topo.Add(v);

        // Pin leaf End nodes with multiple predecessors cleanly to maxLayer.
        var maxLayer = active.Count > 0 ? active.Max(i => layer[i]) : 0;
        if (maxLayer >= 2)
            foreach (var i in active)
                if (aFwd[i].Count == 0 && aPred[i].Count >= 2 && allNodes[subset[i]] is L.IEndNode)
                    layer[i] = maxLayer;

        // Insert virtual dummy nodes for edges spanning > 1 layer.
        var total = count;
        var vLayer = layer.ToList();
        var vFwd = Enumerable.Range(0, count).Select(_ => new List<int>()).ToList();
        var vPred = Enumerable.Range(0, count).Select(_ => new List<int>()).ToList();
        var vWidth = Enumerable.Range(0, count)
            .Select(i => Math.Max(NodeWidth, LabelWidth(LabelOf(allNodes[subset[i]])) * Px + 16 * Px))
            .ToList();
        var isActiveOrDummy = new List<bool>(Enumerable.Range(0, count).Select(i => !foldedSet.Contains(i)));

        foreach (var u in active)
        {
            foreach (var v in aFwd[u])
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
                    isActiveOrDummy.Add(true);
                    vFwd[cur].Add(dummy);
                    vPred[dummy].Add(cur);
                    cur = dummy;
                }
                vFwd[cur].Add(v);
                vPred[v].Add(cur);
            }
        }

        var numLayers = maxLayer + 1;
        var layers = Enumerable.Range(0, numLayers).Select(_ => new List<int>()).ToArray();
        for (var i = 0; i < total; i++)
            if (isActiveOrDummy[i]) layers[vLayer[i]].Add(i);

        // Step 4: Crossing minimization (8 alternating barycenter sweeps + adjacent swap polish).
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

        // Step 5: Symmetric grid-snapped coordinate assignment around x = 0.
        // Single-node layers (Start, Switch, converging If, End) always sit at exact x = 0.
        // Multi-node layers center their midpoint (first + last) / 2 symmetrically on x = 0 (or on their shared parent).
        var xs = new double[total];
        for (var ly = 0; ly < numLayers; ly++)
        {
            var list = layers[ly];
            if (list.Count == 0) continue;
            if (list.Count == 1)
            {
                xs[list[0]] = 0;
                continue;
            }
            double cur = 0;
            xs[list[0]] = 0;
            for (var k = 1; k < list.Count; k++)
            {
                var prev = list[k - 1];
                var u = list[k];
                var minGap = Math.Max(steps.C, (vWidth[prev] + vWidth[u]) * 0.5);
                cur += minGap;
                xs[u] = cur;
            }
            var sharedParents = list.SelectMany(u => vPred[u].Where(p => vLayer[p] == ly - 1)).Distinct().ToList();
            var centerX = sharedParents.Count == 1 ? xs[sharedParents[0]] : 0;
            var mid = (xs[list[0]] + xs[list[^1]]) * 0.5;
            foreach (var u in list) xs[u] = xs[u] - mid + centerX;
        }

        // Place folded If side-branch nodes right of their owner on the owner's exact row;
        // verify no active node on that layer collides before keeping the fold.
        var coords = new Dictionary<int, (int x, int y)>(count);
        var startLocal = active.FirstOrDefault(i => IsStart(allNodes[subset[i]]), active[0]);
        var anchorLayer = layer[startLocal];
        foreach (var i in active)
        {
            var x = Math.Abs(xs[i]) < 1e-6 ? 0 : Snap(xs[i], Grid);
            var y = Snap((layer[i] - anchorLayer) * steps.R, Grid);
            coords[subset[i]] = (x, y);
        }

        // Place folded nodes cleanly to the right of their owning If node on its exact row.
        foreach (var (fn, (owner, colOffset)) in foldedTo.OrderBy(kv => kv.Value.owner).ThenBy(kv => kv.Value.colOffset))
        {
            var (ox, oy) = coords[subset[owner]];
            var minStep = Math.Max(steps.C, (vWidth[owner] + vWidth[fn]) * 0.5);
            var fx = Snap(ox + colOffset * minStep, Grid);
            var fy = oy;
            // Ensure no overlap with any already-placed node on the same row.
            while (coords.Values.Any(p => Math.Abs(p.y - fy) < NodeHeight && Math.Abs(p.x - fx) < minStep * 0.9))
                fx = Snap(fx + steps.C, Grid);
            coords[subset[fn]] = (fx, fy);
        }

        return coords;
    }
}
