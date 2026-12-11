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
        // A loop body that starts with a decision (If, or Switch) with exactly two branches that hold nodes, each
        // returning to the For Each (any other branch goes straight back): the lobes. The decision sits on the For
        // Each's row, as far right as the longer branch is long; its first branch (True, the first case) runs from
        // straight above it back left along the row above, its second from straight below it along the row below, each
        // last node returning to the For Each. The first node of a branch may be an If whose other way is a short path
        // to an End or Raise: that path runs right on its row. When the row above is taken, the For Each moves down (up
        // to two rows).
        bool Lobes(int f, int d, ref int c, ref int r)
        {
            if (!(isIf[d] && fwd[d].Count == 2) && nodes[d] is not L.ISwitchNode) return false;
            if (preds[d].Distinct().Count() != 1 || outs[d].Any(e => back.Contains((d, e.to)) && e.to != f))
                return false;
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
                && Enumerable.Range(c0 + 1, len - 1).All(cc => !occ.ContainsKey((cc, row)))
                    && !Waiting(f, row - 1, c0, right);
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
                if (cell[x] is not null || isLoop[x] || nodes[x] is L.ISwitchNode || preds[x].Distinct().Count() != 1)
                    return null;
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

        // A two-node body of a For Each that several paths join: a half-height ring, the first node half a row above
        // the For Each's row, the second half a row below, both one column right (the cells above, beside and below
        // kept free).
        bool HalfRing(int f, int a, ref int c, ref int r)
        {
            if (preds[f].Distinct().Count() < 2) return false;
            if (isIf[a] || isLoop[a] || nodes[a] is L.ISwitchNode || outs[a].Count != 1 || fwd[a].Count != 1
                || preds[a].Distinct().Count() != 1) return false;
            var b = fwd[a][0].to;
            if (cell[b] is not null || isIf[b] || isLoop[b] || nodes[b] is L.ISwitchNode || outs[b].Count != 1
                || fwd[b].Count != 0
                || !back.Contains((b, f)) || preds[b].Distinct().Count() != 1) return false;
            var cc = c;
            bool Free(int row) =>
                row >= 1 && !occ.ContainsKey((cc + 1, row - 1)) && !occ.ContainsKey((cc + 1, row))
                && !occ.ContainsKey((cc + 1, row + 1))
                && !Waiting(f, row - 1, cc, cc + 1);
            if (!Lower(f, ref r, c, 3, Free)) return false;
            Set(a, c + 1, r - 1); halfRow[a] = 0.5;
            Set(b, c + 1, r + 1); halfRow[b] = -0.5;
            occ[(c + 1, r)] = f; reserved.Add((c + 1, r));
            shaped.Add(f);
            return true;
        }

        // A big Switch's branch as a straight line: from b on, each node has one way on and only its predecessor leads
        // to it; null when the branch is not that.
        List<int>? Line(int b)
        {
            var line = new List<int>();
            for (var x = b; line.Count < 16; x = fwd[x][0].to)
            {
                if (cell[x] is not null || isIf[x] || isLoop[x] || outs[x].Count > 1
                    || preds[x].Distinct().Count() != 1) return null;
                line.Add(x);
                if (fwd[x].Count == 0) return line;
            }
            return null;
        }

        bool Big(int s) =>
            figures && !strict && nodes[s] is L.ISwitchNode && outs[s].Count(e => e.kind != "Otherwise") >= FigureCases;

        // The fan: a Switch in a loop whose branches are straight lines that each return to the For Each. The Switch
        // sits on the For Each's row, X grid steps right of it; its branches run outward from it on an arc that opens
        // toward the For Each, the first node of each at radius r1, each next one a row step further out, and each
        // branch's last node returns to the For Each from the right. So a return never crosses a Switch-to-case line
        // (with the arc opening away from the For Each, as first drawn, every return from an inner branch crosses
        // them). With an odd count the slot on the axis stays empty, so the For Each-Switch line runs through no node.
        // The arc's span, the room between first nodes and X are chosen by the drawing they give (overlaps, lines
        // through nodes, crossings, then the narrowest); the flow goes on below the For Each.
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
                    if (otherAt.TryGetValue(t, out var it))
                        fixedLinks.Add(((others[ia].x, others[ia].y), (others[it].x, others[it].y)));
            if (nextOn >= 0 && cell[nextOn] is null) fixedLinks.Add(((0, 0), (0, steps.Row)));
            var aboveF = preds[f].Where(p => otherAt.ContainsKey(p)).Select(p => others[otherAt[p]]).ToList();
            foreach (var p in aboveF) fixedLinks.Add(((p.x, p.y), (0, 0)));
            var otherwise = outs[s].Any(e => e.to == f);

            ((int sc, int thr, int crs, double size) score, double x, List<(int k, double x, double y)> at)? best =
                null;
            foreach (var span in new[] { 150.0, 120, 180 })
                foreach (var chord in new[] { 5.0, 6 })
                {
                    var m = lines.Count + lines.Count % 2;
                    var step = span / (m - 1);
                    var angles = Enumerable.Range(0, m).Select(k => (-span / 2 + k * step) * Math.PI / 180).ToList();
                    if (lines.Count % 2 == 1) angles.RemoveAt(m / 2);
                    // Neighbouring first nodes at least `chord` grid steps apart, and no nearer the Switch than a
                    // column step.
                    var r1 = Math.Max(steps.Col, chord / (2 * Math.Sin(step / 2 * Math.PI / 180)));
                    var rT = r1 + (lines.Max(l => l.Count) - 1) * steps.Row;
                    for (var X = Math.Ceiling(rT + 4); X <= Math.Ceiling(rT) + 24; X++)
                    {
                        var at = new List<(int k, double x, double y)>();
                        for (var b = 0; b < lines.Count; b++)
                            for (var j = 0; j < lines[b].Count; j++)
                            {
                                var radius = r1 + j * steps.Row;
                                at.Add(
                                    (
                                        lines[b][j],
                                        Math.Round(X - radius * Math.Cos(angles[b])),
                                        Math.Round(radius * Math.Sin(angles[b]))));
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
            int r0 = r + (int)Math.Floor(pick.at.Min(p => p.y) / steps.Row), r9 =
                r + (int)Math.Ceiling(pick.at.Max(p => p.y) / steps.Row);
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

        // A fan drawing's faults, in grid steps from the For Each: Switch-to-case lines crossed by a return, and node
        // or label overlaps (sc); lines through a node (thr); crossings (crs).
        (int sc, int thr, int crs) Score(
            int f,
            int s,
            double X,
            List<List<int>> lines,
            List<(int k, double x, double y)> at,
            List<(double x, double y, double w)> others,
                List<((double, double) a, (double, double) b)> fixedLinks,
                bool otherwise)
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
            var boxes =
                new List<((double, double, double, double) icon, (double, double, double, double) label, bool fan)>();
            const double ih = 255 / Grid, l0 = 300 / Grid, l1 = 690 / Grid;
            foreach (var (k, (x, y)) in pos)
            {
                var w = label[k] * Px / Grid / 2;
                boxes.Add(((x - ih, y - ih, x + ih, y + ih), (x - w, y + l0, x + w, y + l1), k != f));
            }
            foreach (var o in others)
                boxes.Add(
                    (
                        (o.x - ih, o.y - ih, o.x + ih, o.y + ih),
                        (o.x - o.w / 2, o.y + l0, o.x + o.w / 2, o.y + l1),
                        false));
            int sc = 0, thr = 0, crs = 0;
            static bool Same((double, double) p, (double, double) q) =>
                Math.Abs(p.Item1 - q.Item1) < 1e-9 && Math.Abs(p.Item2 - q.Item2) < 1e-9;
            var all =
                links.Select(l => (l.a, l.b, l.kind, fan: true))
                    .Concat(fixedLinks.Select(l => (l.a, l.b, kind: 0, fan: false))).ToList();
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
                    double ax = (a.icon.Item1 + a.icon.Item3) / 2, ay = (a.icon.Item2 + a.icon.Item4) / 2, bx =
                        (b.icon.Item1 + b.icon.Item3) / 2, by = (b.icon.Item2 + b.icon.Item4) / 2;
                    if ((Math.Abs(ax - bx) < NodeWidth / Grid && Math.Abs(ay - by) < NodeHeight / Grid)
                        || Hit(a.label, b.label) || Hit(a.label, b.icon) || Hit(a.icon, b.label)) sc++;
                }
            return (sc, thr, crs);
        }

        static bool Crosses(
            (double x, double y) a, (double x, double y) b, (double x, double y) c, (double x, double y) d)
        {
            static double Ccw((double x, double y) p, (double x, double y) q, (double x, double y) r) =>
                (r.y - p.y) * (q.x - p.x) - (q.y - p.y) * (r.x - p.x);
            double d1 = Ccw(c, d, a), d2 = Ccw(c, d, b), d3 = Ccw(a, b, c), d4 = Ccw(a, b, d);
            return (d1 > 0) != (d2 > 0) && (d3 > 0) != (d4 > 0) && Math.Abs(d1) > 1e-6 && Math.Abs(d2) > 1e-6
                && Math.Abs(d3) > 1e-6 && Math.Abs(d4) > 1e-6;
        }

        // A straight line through a box (Liang-Barsky).
        static bool Passes(
            (double x, double y) a, (double x, double y) b, (double x0, double y0, double x1, double y1) box)
        {
            double dx = b.x - a.x, dy = b.y - a.y, t0 = 0, t1 = 1;
            foreach (var (p, q) in new[]
            {
                (-dx, a.x - box.x0),
                (dx, box.x1 - a.x),
                (-dy, a.y - box.y0),
                (dy, box.y1 - a.y)
            })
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
            return cell[on ? f.anchor : i] is { } p
                ? (p.c * steps.C + (on ? f.dx : 0), (p.r + halfRow.GetValueOrDefault(i)) * steps.R + (on ? f.dy : 0))
                : (0, 0);
        }

        // The comb: a Switch whose branches are straight lines that each end (End or Raise). One row per branch, in
        // case order, each running right with its steps in columns; the Switch at the left on the middle row, right of
        // the node before it when that node leads only to it (a flow that begins with the Switch: Start, Switch, the
        // rows).
        bool Comb(int s, int c, int r)
        {
            if (!Big(s)) return false;
            var lines = new List<List<int>>();
            foreach (var b in fwd[s].Select(e => e.to).Distinct())
            {
                if (Line(b) is not { } line || backOut[line[^1]]
                    || nodes[line[^1]] is not (L.IEndNode or L.IRaiseExceptionNode)) return false;
                lines.Add(line);
            }
            if (lines.Count < 2) return false;
            var (sc, sr) = (c, r);
            var before = preds[s].Distinct().ToList();
            if (before.Count == 1 && cell[before[0]] == (c, r - 1) && outs[before[0]].Count == 1
                && !occ.ContainsKey((c + 1, r - 1)))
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
        // label font. The first case column moves right (in grid steps) until no condition text touches a node, a
        // node's label or another condition: a long condition on a steep diagonal would sit over the row next to it.
        void CaseRoom(int s, int sc, int sr, List<int> firsts, int mid)
        {
            var text = CaseTexts(nodes[s]);
            const double ih = IconPx / 2 * Px, l0 = IconPx / 2 * Px + 3 * Px, l1 = IconPx / 2 * Px + (3 + 13 * 2) * Px;
            (double, double, double, double) Icon(double x, double y) => (x - ih, y - ih, x + ih, y + ih);
            (double, double, double, double) Label(int k, double x, double y) =>
                (x - label[k] * Px / 2, y + l0, x + label[k] * Px / 2, y + l1);
            // What sits left of the case column on the comb's rows (the Switch, the node before it), at the plain
            // steps.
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
                var count =
                    labels.Sum(a => boxes.Count(o => Hit(a, o))) + labels.SelectMany(
                        (a, i) => labels.Skip(i + 1).Where(o => Hit(a, o))).Count();
                if (count < fewest) { (fewest, best) = (count, g); }
                if (count == 0) break;
            }
            if (best > steps.C) minGap[sc + 1] = Math.Max(minGap.GetValueOrDefault(sc + 1), best);
        }

        // The text Studio shows on each of a Switch's connectors, by the node it leads to: the case condition,
        // Otherwise.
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
                        for (var x = Math.Min(pc.c, c) + 1; x < Math.Max(pc.c, c); x++) if (occ.ContainsKey((x, row)))
                            clear = false;
                if (clear) break;
            }
            return row;
        }
    }
}
