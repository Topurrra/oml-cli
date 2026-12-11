using System;
using System.Collections.Generic;
using System.Linq;

namespace ServiceStudioBridge.Layout
{
    public static partial class FlowLayout
    {
        /// <summary>
        /// Steps 1 and 2: a flow's nodes (notes left out) as a graph of indexes, with its roots and the walk from
        /// them. Placement and the note layout derive from it to share it, read only.
        /// </summary>
        private class FlowGraph
        {
            protected readonly List<FlowNode> code;         // the flow's nodes, notes left out, in the model's order
            protected readonly int N;
            protected readonly List<int> order;             // 0 to N - 1
            protected readonly Dictionary<FlowNode, int> ix;
            protected readonly int[] oldX, oldY;            // where the nodes were
            protected readonly List<List<int>> outs;        // each node's targets, in branch order
            protected readonly bool[] isLoop, isRaise, isSwitch, isStart;
            protected readonly int[] body;                  // a For Each's Cycle target, or -1
            protected readonly int[] owner;                 // the root whose walk reached the node
            protected readonly int[] rank;                  // the order the walk reached the nodes in
            protected readonly HashSet<int> back;           // the loop-back connectors, as u * N + v
            protected readonly List<int> roots;
            protected readonly List<List<int>> preds;       // per node, the nodes leading to it in its own root's
                                                            // flow, loop-back connectors left out

            public FlowGraph(List<FlowNode> code)
            {
                this.code = code;
                N = code.Count;
                order = code.Select((n, i) => i).ToList();
                ix = code.Select((n, i) => new { n, i }).ToDictionary(p => p.n, p => p.i);
                oldX = code.Select(n => n.X).ToArray();
                oldY = code.Select(n => n.Y).ToArray();

                // 1. The graph: for each node, its targets in branch order
                //    (If: True, False; Switch: conditions, Otherwise; For Each: cycle, next).
                var known = ix;
                outs = code.Select(n => n.Targets.Where(t => t != null && known.ContainsKey(t)).Select(t => known[t])
                    .Distinct().ToList()).ToList();
                isLoop = code.Select(n => n.Kind == NodeKind.ForEach).ToArray();
                isRaise = code.Select(n => n.Kind == NodeKind.Raise).ToArray();
                isSwitch = code.Select(n => n.Kind == NodeKind.Switch).ToArray();
                isStart = code.Select(n => n.Kind == NodeKind.Start).ToArray();
                body = code.Select(n =>
                {
                    var cycle = n.Kind == NodeKind.ForEach && n.Targets.Count > 0 ? n.Targets[0] : null;
                    var next = n.Kind == NodeKind.ForEach && n.Targets.Count > 1 ? n.Targets[1] : null;
                    return cycle != null && next != null && known.TryGetValue(cycle, out var value) ? value : -1;
                }).ToArray();

                owner = new int[N];
                rank = new int[N];
                back = Array.Empty<int>().ToHashSet();
                roots = WalkFromRoots();
                preds = order.Select(i => Array.Empty<int>().ToList()).ToList();
                foreach (var source in order)
                {
                    foreach (var target in outs[source])
                    {
                        if (!back.Contains(source * N + target) && owner[source] == owner[target])
                            preds[target].Add(source);
                    }
                }
            }

            /// <summary>The same graph, shared, for a step that works on it.</summary>
            protected FlowGraph(FlowGraph graph)
            {
                code = graph.code;
                N = graph.N;
                order = graph.order;
                ix = graph.ix;
                oldX = graph.oldX;
                oldY = graph.oldY;
                outs = graph.outs;
                isLoop = graph.isLoop;
                isRaise = graph.isRaise;
                isSwitch = graph.isSwitch;
                isStart = graph.isStart;
                body = graph.body;
                owner = graph.owner;
                rank = graph.rank;
                back = graph.back;
                roots = graph.roots;
                preds = graph.preds;
            }

            // 2. Roots, in placement order: Start, exception handlers (left to right),
            //    then nodes nothing leads to. A depth-first walk from each root marks
            //    the loop-back connectors, which root owns each node and the order
            //    the walk reaches them in (it never depends on the model's order).
            private List<int> WalkFromRoots()
            {
                var state = new int[N];
                var ranks = 0;
                void Visit(int u, int root)
                {
                    state[u] = 1;
                    owner[u] = root;
                    rank[u] = ranks++;
                    foreach (var v in outs[u])
                    {
                        if (state[v] == 1) back.Add(u * N + v);
                        else if (state[v] == 0) Visit(v, root);
                    }
                    state[u] = 2;
                }
                var roots = order.Where(i => isStart[i])
                    .Concat(order.Where(i => code[i].Kind == NodeKind.ExceptionHandler)
                        .OrderBy(i => oldX[i]).ThenBy(i => oldY[i]).ThenBy(i => i))
                    .ToList();
                foreach (var root0 in roots) if (state[root0] == 0) Visit(root0, root0);
                var strays = order.Where(i => state[i] == 0).OrderBy(i => oldX[i]).ThenBy(i => oldY[i]).ThenBy(i => i)
                    .ToList();
                var fed = new bool[N];
                foreach (var source in order) foreach (var target in outs[source]) fed[target] = true;
                foreach (var stray in strays.Where(i => !fed[i]).Concat(strays))
                {
                    if (state[stray] == 0) { roots.Add(stray); Visit(stray, stray); }
                }
                return roots;
            }

            protected bool Reaches(int u, int goal, bool[] seen)
            {
                if (u == goal) return true;
                if (seen[u]) return false;
                seen[u] = true;
                return outs[u].Any(v => !back.Contains(u * N + v) && Reaches(v, goal, seen));
            }

            protected void Collect(int u, bool[] seen)
            {
                if (seen[u]) return;
                seen[u] = true;
                foreach (var v in outs[u]) if (!back.Contains(u * N + v)) Collect(v, seen);
            }

            // How many nodes only the branch from u to v leads to (not reached from u's other branches).
            protected int Own(int u, int v)
            {
                var (mine, others) = Branches(u, v);
                return order.Count(i => mine[i] && !others[i]);
            }

            // How many nodes the branch from u to v leads to that u's other branches also lead to.
            protected int Shared(int u, int v)
            {
                var (mine, others) = Branches(u, v);
                return order.Count(i => mine[i] && others[i]);
            }

            // The nodes the branch from u to v leads to, and those u's other branches lead to.
            private (bool[] Mine, bool[] Others) Branches(int u, int v)
            {
                var mine = new bool[N];
                Collect(v, mine);
                var others = new bool[N];
                foreach (var w in outs[u]) if (w != v) Collect(w, others);
                return (mine, others);
            }
        }
    }
}
