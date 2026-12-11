using System;
using System.Collections.Generic;
using System.Linq;

namespace ServiceStudioBridge.Layout
{
    public static partial class FlowLayout
    {
        /// <summary>
        /// 3a. The shape of a loop: a For Each, or a node a connector loops back
        ///     to (a loop built with an If). The nodes only its cycle leads to
        ///     are laid out together, as cells relative to that node, the head:
        ///     the arrangement with the lowest energy. A short cycle closes into a
        ///     ring of short connectors; a long one keeps flowing down, with one
        ///     long connector back. Found by placing the nodes one at a time next to their
        ///     neighbours and keeping the BEAM best partial arrangements.
        ///     <see cref="Cells"/> is { node, columns right of the head, half rows below it }.
        ///     The loop is left from its pivot, to the node after it: a For Each
        ///     is its own pivot. Any other loop is left from the node of its cycle
        ///     whose connector out of it leads to the most nodes (not to a Raise
        ///     Exception; nearest the head on a tie). When that isn't the head,
        ///     the pivot goes in the head's column below it, with the nodes that
        ///     lead only from one to the other between them, so that the flow
        ///     goes on down that column after the loop; every other node of the
        ///     loop goes to the right of it.
        /// </summary>
        private sealed class LoopBlock : FlowGraph
        {
            private readonly Placement grid;
            private readonly bool[] placed;
            private readonly int F;                         // the head
            private int pivot, after, centred;
            private List<int> members = [];                 // the head, then the nodes of the block
            private List<int[]> edges = [];                 // the block's connectors, as nodes
            private List<int> loops = [];                   // the nodes that lead back to the head
            private List<int> column = [];                  // the nodes that may go in the head's column
            private List<int> seq = [];                     // placement order: depth first, end nodes first
            private List<int> via = [];                     // the node each one was reached from
            private int m;                                  // nodes in the block, the head included
            private List<List<int>> within = [];            // per node (by seq), the For Each it stays right of
            private List<int[]> E = [];                     // the block's connectors, as indexes in seq
            private List<bool> cyc = [], leaf = [], isBack = [], fork = [], cycle = [];   // per connector
            private List<int> par = [];                     // per node (by seq), the index it was reached from
            private List<List<int>> nb = [];                // per node (by seq), its neighbours in the block

            /// <summary>The block's nodes as { node, columns right of the head, half rows below it }; empty when
            /// the loop can't be laid out as one.</summary>
            public int[][] Cells { get; }

            /// <summary>The block's connectors, as nodes; empty when there are no cells.</summary>
            public List<int[]> Edges { get; } = [];

            /// <summary>The node the loop is left from, and the node after the loop (-1 when none).</summary>
            public int Pivot => pivot;
            public int After => after;

            /// <summary>Half rows the block moved to centre on the head.</summary>
            public int Centred => centred;

            public LoopBlock(Placement grid, bool[] placed, int head) : base(grid)
            {
                this.grid = grid;
                this.placed = placed;
                F = head;
                pivot = F;
                after = -1;
                centred = 0;
                Cells = Lay();
            }

            private int[][] Lay()
            {
                var circuit = Circuit();
                var stack = isLoop[F] ? outs[F].Where(v => v != body[F] && !back.Contains(F * N + v)).ToList()
                    : Array.Empty<int>().ToList();
                if (!isLoop[F]) FindExit(circuit, stack);
                var inside = Inside(stack);
                if (isLoop[F] ? !inside.Contains(body[F]) : circuit.Count == 0 || !circuit.All(x => inside.Contains(x)))
                    return Array.Empty<int[]>();
                members = new[] { F }.Concat(inside.OrderBy(x => x)).ToList();
                Connect();
                var best = Search(false);
                if (best == null) return Array.Empty<int[]>();
                Edges.AddRange(edges);
                var flat = Flatten(ref best);
                var dys = seq.Select((x, i) => (flat ? 1 : 2) * best[2 + m + i]).ToArray();
                var centre = Centre(best, dys);
                return seq.Skip(1).Select((x, i) => new[] { x, best[3 + i], dys[i + 1] + centre }).ToArray();
            }

            // The cycle of a loop that isn't a For Each: every node that leads to a
            // connector back to the head without passing through the head,
            // through the cycles of the loops inside it too.
            private List<int> Circuit()
            {
                var reached = new bool[N];
                foreach (var v in outs[F]) if (!back.Contains(F * N + v)) Collect(v, reached);
                var circuit = Array.Empty<int>().ToList();
                var tracing = isLoop[F] ? Array.Empty<int>().ToList()
                    : order.Where(s => !placed[s] && back.Contains(s * N + F)).ToList();
                while (tracing.Count > 0)
                {
                    var x = tracing[tracing.Count - 1];
                    tracing.RemoveAt(tracing.Count - 1);
                    if (x == F || placed[x] || !reached[x] || circuit.Contains(x)) continue;
                    circuit.Add(x);
                    tracing.AddRange(order.Where(p => outs[p].Contains(x)));
                }
                return circuit.OrderBy(x => x).ToList();
            }

            // The pivot of a loop that isn't a For Each, and the node after the loop: the connector out of the cycle
            // that leads to the most nodes.
            private void FindExit(List<int> circuit, List<int> stack)
            {
                var hops = order.Select(i => N).ToArray();
                hops[F] = 0;
                var queue = new[] { F }.ToList();
                for (var head = 0; head < queue.Count; head++)
                {
                    foreach (var v in outs[queue[head]])
                    {
                        if (circuit.Contains(v) && hops[v] == N) { hops[v] = hops[queue[head]] + 1; queue.Add(v); }
                    }
                }
                int Count(int t)
                {
                    var seen = new bool[N];
                    Collect(t, seen);
                    return order.Count(i => seen[i] && !placed[i]);
                }
                var exit = new[] { F }.Concat(circuit)
                    .SelectMany(a => outs[a]
                        .Where(t => t != F && !circuit.Contains(t) && !placed[t] && !back.Contains(a * N + t))
                        .Select(t => new[] { a, t }))
                    .OrderBy(e => isRaise[e[1]] ? 1 : 0).ThenBy(e => -Count(e[1])).ThenBy(e => hops[e[0]])
                    .ThenBy(e => rank[e[0]]).ThenBy(e => outs[e[0]].IndexOf(e[1])).FirstOrDefault();
                if (exit != null) { pivot = exit[0]; after = exit[1]; stack.Add(exit[1]); }
            }

            // The nodes the cycle leads to and the way out of the loop doesn't, with nothing outside leading in.
            private List<int> Inside(List<int> stack)
            {
                var start = isLoop[F] ? new[] { body[F] }.ToList()
                    : outs[F].Where(v => !back.Contains(F * N + v)).ToList();
                var inside = Spread(start, x => x == F || placed[x]);
                var beyond = Spread(stack, x => false);
                inside = inside.Where(x => !beyond.Contains(x)).ToList();
                for (var again = true; again;)
                {
                    again = false;
                    foreach (var x in inside.ToList())
                        if (preds[x].Any(p => p != F && !inside.Contains(p))) { inside.Remove(x); again = true; }
                }
                return inside;
            }

            // The nodes reached from the stack's, depth first, loop-back connectors left out, in the order reached;
            // a node that stops is left out and not gone past.
            private List<int> Spread(List<int> stack, Func<int, bool> stop)
            {
                var found = Array.Empty<int>().ToList();
                while (stack.Count > 0)
                {
                    var x = stack[stack.Count - 1];
                    stack.RemoveAt(stack.Count - 1);
                    if (stop(x) || found.Contains(x)) continue;
                    found.Add(x);
                    stack.AddRange(outs[x].Where(v => !back.Contains(x * N + v)));
                }
                return found;
            }

            // The block's connectors and what the search needs to know of each node and connector.
            private void Connect()
            {
                edges = members
                    .SelectMany(a => outs[a].Where(b => b != a && members.Contains(b)).Select(b => new[] { a, b }))
                    .ToList();
                loops = new[] { F }.ToList();
                for (var grew = true; grew;)
                {
                    grew = false;
                    foreach (var e in edges)
                        if (loops.Contains(e[1]) && !loops.Contains(e[0])) { loops.Add(e[0]); grew = true; }
                }
                // The nodes that may go in the head's column: from the head to the pivot.
                column = Array.Empty<int>().ToList();
                if (pivot != F)
                {
                    for (var x = F; ;)
                    {
                        var nexts = outs[x].Where(v => members.Contains(v) && !back.Contains(x * N + v)).ToList();
                        if (nexts.Count != 1 || nexts[0] == pivot || preds[nexts[0]].Count != 1) break;
                        x = nexts[0];
                        column.Add(x);
                    }
                    column.Add(pivot);
                }
                seq = new[] { F }.ToList();
                via = new[] { F }.ToList();
                void Walk(int u)
                {
                    foreach (var v in outs[u].OrderBy(t => outs[t].Count == 0 ? 0 : 1))
                        if (!seq.Contains(v) && members.Contains(v)) { seq.Add(v); via.Add(u); Walk(v); }
                }
                Walk(F);
                foreach (var x in members) if (!seq.Contains(x)) { seq.Add(x); via.Add(F); }
                m = seq.Count;
                // The body of a For Each inside the loop (the nodes only its cycle leads
                // to) stays to the right of that For Each, as a loop's block does.
                within = seq.Select(x => Array.Empty<int>().ToList()).ToList();
                foreach (var L in members)
                {
                    if (L == F || !isLoop[L] || body[L] < 0 || !members.Contains(body[L])) continue;
                    var fromCycle = new bool[N];
                    fromCycle[L] = true;
                    Collect(body[L], fromCycle);
                    var fromNext = new bool[N];
                    foreach (var v in outs[L]) if (v != body[L] && !back.Contains(L * N + v)) Collect(v, fromNext);
                    foreach (var x in members)
                        if (x != L && fromCycle[x] && !fromNext[x]) within[seq.IndexOf(x)].Add(seq.IndexOf(L));
                }
                E = edges.Select(e => new[] { seq.IndexOf(e[0]), seq.IndexOf(e[1]) }).ToList();
                cyc = edges.Select(e => loops.Contains(e[0]) && loops.Contains(e[1])).ToList();
                // An end node of an If or Switch, and every connector of a plain chain that ends
                // separately from one (as outside a loop), runs to the right along the row.
                var tail = Array.Empty<int>().ToHashSet();
                foreach (var a in members)
                {
                    if (outs[a].Count <= 1) continue;
                    foreach (var v in outs[a])
                    {
                        var chain = grid.Chain(a, v);
                        if (chain.Length < 2 || !chain.All(x => members.Contains(x))) continue;
                        tail.Add(a * N + chain[0]);
                        for (var q = 0; q + 1 < chain.Length; q++) tail.Add(chain[q] * N + chain[q + 1]);
                    }
                }
                leaf = edges
                    .Select(e => outs[e[1]].Count == 0 && outs[e[0]].Count > 1 || tail.Contains(e[0] * N + e[1]))
                    .ToList();
                isBack = edges.Select(e => back.Contains(e[0] * N + e[1])).ToList();
                fork = edges.Select(e => outs[e[0]].Count > 1 && !isLoop[e[0]] || outs[e[1]].Count > 1 && !isLoop[e[1]])
                    .ToList();
                cycle = edges.Select(e => isLoop[e[0]] ? body[e[0]] == e[1] : e[0] == pivot && loops.Contains(e[1]))
                    .ToList();
                par = via.Select(x => seq.IndexOf(x)).ToList();
                nb = seq.Select(x => Array.Empty<int>().ToList()).ToList();
                foreach (var e in E)
                {
                    if (!nb[e[0]].Contains(e[1])) nb[e[0]].Add(e[1]);
                    if (!nb[e[1]].Contains(e[0])) nb[e[1]].Add(e[0]);
                }
            }

            // A state is { sort key, energy, x of each node, y of each node }. A search
            // that finds no free cell for a node starts again keeping four times as
            // many arrangements; null when that finds none either. In two rows
            // (squat), every node but the head goes in the row half a row above the
            // head's or the one half a row below: y counts half rows, a connector
            // costs what it does as drawn, and none may come within half a cell of
            // a node it doesn't join.
            private int[]? Search(bool squat)
            {
                var ys = squat ? 1 : 2;                      // half rows per step of y
                var states = new[] { new int[2 + 2 * m] }.ToList();
                var width = BEAM;
                for (var i = 1; i < m; i++)
                {
                    var bound = Bounds(i);
                    var mine = E.Select((e, k) => k)
                        .Where(k => (E[k][0] == i && E[k][1] < i) || (E[k][1] == i && E[k][0] < i)).ToList();
                    var old = E.Select((e, k) => k).Where(k => E[k][0] < i && E[k][1] < i).ToList();
                    var next = Array.Empty<int>().Select(q => Array.Empty<int>()).ToList();
                    foreach (var s in states)
                    {
                        foreach (var cand in Candidates(s, i, squat))
                        {
                            var cx = cand / 100000;
                            var cy = cand % 100000 - 50000;
                            var taken = false;
                            for (var j = 0; j < i; j++) if (s[2 + j] == cx && s[2 + m + j] == cy) taken = true;
                            if (taken) continue;
                            var t = s.ToArray();
                            t[2 + i] = cx;
                            t[2 + m + i] = cy;
                            if (old.Any(k => On(
                                squat, t[2 + E[k][0]], t[2 + m + E[k][0]], t[2 + E[k][1]], t[2 + m + E[k][1]], cx, cy)))
                                continue;
                            if (!TryCost(t, i, mine, old, ys, squat, out var cost)) continue;
                            var hint = Hint(t, i, bound, cx, cy, ys);
                            t[1] = s[1] + cost;
                            t[0] = t[1] + hint;
                            next.Add(t);
                        }
                    }
                    if (next.Count == 0 && width > BEAM) return null;
                    if (next.Count == 0)
                    {
                        width = 4 * BEAM;
                        states = new[] { new int[2 + 2 * m] }.ToList();
                        i = 0;
                        continue;
                    }
                    states = next.OrderBy(s => s[0]).Take(width).ToList();
                }
                return states.OrderBy(s => s[1]).First();
            }

            private static bool On(bool squat, int ax, int ay, int bx, int by, int cx, int cy)
            {
                return squat ? Near(ax, ay, bx, by, cx, cy) : Through(ax, ay, bx, by, cx, cy);
            }

            // bound[j]: connectors between node i and the placed node j, through nodes not placed yet
            private int[] Bounds(int i)
            {
                var dist = seq.Select(x => -1).ToArray();
                var bound = seq.Select(x => -1).ToArray();
                dist[i] = 0;
                var queue = new[] { i }.ToList();
                for (var head = 0; head < queue.Count; head++)
                {
                    foreach (var n in nb[queue[head]])
                    {
                        if (n < i) { if (bound[n] < 0) bound[n] = dist[queue[head]] + 1; }
                        else if (dist[n] < 0) { dist[n] = dist[queue[head]] + 1; queue.Add(n); }
                    }
                }
                return bound;
            }

            // candidate cells: STEPS away from a placed neighbour (in two rows: up to two columns
            // either way, in either row), right of the head's column; a cell is x * 100000 + y + 50000.
            // The pivot of a loop that isn't left from its head goes in the head's column, below the
            // nodes already there, and so may the nodes between them.
            private List<int> Candidates(int[] s, int i, bool squat)
            {
                var low = 0;
                for (var j = 1; j < i; j++) if (s[2 + j] == 0 && s[2 + m + j] > low) low = s[2 + m + j];
                var down = column.Contains(seq[i]);
                var steps = squat
                    ? nb[i].Where(n => n < i).SelectMany(n => new[] { -2, -1, 0, 1, 2 }
                        .SelectMany(d => new[] { -1, 1 }.Select(y => (s[2 + n] + d) * 100000 + y + 50000)))
                    : nb[i].Where(n => n < i)
                        .SelectMany(n => STEPS.Select(d => (s[2 + n] + d[0]) * 100000 + s[2 + m + n] + d[1] + 50000));
                return steps
                    .Where(c => (seq[i] != pivot && c / 100000 >= 1 || down && c >= 50000 + low + 1 && c < 100000)
                        && within[i].All(j => j >= i || c / 100000 > s[2 + j]))
                    .Distinct().OrderBy(c => Abs(c % 100000 - 50000)).ThenBy(c => -(c % 100000)).ThenBy(c => c / 100000)
                    .ToList();
            }

            // The energy node i's connectors to the nodes placed before it add, in the state t; false when one of
            // them runs through (squat: within half a cell of) a node.
            private bool TryCost(int[] t, int i, List<int> mine, List<int> old, int ys, bool squat, out int cost)
            {
                cost = 0;
                foreach (var k in mine)
                {
                    var a = E[k][0];
                    var b = E[k][1];
                    // dy in half rows; cheb, the cells it spans, in half cells
                    var dx = t[2 + b] - t[2 + a];
                    var dy = ys * (t[2 + m + b] - t[2 + m + a]);
                    for (var j = 0; j < i; j++)
                        if (On(squat, t[2 + a], t[2 + m + a], t[2 + b], t[2 + m + b], t[2 + j], t[2 + m + j]))
                            return false;
                    var cheb = Max(2 * Abs(dx), Abs(dy));
                    if (!(leaf[k] && dx == 1 && dy == 0))
                    {
                        cost += (leaf[k] ? LEAF : 0) + LATERAL * Abs(dx);
                        if (cheb > 2)
                        {
                            cost += (isBack[k] ? LONGBACK * Min(cheb - 2, 2 * BACKCAP)
                                    : (dx == 0 || dy == 0 ? STRAIGHT : LONG) * (cheb - 2)) / 2
                                + (dx == 0 || dy == 0 || 2 * Abs(dx) == Abs(dy) ? 0 : OFFAXIS);
                        }
                        if (dy < 0 && !isBack[k]) cost += (cyc[k] ? CLIMB : UP) * -dy / 2;
                        if (dy > 0 && cycle[k]) cost += DIVE;
                        if (fork[k] && dx != 0 && dy != 0) cost += FORKDIAG;
                    }
                    if (isBack[k] && a == i) cost -= Pressure(t, i, b, ys);
                    foreach (var k2 in old.Concat(mine.Where(q => q < k))) cost += Meeting(t, k, k2);
                }
                return true;
            }

            // The reward for the area enclosed by the cycle the connector back from node i to b closes.
            private int Pressure(int[] t, int i, int b, int ys)
            {
                // twice the area enclosed by the cycle this connector closes
                var area = 0;
                var node = i;
                var hops = 0;
                while (node != b && hops < m)
                {
                    var prev = par[node];
                    area += t[2 + prev] * t[2 + m + node] - t[2 + node] * t[2 + m + prev];
                    node = prev;
                    hops++;
                }
                if (node != b) return 0;
                area = Abs(area + t[2 + i] * t[2 + m + b] - t[2 + b] * t[2 + m + i]) * ys / 2;
                return PRESSURE * (area < AREACAP ? area : AREACAP);
            }

            // What connector k costs against connector k2: a crossing, and the bend where two loop connectors meet.
            private int Meeting(int[] t, int k, int k2)
            {
                var cost = 0;
                var a = E[k][0];
                var b = E[k][1];
                var a2 = E[k2][0];
                var b2 = E[k2][1];
                if (Crosses(
                    t[2 + a], t[2 + m + a], t[2 + b], t[2 + m + b], t[2 + a2], t[2 + m + a2], t[2 + b2], t[2 + m + b2]))
                    cost += CROSS;
                // At a For Each inside the loop, only the path through it (in from
                // before it, on to the node after it) and its own cycle (back in
                // from its body, out along Cycle) bend: as for a loop on its own,
                // the way into it doesn't turn into its Cycle.
                var first = b2 == a ? k2 : k;
                var second = b2 == a ? k : k2;
                var joint = E[first][1];
                if (cyc[k] && cyc[k2] && (b2 == a || b == a2)
                    && !(joint != 0 && isLoop[seq[joint]] && isBack[first] != cycle[second]))
                {
                    var turn = Abs(
                        Dir(t[2 + E[first][1]] - t[2 + E[first][0]], t[2 + m + E[first][1]] - t[2 + m + E[first][0]])
                        - Dir(
                            t[2 + E[second][1]] - t[2 + E[second][0]],
                            t[2 + m + E[second][1]] - t[2 + m + E[second][0]]));
                    if (turn > 4) turn = 8 - turn;
                    cost += BEND * turn * turn;
                }
                return cost;
            }

            // What keeps the search near the nodes node i is joined to through nodes not placed yet.
            private int Hint(int[] t, int i, int[] bound, int cx, int cy, int ys)
            {
                var hint = 0;
                for (var j = 0; j < i; j++)
                {
                    if (bound[j] < 0) continue;
                    var gap = Max(2 * Abs(t[2 + j] - cx), ys * Abs(t[2 + m + j] - cy)) - 2 * bound[j];
                    if (gap > 0) hint += (isLoop[seq[j]] || j == 0 ? LONGBACK * Min(gap, 2 * BACKCAP) : FAR * gap) / 2;
                }
                return hint;
            }

            private int Crossings(int[] s)
            {
                var n = 0;
                for (var k = 0; k < E.Count; k++)
                {
                    for (var k2 = k + 1; k2 < E.Count; k2++)
                    {
                        if (Crosses(s[2 + E[k][0]], s[2 + m + E[k][0]], s[2 + E[k][1]], s[2 + m + E[k][1]],
                            s[2 + E[k2][0]], s[2 + m + E[k2][0]], s[2 + E[k2][1]], s[2 + m + E[k2][1]]))
                            n++;
                    }
                }
                return n;
            }

            // Half height: the block is drawn half as tall, its rows becoming half
            // rows, when every node stays at least a row from the others in its
            // column (the head's included) and no connector comes within half a
            // cell of a node it wasn't that close to before. So a ring of
            // For Each → A → B → C → back is a flat diamond, A half a row above
            // the For Each's row, B on it and C half a row below.
            // Two rows: a For Each's ring that takes three rows or more (with no
            // loop inside it) goes in the two half-height rows beside the For Each
            // instead, when the search finds an arrangement there that costs at
            // most SQUAT more and crosses no more connectors. So For Each → A → If
            // (True: B → C; False: C) → D → back has A, the If and B along the top
            // row and D and C along the bottom one, not C on the For Each's row and
            // D a row below it.
            private bool Flatten(ref int[] best)
            {
                var flat = true;
                for (var i = 0; i < m; i++)
                    for (var j = i + 1; j < m; j++)
                        if (best[2 + i] == best[2 + j] && Abs(best[2 + m + i] - best[2 + m + j]) < 2) flat = false;
                foreach (var e in E)
                {
                    for (var j = 0; j < m && flat; j++)
                    {
                        int ax = best[2 + e[0]], ay = best[2 + m + e[0]], bx = best[2 + e[1]], by = best[2 + m + e[1]];
                        if (j != e[0] && j != e[1] && Near(ax, ay, bx, by, best[2 + j], best[2 + m + j])
                            && !Near(ax, 2 * ay, bx, 2 * by, best[2 + j], 2 * best[2 + m + j]))
                            flat = false;
                    }
                }
                if (!flat && isLoop[F] && pivot == F && members.All(x => x == F || !isLoop[x]))
                {
                    var top = 0;
                    var bottom = 0;
                    for (var i = 1; i < m; i++)
                    {
                        top = Min(top, best[2 + m + i]);
                        bottom = Max(bottom, best[2 + m + i]);
                    }
                    if (bottom - top >= 2)
                    {
                        var squat = Search(true);
                        if (squat != null && squat[1] <= best[1] + SQUAT && Crossings(squat) <= Crossings(best))
                        {
                            best = squat;
                            flat = true;
                        }
                    }
                }
                return flat;
            }

            // Centred: when the For Each's connectors in the block (its Cycle and
            // the ones back to it) reach a row further below its row than above it,
            // the block moves half a row up so they mirror each other, unless that
            // turns a straight connector of an If or Switch diagonal or brings a
            // connector within half a cell of a node (and, in Place, unless it would
            // then go lower). So For Each → A → B → back is a flat triangle, A half a
            // row above the For Each's row and B half a row below. Never down: half
            // a row lower at the bottom would push a node below it down a whole row.
            private int Centre(int[] best, int[] dys)
            {
                var centre = 0;
                if (!isLoop[F] || m <= 1) return centre;
                var ends = E.Where(e => e[0] == 0 || e[1] == 0).Select(e => dys[e[0] == 0 ? e[1] : e[0]]).ToList();
                var lowest = ends.Min();
                var highest = ends.Max();
                var move = lowest + highest == 2 ? -1 : 0;
                var keeps = move != 0;
                for (var k = 0; k < E.Count && keeps; k++)
                {
                    if (E[k][0] != 0 && E[k][1] != 0) continue;
                    var other = E[k][0] == 0 ? E[k][1] : E[k][0];
                    if (fork[k] && dys[other] == 0) keeps = false;
                    for (var j = 1; j < m && keeps; j++)
                    {
                        if (j != other && Near(0, 0, best[2 + other], dys[other] + move, best[2 + j], dys[j] + move)
                            && !Near(0, 0, best[2 + other], dys[other], best[2 + j], dys[j]))
                            keeps = false;
                    }
                }
                if (keeps) centre = move;
                centred = centre;
                return centre;
            }
        }
    }
}
