using System;
using System.Collections.Generic;
using System.Linq;

namespace ServiceStudioBridge.Layout
{
    public static partial class FlowLayout
    {
        /// <summary>
        /// 3. Placement on a grid of columns and rows: loops as blocks (<see cref="LoopBlock"/>, 3a), everything else
        /// by rule, one node at a time (<see cref="PlaceStep"/>, 3b).
        /// </summary>
        private sealed class Placement : FlowGraph
        {
            private readonly int[] col, row;
            private readonly bool[] placed;
            private readonly bool[] ringed;                 // placed as part of a For Each loop's block
            private readonly bool[] half;                   // a branch of a split If (3b): drawn half a column left
                                                            // of its column
            private readonly bool[] early;                  // a Raise Exception placed aside before every node
                                                            // leading to it (3b)
            private readonly int[] free;                    // per column, the first free half row: a row below its
                                                            // lowest node
            private int top = -ROOT_GAP;                    // rightmost column used so far
            private int reach;                              // rightmost column used by the branch being placed
            private readonly List<int[]> drawn = [];        // connectors with both ends placed: column, row,
                                                            // column, row

            public Placement(FlowGraph graph) : base(graph)
            {
                col = new int[N];
                row = new int[N];
                placed = new bool[N];
                ringed = new bool[N];
                half = new bool[N];
                early = new bool[N];
                free = new int[(N + 2) * (ROOT_GAP + 2)];
            }

            public int[] Columns => col;
            public bool[] HalfLeft => half;

            /// <summary>Places every node: each root's flow, then whatever no root leads to.</summary>
            public void PlaceAll()
            {
                foreach (var root0 in roots)
                    if (!placed[root0]) { reach = 0; Place(root0, top + ROOT_GAP, 0, false, false); }
                foreach (var rest in order)
                    if (!placed[rest]) { reach = 0; Place(rest, top + ROOT_GAP, 0, false, false); }
            }

            /// <summary>The nodes' positions in model units, from their cells.</summary>
            public (int[] X, int[] Y) Positions()
            {
                var newX = order.Select(i => isStart[i] ? START_X
                    : X0 + (int)FloorDiv(2L * PITCH_N * col[i] - (half[i] ? PITCH_N : 0) + PITCH_D, 2 * PITCH_D))
                    .ToArray();
                var newY = order.Select(i => isStart[i] ? START_Y : (PITCH_N * (row[i] + 1) + PITCH_D) / (2 * PITCH_D))
                    .ToArray();
                return (newX, newY);
            }

            /// <summary>Moves the nodes to their new positions; says how many moved.</summary>
            public int Move(int[] newX, int[] newY)
            {
                var moved = 0;
                foreach (var i in order)
                {
                    if (oldX[i] != newX[i] || oldY[i] != newY[i]) { moved++; code[i].X = newX[i]; code[i].Y = newY[i]; }
                }
                return moved;
            }

            private void Place(int u, int c, int wanted, bool across, bool level)
            {
                new PlaceStep(this, u, c, wanted, across, level).Run();
            }

            // The nodes of a plain chain from v, a branch of u, that ends separately:
            // each leads to at most one node, nothing else leads into it, none is a
            // For Each, and the last leads nowhere (End, Raise Exception). Empty when
            // the branch from v isn't one.
            public int[] Chain(int u, int v)
            {
                var chain = Array.Empty<int>().ToList();
                for (int p = u, x = v; ; p = x, x = outs[x][0])
                {
                    if (placed[x] || chain.Contains(x) || isLoop[x] || preds[x].Count != 1 || preds[x][0] != p
                        || outs[x].Count > 1 || outs[x].Any(y => back.Contains(x * N + y)))
                        return Array.Empty<int>();
                    chain.Add(x);
                    if (outs[x].Count == 0) return chain.ToArray();
                }
            }

            // The nodes of a plain chain from v, a branch of u, that rejoins u's other
            // branches: each leads to exactly one node, nothing else leads into it,
            // none is a For Each, and the last leads to a node another branch of u
            // also leads to. Empty when the branch from v isn't one.
            private int[] Rejoin(int u, int v)
            {
                var others = new bool[N];
                foreach (var w in outs[u]) if (w != v) Collect(w, others);
                var chain = Array.Empty<int>().ToList();
                for (int p = u, x = v; ; p = x, x = outs[x][0])
                {
                    if (others[x]) return chain.ToArray();
                    if (placed[x] || chain.Contains(x) || isLoop[x] || preds[x].Count != 1 || preds[x][0] != p
                        || outs[x].Count != 1 || back.Contains(x * N + outs[x][0]))
                        return Array.Empty<int>();
                    chain.Add(x);
                }
            }

            // True when a chain can run along row r from column c0: every cell is free
            // and no drawn connector runs through or right beside one.
            private bool Fits(int[] chain, int c0, int r)
            {
                return chain.Select((x, i) => c0 + i)
                    .All(k => free[k] <= r && !drawn.Any(s => Near(s[0], s[1], s[2], s[3], k, r)));
            }

            /// <summary>
            /// 3b. One node placed by rule, with the loop block it brings along, then what it leads to.
            /// across: u is a node of a chain running along its row, so its next node
            /// goes one column to the right instead of one row down. level: u is a
            /// branch of a Switch's fan, which stays on its row unless a connector
            /// would run exactly through it.
            /// </summary>
            private sealed class PlaceStep : FlowGraph
            {
                private readonly Placement grid;
                private readonly int[] col, row;
                private readonly bool[] placed, ringed, half, early;
                private readonly int[] free;
                private readonly List<int[]> drawn;
                private readonly int u;
                private int c, wanted;
                private readonly bool across, level;
                private bool join;
                private int[][] block = [];
                private List<int[]> links = [];
                private int loopPivot, loopNext, loopCentre;
                private bool[] inBlock = [];
                private int[] dxOf = [], dyOf = [];
                private List<int> ready = [], waiting = [];
                private bool detour;
                private int spine = -1, aside = -1;
                private List<int> fan = [];
                private List<int> sides = [];
                private bool pending;
                private int[] lean = [];
                private int r;
                private List<int> ends = [];

                public PlaceStep(Placement grid, int u, int c, int wanted, bool across, bool level) : base(grid)
                {
                    this.grid = grid;
                    col = grid.col;
                    row = grid.row;
                    placed = grid.placed;
                    ringed = grid.ringed;
                    half = grid.half;
                    early = grid.early;
                    free = grid.free;
                    drawn = grid.drawn;
                    this.u = u;
                    this.c = c;
                    this.wanted = wanted;
                    this.across = across;
                    this.level = level;
                }

                private int top { get => grid.top; set => grid.top = value; }
                private int reach { get => grid.reach; set => grid.reach = value; }

                private int[] Chain(int a, int v) => grid.Chain(a, v);
                private int[] Rejoin(int a, int v) => grid.Rejoin(a, v);
                private bool Fits(int[] chain, int c0, int q) => grid.Fits(chain, c0, q);
                private void Place(int v, int at, int from, bool along, bool fanned) =>
                    grid.Place(v, at, from, along, fanned);

                public void Run()
                {
                    FindJoin();
                    TakeLoop();
                    SortTargets();
                    // A branch is a detour when it rejoins a target still waiting for
                    // another branch and that join will stay in this column. A join that a
                    // node already placed further left also leads to goes in that column
                    // instead, so it doesn't stop the flow going down here.
                    detour = waiting.Any(w => !preds[w].Any(p => placed[p] && col[p] < c)
                        && ready.Any(v => Reaches(v, w, new bool[N])));
                    ChooseSpine();
                    sides = ready.Where(v => v != spine).ToList();
                    ChooseLean();
                    r = Row();
                    if (join) PushBranchesDown();
                    SettleRow();
                    foreach (var end in ends) drawn.Add(new[] { col[end], row[end], c, r });
                    col[u] = c;
                    row[u] = r;
                    placed[u] = true;
                    free[c] = r + 2;
                    if (join && outs[u].Count == 0) LevelBranches();
                    if (c > top) top = c;
                    if (c > reach) reach = c;
                    PlaceBlock();
                    if (isSwitch[u]) { PlaceFan(); return; }
                    var split = Split();
                    PlaceSides(split);
                    if (spine >= 0 && !placed[spine])
                        Place(spine, across ? c + 1 : c, across ? r : r + 2, across, false);
                }

                // A node where branches join goes in the leftmost column of the nodes
                // leading to it: below those in its own column, and level with the
                // last node of a branch in the next column. An end where branches
                // join (it leads nowhere: End, Raise Exception) whose branches come
                // from three columns goes in the middle one instead, when that column
                // is free down to there, a branch in it is its lowest node, and each
                // branch on either side is level with it or can move down to be
                // (below): under the middle branch, level with the other two.
                private void FindJoin()
                {
                    join = preds[u].Count > 1 && !early[u];
                    if (!join) return;
                    var jl = preds[u].Min(p => col[p]);
                    var jh = preds[u].Max(p => col[p]);
                    c = outs[u].Count == 0 && jh - jl == 2 && free[jl + 1] <= JoinRow(jl + 1)
                        && preds[u].All(p => col[p] != jl + 1 || free[jl + 1] == row[p] + 2)
                        && preds[u].All(p => col[p] == jl + 1 || row[p] == JoinRow(jl + 1) || Movable(p)) ? jl + 1 : jl;
                    wanted = JoinRow(c);
                }

                private int JoinRow(int k)
                {
                    var q = preds[u].Max(p => Abs(col[p] - k) == 1 ? row[p] : row[p] + 2);
                    return q + (q & 1);
                }

                // Movable: a node that can move down its column, as the last node of
                // a branch into an end: it leads only there, isn't part of a loop's
                // block, every connector into it comes straight down its column, and
                // nothing is below it in its column.
                private bool Movable(int p)
                {
                    return !isLoop[p] && !ringed[p] && !half[p] && outs[p].Count == 1 && preds[p].Count > 0
                        && preds[p].All(q => col[q] == col[p] && row[q] < row[p]) && free[col[p]] == row[p] + 2;
                }

                // A For Each, or a node a connector loops back to, brings its loop along as one block.
                private void TakeLoop()
                {
                    var loop = isLoop[u] ? (body[u] >= 0 && !placed[body[u]] ? new LoopBlock(grid, placed, u) : null)
                        : order.Any(s => !placed[s] && back.Contains(s * N + u))
                            ? new LoopBlock(grid, placed, u) : null;
                    block = loop?.Cells ?? Array.Empty<int[]>();
                    links = block.Length > 0 ? loop!.Edges.ToList() : new List<int[]>();
                    loopPivot = block.Length > 0 ? loop!.Pivot : -1;
                    loopNext = block.Length > 0 ? loop!.After : -1;
                    loopCentre = block.Length > 0 ? loop!.Centred : 0;
                    inBlock = new bool[N];
                    dxOf = new int[N];
                    dyOf = new int[N];
                    foreach (var b in block) { inBlock[b[0]] = true; dxOf[b[0]] = b[1]; dyOf[b[0]] = b[2]; }
                }

                // Targets this node can place now, and targets still waiting for another branch.
                // A check that raises an exception later checks also raise: an If
                // whose branches are a Raise Exception still waiting for other nodes
                // and one node that leads straight down to all of them (each node on
                // the way has nothing else leading into it, isn't part of a loop, and
                // leads on to one node besides the exception), when the flow goes on
                // past them (to another end). The exception is placed now, as a side
                // branch, so the checks go on down this column, the exception beside
                // the first, and the later checks' connectors run back up to it,
                // rather than the flow stepping right around it at every check.
                private void SortTargets()
                {
                    ready = outs[u].Where(v => !placed[v] && !inBlock[v] && !back.Contains(u * N + v)
                        && preds[v].All(p => p == u || placed[p] || inBlock[p])).ToList();
                    waiting = outs[u]
                        .Where(v => !placed[v] && !inBlock[v] && !back.Contains(u * N + v) && !ready.Contains(v))
                        .ToList();
                    if (isSwitch[u] || isLoop[u] || block.Length != 0 || outs[u].Count != 2 || ready.Count != 1
                        || waiting.Count != 1)
                        return;
                    var w = waiting[0];
                    var reached = new bool[N];
                    Collect(ready[0], reached);
                    if (isRaise[w] && outs[w].Count == 0 && Straight(ready[0], w)
                        && order.Any(e => reached[e] && e != w && outs[e].Count == 0))
                    {
                        early[w] = true;
                        waiting.Clear();
                        ready = outs[u].Where(v => !placed[v] && !back.Contains(u * N + v)).ToList();
                    }
                }

                private bool Straight(int v, int w)
                {
                    var need = preds[w].Where(p => p != u).ToList();
                    for (int x = v, steps = 0; steps < N; steps++)
                    {
                        if (placed[x] || inBlock[x] || isLoop[x] || preds[x].Count != 1
                            || outs[x].Any(y => back.Contains(x * N + y))
                            || order.Any(s => back.Contains(s * N + x)))
                            return false;
                        need.Remove(x);
                        if (need.Count == 0) return true;
                        var next = outs[x].Where(y => y != w).ToList();
                        if (next.Count != 1) return false;
                        x = next[0];
                    }
                    return false;
                }

                // The spine continues straight down; every other ready target is a side
                // branch. After a For Each, or a loop this node is the pivot of, the
                // node after the loop continues down. Otherwise, of the ready targets
                // that aren't a Raise Exception, the one with the most nodes of its
                // own continues down (so a short branch, such as an early exit, is the
                // one to the right); on a tie, the last one (False). A branch that rejoins the
                // other as a plain chain continues down instead (the shortest such;
                // on a tie, the last): the other branch goes to the right, starting
                // on this node's row, so it ends beside the join rather than far
                // above it, and the join stays in this column below the chain. There
                // is no spine when a branch is a detour.
                // A Switch fans its branches out instead, side by side on the row below
                // it. First the branches that rejoin (that lead to a node another
                // branch also leads to), in branch order; when none does, the one
                // with the most nodes of its own, where the flow goes on (on a tie,
                // the first). Then the other branches, in branch order, and last the
                // ones that end separately: a plain chain to an End or Raise
                // Exception. The first goes straight down, or one column to the right
                // when a detour's join stays in this column, and then on the Switch's
                // own row when it is the only one. One branch that ends separately goes
                // aside instead, to the right on the Switch's own row, as at an If,
                // when another branch goes on: the shortest, on a tie the last, and
                // only when it is no longer than the longest branch that goes on.
                private void ChooseSpine()
                {
                    if (isLoop[u]) spine = ready.Where(v => v != body[u]).DefaultIfEmpty(-1).Last();
                    else if (loopPivot == u) spine = ready.Contains(loopNext) ? loopNext : -1;
                    else if (isSwitch[u])
                    {
                        var exits = ready.Where(v => Chain(u, v).Length > 0).ToList();
                        var going = ready.Where(v => !exits.Contains(v) && preds[v].Count == 1).ToList();
                        var longest = going.Select(v => Own(u, v)).DefaultIfEmpty(0).Max();
                        aside = exits.Where(v => Chain(u, v).Length <= longest).OrderBy(v => Chain(u, v).Length)
                            .ThenBy(v => -outs[u].IndexOf(v)).DefaultIfEmpty(-1).First();
                        var lead = going.Where(v => Shared(u, v) > 0).ToList();
                        if (lead.Count == 0)
                            lead = going.OrderBy(v => -Own(u, v)).ThenBy(v => outs[u].IndexOf(v)).Take(1).ToList();
                        fan = lead.Concat(going.Where(v => !lead.Contains(v))).Concat(exits.Where(v => v != aside))
                            .ToList();
                        if (!detour && fan.Count > 0) spine = fan[0];
                    }
                    else if (!detour)
                    {
                        var pool = outs[u].Count < 2 || outs[u].All(v => isRaise[v]) ? ready
                            : ready.Where(v => !isRaise[v]).ToList();
                        var rejoining = pool.Count > 1 ? pool.Where(v => Rejoin(u, v).Length > 0).ToList()
                            : pool.Take(0).ToList();
                        spine = rejoining.Count > 0
                            ? rejoining.OrderBy(v => Rejoin(u, v).Length).ThenBy(v => -outs[u].IndexOf(v)).First()
                            : pool.OrderBy(v => outs[v].Count == 0 ? 0 : 1).ThenBy(v => Own(u, v))
                                .ThenBy(v => outs[u].IndexOf(v)).DefaultIfEmpty(-1).Last();
                    }
                }

                // Row: below whatever is already in this column and, when this node
                // has side branches, below everything already placed to its right.
                // A single side branch that is a plain chain, ending separately or
                // rejoining, only needs its own cells: the first row where the next
                // column is free from there down (or, for a chain that runs along the
                // row, where its cells on the row are free) and no drawn connector
                // runs through or right beside a cell of the chain. So the node after
                // a loop goes right below the loop's nodes in the next column, not
                // below the whole loop. Only when no node placed to its right still
                // leads to a node not placed yet: that connector, drawn later, would
                // come down past the chain.
                private void ChooseLean()
                {
                    pending = order.Any(p => placed[p] && col[p] > c
                        && outs[p].Any(t => t != u && !placed[t] && !back.Contains(p * N + t)));
                    lean = isSwitch[u] || sides.Count != 1 || pending ? Array.Empty<int>()
                        : Chain(u, sides[0]).Length > 0 ? Chain(u, sides[0]) : Rejoin(u, sides[0]);
                }

                private bool Lean(int q)
                {
                    if (lean.Length > 1 && Chain(u, sides[0]).Length > 0 && Fits(lean, c + 1, q)) return true;
                    return free[c + 1] <= q && lean.Select((x, i) => q + 2 * i)
                        .All(y => !drawn.Any(s => Near(s[0], s[1], s[2], s[3], c + 1, y)));
                }

                // Rows on a whole row: half rows rounded up to an even one.
                private int Low()
                {
                    var lo = wanted > free[c] ? wanted : free[c];
                    return lo + (lo & 1);
                }

                private int High()
                {
                    var hi = Low();
                    if (sides.Count > 0) for (var k = c + 1; k <= top; k++) if (free[k] > hi) hi = free[k];
                    return hi + (hi & 1);
                }

                private int Row()
                {
                    for (var q = Low(); lean.Length > 0 && q < High(); q += 2) if (Lean(q)) return q;
                    return High();
                }

                // A branch whose connector to this join would run exactly through a
                // node moves down instead, a row at a time, while that keeps it above
                // the join: when nothing placed leads on from it, it isn't part of a
                // loop's block, its new cell is free and clear of drawn connectors,
                // and the connectors into it stay clear of nodes.
                private void PushBranchesDown()
                {
                    for (var shifts = 0; shifts < OWN_PUSH; shifts++)
                    {
                        var jr = r;
                        var w = order.Where(p => placed[p] && preds[u].Contains(p) && col[p] != c
                                && !isLoop[p] && !ringed[p] && !half[p]
                                && outs[p].All(t => t == u || !placed[t])
                                && order.Any(o => placed[o] && o != p
                                    && Through(col[p], row[p], c, jr, col[o], row[o])))
                            .OrderBy(p => row[p]).ThenBy(p => col[p]).DefaultIfEmpty(-1).First();
                        if (w < 0) break;
                        var wc = col[w];
                        var nr = row[w] + 2;
                        if (nr >= r || order.Any(o => placed[o] && o != w && col[o] == wc && Abs(row[o] - nr) < 2)
                            || drawn.Any(seg => !(seg[0] == wc && seg[1] == row[w])
                                && !(seg[2] == wc && seg[3] == row[w])
                                && Near(seg[0], seg[1], seg[2], seg[3], wc, nr))
                            || preds[w].Any(p => placed[p] && order.Any(o => placed[o] && o != p && o != w
                                && Through(col[p], row[p], wc, nr, col[o], row[o]))))
                            break;
                        foreach (var seg in drawn)
                        {
                            if (seg[0] == wc && seg[1] == row[w]) seg[1] = nr;
                            if (seg[2] == wc && seg[3] == row[w]) seg[3] = nr;
                        }
                        row[w] = nr;
                        if (nr + 2 > free[wc]) free[wc] = nr + 2;
                        r = Row();
                    }
                }

                // Then further down until the loop block (and a side chain tucked in
                // as above) fits in free cells and no
                // connector runs through a node: neither an already drawn connector
                // through or right beside this node or its block, nor their own
                // connectors through a node already placed (after three rows, only
                // an exact hit still pushes this node down). A join keeps the
                // standard spacing below its branches: only an exact hit pushes it,
                // after its branches have moved down as far as they can. Its own
                // connectors push a node at most OWN_PUSH rows, and never when they
                // run straight along its column: moving down can't clear those. A
                // branch of a Switch's fan, like a join, is pushed only by an exact hit:
                // the fan's connectors pass close to each other's nodes by design. So is
                // a node whose connector runs back up to a Raise Exception placed
                // early: moving down only brings that connector closer to the nodes
                // above.
                // A block centred on its head (3a) moves back unless its head goes on the
                // same row either way (lower costs a row, higher can tuck the ring in
                // across a connector), and while a node placed to the right still leads
                // to a node not placed yet: that connector, drawn later, could run
                // through a node moved half a row.
                private void SettleRow()
                {
                    ends = order.Where(w => placed[w] && col[w] != c && (outs[w].Contains(u) || outs[u].Contains(w)))
                        .ToList();
                    var centredRow = Descend(r);
                    if (loopCentre != 0)
                    {
                        Shift(-loopCentre);
                        var plainRow = Descend(r);
                        if (pending || plainRow != centredRow) centredRow = plainRow; else Shift(loopCentre);
                    }
                    r = centredRow;
                }

                private int Descend(int from)
                {
                    var at = from;
                    for (var tries = 0; tries < 4 * N + 4; tries++)
                    {
                        if ((at >= High() || Lean(at)) && block.All(b => at + b[2] >= 0 && at + b[2] >= free[c + b[1]])
                            && !drawn.Any(s =>
                                (level ? Through(s[0], s[1], s[2], s[3], c, at) : Near(s[0], s[1], s[2], s[3], c, at))
                                || block.Any(b => Near(s[0], s[1], s[2], s[3], c + b[1], at + b[2])))
                            && (tries >= OWN_PUSH || !ends.Any(w => order.Any(o => placed[o] && o != w
                                && (join || level || early[w] ? Through(col[w], row[w], c, at, col[o], row[o])
                                    : tries < 3 ? Near(col[w], row[w], c, at, col[o], row[o])
                                    : Through(col[w], row[w], c, at, col[o], row[o])))))
                            && !links.Any(e => order.Any(o => placed[o] && Through(
                                c + dxOf[e[0]], at + dyOf[e[0]], c + dxOf[e[1]], at + dyOf[e[1]], col[o], row[o]))))
                            break;
                        at += 2;
                    }
                    return at;
                }

                private void Shift(int by)
                {
                    foreach (var b in block) { b[2] += by; dyOf[b[0]] = b[2]; }
                }

                // The last node of a branch in a column beside an end where branches
                // join, above it, moves down level with it, so its connector to the
                // end runs straight along the row: when it is Movable (above) and its
                // new cell and its longer connectors are clear of the drawn ones.
                private void LevelBranches()
                {
                    foreach (var bp in preds[u].OrderBy(p => col[p]).ThenBy(p => row[p]))
                    {
                        var pc = col[bp];
                        var pr = row[bp];
                        if (Abs(pc - c) != 1 || pr >= r || !Movable(bp)) continue;
                        var kept = drawn.Where(z => z[0] == pc && z[1] == pr || z[2] == pc && z[3] == pr).ToList();
                        var rest = drawn.Where(z => !kept.Contains(z)).ToList();
                        if (rest.Any(z => Near(z[0], z[1], z[2], z[3], pc, r))) continue;
                        if (preds[bp].Concat(new[] { u })
                            .Any(q => rest.Any(z => Crosses(col[q], row[q], pc, r, z[0], z[1], z[2], z[3]))))
                            continue;
                        foreach (var seg in kept)
                        {
                            if (seg[0] == pc && seg[1] == pr) seg[1] = r;
                            if (seg[2] == pc && seg[3] == pr) seg[3] = r;
                        }
                        row[bp] = r;
                        if (r + 2 > free[pc]) free[pc] = r + 2;
                    }
                }

                // The loop block's nodes in their cells, its connectors drawn, then whatever the block's nodes lead
                // to outside the block: first the node after the loop, below its pivot.
                private void PlaceBlock()
                {
                    foreach (var b in block)
                    {
                        col[b[0]] = c + b[1];
                        row[b[0]] = r + b[2];
                        placed[b[0]] = true;
                        ringed[b[0]] = true;
                        if (row[b[0]] + 2 > free[col[b[0]]]) free[col[b[0]]] = row[b[0]] + 2;
                        if (col[b[0]] > top) top = col[b[0]];
                        if (col[b[0]] > reach) reach = col[b[0]];
                    }
                    foreach (var e in links) drawn.Add(new[] { col[e[0]], row[e[0]], col[e[1]], row[e[1]] });
                    foreach (var b in block.OrderBy(b => b[0] == loopPivot ? 0 : 1))
                    {
                        foreach (var exit in outs[b[0]].OrderBy(t => t == loopNext ? 0 : 1))
                        {
                            if (!placed[exit] && !back.Contains(b[0] * N + exit) && preds[exit].All(p => placed[p]))
                                Place(exit, col[b[0]], row[b[0]] + 2, false, false);
                        }
                    }
                }

                // A Switch: the branch aside first, then the fan, left to right, each
                // branch in the first column after the one before it where the fan's
                // row is free (a chain aside running along the Switch's row leaves it
                // free). A ready join goes after them, by its own rule.
                private void PlaceFan()
                {
                    var keep = reach;
                    var widest = c;
                    if (aside >= 0 && !placed[aside])
                    {
                        var chain = Chain(u, aside);
                        reach = c + 1;
                        Place(aside, c + 1, r, chain.Length > 1 && Fits(chain, c + 1, r), false);
                        if (reach > widest) widest = reach;
                    }
                    var fanAt = detour ? c + 1 : c;
                    var fanRow = detour && fan.Count == 1 && aside < 0 ? r : r + 2;
                    foreach (var v in fan)
                    {
                        if (placed[v]) continue;
                        while (free[fanAt] > fanRow) fanAt++;
                        reach = fanAt;
                        Place(v, fanAt, fanRow, false, true);
                        if (reach > widest) widest = reach;
                        fanAt = reach + 1;
                    }
                    reach = keep > widest ? keep : widest;
                    foreach (var v in ready) if (!placed[v]) Place(v, c, r + 2, false, false);
                }

                // A split: an If whose two branches are plain chains of the same length
                // that rejoin at a node nothing else leads to opens into a diamond. Both
                // branches start a row below the If, half a column either side of it
                // (False left, True right), and meet again below it. They are placed as
                // if False went straight down and True one column to the right, then
                // drawn half a column left; the column left of this one is kept clear
                // beside them. Only when that column and the next one are free from the
                // row below the If down, nothing placed in the column to the left or in
                // a column to the right still leads to a node not placed yet (its
                // connector, drawn later, would come down past a branch), and the node
                // they meet at isn't a loop's head (its ring may reach up beside them).
                private bool Split()
                {
                    if (isSwitch[u] || isLoop[u] || block.Length != 0 || across || level || detour || pending
                        || outs[u].Count != 2 || sides.Count != 1 || spine < 0)
                        return false;
                    var right = Rejoin(u, sides[0]);
                    var left = Rejoin(u, spine);
                    if (right.Length == 0 || right.Length != left.Length) return false;
                    var meet = outs[right[right.Length - 1]][0];
                    var split = outs[left[left.Length - 1]][0] == meet && preds[meet].Count == 2 && !isLoop[meet]
                        && !order.Any(q => back.Contains(q * N + meet)) && free[c + 1] <= r + 2
                        && (c == 0 || free[c - 1] <= r + 2
                            && !order.Any(p => placed[p] && col[p] == c - 1
                                && outs[p].Any(t => !placed[t] && !back.Contains(p * N + t))));
                    if (split)
                    {
                        foreach (var x in right.Concat(left)) half[x] = true;
                        if (c > 0 && r + 2 * left.Length + 2 > free[c - 1]) free[c - 1] = r + 2 * left.Length + 2;
                    }
                    return split;
                }

                // Side branches, left to right, each starting on this node's row (a split's
                // a row below it). The only side branch of a node runs along that row to
                // the right when it is a plain chain that ends separately and its cells
                // are free.
                private void PlaceSides(bool split)
                {
                    var next = c + 1;
                    foreach (var side in sides)
                    {
                        if (placed[side]) continue;
                        var keep = reach;
                        reach = next;
                        var chain = sides.Count == 1 ? Chain(u, side) : Array.Empty<int>();
                        Place(side, next, split ? r + 2 : r, !split && chain.Length > 1 && Fits(chain, next, r), false);
                        next = reach + 1;
                        if (keep > reach) reach = keep;
                    }
                }
            }
        }
    }
}
