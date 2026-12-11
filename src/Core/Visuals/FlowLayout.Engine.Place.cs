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
    sealed partial class Engine
    {
        bool Blocked(int from, int c, int r)
        {
            if (from < 0 || cell[from] is not { } f) return false;
            if (f.r == r)
            {
                for (var x = Math.Min(f.c, c) + 1; x < Math.Max(f.c, c); x++) if (occ.ContainsKey((x, r))) return true;
            }
            else if (f.c == c)
            {
                for (var y = Math.Min(f.r, r) + 1; y < Math.Max(f.r, r); y++) if (occ.ContainsKey((c, y))) return true;
            }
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

        // Runs a placement in strict mode (no cell taken twice, no straight link through a node); undoes it when it
        // fails.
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
                if (isLoop[i])
                {
                    var loop = i;
                    (i, c, r) = Loop(i, c, r, stop);
                    dir = Dir.Down;
                    from = cell[loop] is { } lc && lc.c == c ? loop : -1;
                    continue;
                }
                var outs = fwd[i];
                if (outs.Count == 0) return;
                if (outs.Count >= 2)
                {
                    (i, c, r) = isIf[i] && outs.Count == 2 ? If(i, c, r, dir, stop) : Fan(i, c, r, stop);
                    dir = Dir.Down; from = -1;
                    continue;
                }
                // The other branch returns into a loop: go on down; but a short plain path to an End or Raise runs
                // right along the If's row (the owner's pick: a loop body's exit path laid along the For Each's row).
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

        // A plain chain from b to the join: every node leads on to one node only and only the node before it leads to
        // it, none decides or loops.
        bool Plain(int b, int to)
        {
            for (var x = b; ; x = fwd[x][0].to)
            {
                if (x == to) return true;
                if (cell[x] is not null || isIf[x] || isLoop[x] || outs[x].Count != 1 || fwd[x].Count != 1
                    || preds[x].Distinct().Count() != 1) return false;
            }
        }

        // A short plain path to an End or Raise (up to HorizontalMax nodes); null when the path from b is not that.
        List<int>? EndPath(int b, int max)
        {
            var line = new List<int>();
            for (var x = b; line.Count < max; x = fwd[x][0].to)
            {
                if (cell[x] is not null || isIf[x] || isLoop[x] || outs[x].Count > 1 || backOut[x]
                    || preds[x].Distinct().Count() != 1) return null;
                line.Add(x);
                if (fwd[x].Count == 0) return nodes[x] is L.IEndNode or L.IRaiseExceptionNode ? line : null;
            }
            return null;
        }

        // An If in a loop body whose other branch returns to the loop, and whose branch on is a short plain path to an
        // End or Raise: that path runs right along the If's row.
        bool ExitRow(int i, int on) =>
            outs[i].Count == 2 && outs[i].Any(e => back.Contains((i, e.to))) && EndPath(on, HorizontalMax) is not null;

        // An End (or Raise) that branches from three side-by-side columns reach, one in each: it sits in the middle
        // column under the middle branch, the other two level with it on either side (they move down their columns when
        // nothing is below them there and each only leads to it).
        bool MiddleEnd(int j, int c)
        {
            if (nodes[j] is not (L.IEndNode or L.IRaiseExceptionNode) || fwd[j].Count > 0 || backOut[j]) return false;
            var ps = preds[j].Distinct().ToList();
            if (ps.Count != 3 || ps.Any(p => cell[p] is null || fig.ContainsKey(p) || halfRow.ContainsKey(p)))
                return false;
            if (ps.Select(p => cell[p]!.Value.c).Distinct().Count() != 3) return false;
            var byCol = ps.ToDictionary(p => cell[p]!.Value.c);
            if (byCol.Count != 3 || !byCol.TryGetValue(c, out var value) || !byCol.ContainsKey(c + 1)
                || !byCol.ContainsKey(c + 2)) return false;
            var m = cell[byCol[c + 1]]!.Value;
            var row = Math.Max(m.r + 1, Math.Max(cell[value]!.Value.r, cell[byCol[c + 2]]!.Value.r));
            for (var rr = m.r + 1; rr <= row; rr++) if (occ.ContainsKey((c + 1, rr))) return false;
            foreach (var p in new[] { value, byCol[c + 2] })
            {
                var (pc, pr) = cell[p]!.Value;
                if (pr == row) continue;
                if (outs[p].Count != 1 || isIf[p] || isLoop[p]
                    || preds[p].Any(q => cell[q] is not { } qc || qc.c != pc || qc.r >= pr)) return false;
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

        // Checks that fail into one shared exit (a Raise or an End that only they lead to): the checks run straight
        // down the main column, the exit sits right of them on the middle check's row, and each check's failure links
        // right to it (a short line up, across or down; no line spans more than half the checks). Without this rule the
        // shared exit is a join: the path that goes on steps a column right at each check (a staircase).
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
                    if (isIf[cur] && fwd[cur].Count == 2 && fwd[cur].Any(e => e.to == x))
                    {
                        checks.Add(cur);
                        cur = fwd[cur].First(e => e.to != x).to;
                    }
                    else if (!isIf[cur] && !isLoop[cur] && fwd[cur].Count == 1) cur = fwd[cur][0].to;
                    else break;
                }
                if (checks.Count < 2 || !preds[x].All(checks.Contains)) continue;
                sharedExits[x] = i;
                var first = x == t ? f : t;
                if (cell[first] is null && first != stop) Chain(first, c, r + 1, Dir.Down, stop, i);
                var rows =
                    checks.Where(k => cell[k] is { } p && p.c == c).Select(k => cell[k]!.Value.r).OrderBy(v => v)
                        .ToList();
                var row = rows.Count > 0 ? rows[(rows.Count - 1) / 2] : r;
                // The free cell right of the checks nearest that row (a check's own side cell is kept free when it can
                // be).
                var spot =
                    Enumerable.Range(0, 2 * rows.Count + 2).Select(d => row + (d % 2 == 0 ? d / 2 : -(d + 1) / 2))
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
                col =
                    Math.Max(
                        col,
                        journal.Skip(mark).Where(k => cell[k] is not null).Select(k => cell[k]!.Value.c)
                            .DefaultIfEmpty(col).Max()) + 1;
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
            if (!fanned && body >= 0 && body != to && cell[body] is null
                && (Lobes(i, body, ref c, ref r) || HalfRing(i, body, ref c, ref r))) { }
            else if (!fanned && body >= 0 && body != to && cell[body] is null)
            {
                // A short straight body: right on the For Each row, then back along the next row (a snake); else down
                // the side column.
                var line = new List<int> { body };
                while (line.Count <= 4 && fwd[line[^1]].Count == 1 && !isLoop[line[^1]] && fwd[line[^1]][0].to != to)
                    line.Add(fwd[line[^1]][0].to);
                var straight =
                    line.Count is >= 3 and <= 4 && fwd[line[^1]].Count == 0 && back.Contains((line[^1], i))
                    && line.All(x => !isLoop[x] && fwd[x].Count <= 1);
                if (straight)
                    Fit(c + 1, cc =>
                    {
                        var top = (line.Count + 1) / 2;
                        for (var k = 0; k < line.Count; k++)
                            Put(
                                line[k],
                                k < top ? cc + k : cc + top - 1 - (k - top),
                                k < top ? r : r + 1,
                                Dir.Right,
                                k == 0 ? i : line[k - 1]);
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
                if (k == rows || occ.ContainsKey((c, r + 1)) || occ.ContainsKey((c + 1, r + 1)))
                {
                    Move(f, c, r, r0);
                    r = r0;
                    return false;
                }
                Move(f, c, r, r + 1); r++;
            }
            return true;
        }

        // A node on the row, between the columns, with a way on not placed yet (an If above the For Each whose side
        // branch comes later): the row is kept for it.
        bool Waiting(int f, int row, int c0, int c1)
        {
            for (var cc = c0; cc <= c1; cc++)
                if (occ.TryGetValue((cc, row), out var k) && !reserved.Contains((cc, row))
                    && fwd[k].Any(e => e.to != f && cell[e.to] is null)) return true;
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
