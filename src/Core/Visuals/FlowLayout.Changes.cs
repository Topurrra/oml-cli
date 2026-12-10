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
    static void PlaceChanges(IObjectSignature owner, FlowState old, bool keep)
    {
        var all = FlowOrder(Nodes(owner));
        var nodes = all.Where(n => !IsComment(n)).ToList();
        var key = nodes.ToDictionary(n => n, n => Key(n));
        var kept = nodes.Where(n => old.Pos.ContainsKey(key[n])).ToHashSet();
        var fresh = nodes.Where(n => !kept.Contains(n)).ToHashSet();
        if (!kept.Any(n => !IsStart(n) && n is not L.IEndNode))
        {
            // Nothing of the old flow is left but its Start: the flow was written again.
            if (!keep) Layout(owner, fresh: false, split: false);
            return;
        }
        var preds = nodes.ToDictionary(n => n, _ => new List<IFlowNode>());
        foreach (var n in nodes) foreach (var (t, _) in Edges(n)) if (preds.TryGetValue(t, out var list)) list.Add(n);
        var oldPreds = new Dictionary<string, List<string>>();
        foreach (var (f, t, _) in old.Links) { if (!oldPreds.TryGetValue(t, out var l)) oldPreds[t] = l = new(); l.Add(f); }
        var present = key.Values.ToHashSet();

        // Moved: a kept node whose nearest kept predecessors (through deleted, new or other moved nodes) are none of the
        // old ones. Taking a statement out of one place and putting it in another moves only it.
        HashSet<string> OldAnc(string k, HashSet<string> through)
        {
            var seen = new HashSet<string>(); var result = new HashSet<string>(); var todo = new Stack<string>(); todo.Push(k);
            while (todo.TryPop(out var x))
                foreach (var p in oldPreds.GetValueOrDefault(x) ?? new())
                    if (seen.Add(p)) { if (!present.Contains(p) || through.Contains(p)) todo.Push(p); else result.Add(p); }
            return result;
        }
        HashSet<string> NewAnc(IFlowNode n, HashSet<IFlowNode> through)
        {
            var seen = new HashSet<IFlowNode>(); var result = new HashSet<string>(); var todo = new Stack<IFlowNode>(); todo.Push(n);
            while (todo.TryPop(out var x))
                foreach (var p in preds[x])
                    if (seen.Add(p)) { if (fresh.Contains(p) || through.Contains(p)) todo.Push(p); else result.Add(key[p]); }
            return result;
        }
        var moved = kept.Where(n => !IsStart(n) && n is not IExceptionHandlerNode && oldPreds.ContainsKey(key[n]) && preds[n].Count > 0
            && !OldAnc(key[n], new()).Overlaps(NewAnc(n, new()))).ToHashSet();
        for (var changed = true; changed;)
        {
            changed = false;
            foreach (var n in moved.ToList())
            {
                var others = moved.Where(o => o != n).ToHashSet();
                if (OldAnc(key[n], others.Select(o => key[o]).ToHashSet()).Overlaps(NewAnc(n, others))) { moved.Remove(n); changed = true; }
            }
        }
        var place = fresh.Concat(moved).ToHashSet();
        if (place.Count == 0) return;

        // The developer's own row and column steps, exactly (their most common vertical and horizontal link), so new rows
        // line up with the old ones; else the inferred or default steps.
        var starts = nodes.Where(IsStart).Select(n => key[n]).ToHashSet();
        var steps = EditSteps(old, InferOld(old, starts), starts);
        var engine = new Engine(nodes, snap: false, figures: false);
        foreach (var n in kept.Where(n => n is L.IIfNode))
            foreach (var (t, _) in Edges(n))
                if (kept.Contains(t) && t.HorizontalPosition - n.HorizontalPosition > Grid * 2 && Math.Abs(t.VerticalPosition - n.VerticalPosition) < Grid * 2)
                    engine.Prefer(n, t);
        engine.Run(steps);
        var ideal = nodes.ToDictionary(n => n, n => engine.Position(n));
        var at = nodes.Where(n => !place.Contains(n)).ToDictionary(n => n, n => (x: n.HorizontalPosition, y: n.VerticalPosition));
        var origin = at.ToDictionary(p => p.Key, p => p.Value);
        foreach (var n in moved) origin[n] = old.Pos[key[n]];
        var R = (int)Math.Round(steps.R); var C = (int)Math.Round(steps.C);

        // Groups: the nodes to place, connected among themselves.
        var groups = new List<List<IFlowNode>>();
        var left = place.ToHashSet();
        while (left.Count > 0)
        {
            var seed = left.OrderBy(n => ideal[n].y).ThenBy(n => ideal[n].x).First();
            var g = new List<IFlowNode>(); var todo = new Stack<IFlowNode>(); todo.Push(seed); left.Remove(seed);
            while (todo.TryPop(out var x))
            {
                g.Add(x);
                foreach (var y in Edges(x).Select(e => e.target).Concat(preds[x])) if (left.Remove(y)) todo.Push(y);
            }
            groups.Add(g);
        }
        foreach (var g in groups.OrderBy(g => g.Min(n => ideal[n].y)).ThenBy(g => g.Min(n => ideal[n].x)))
        {
            var members = g.ToHashSet();
            var entries = g.SelectMany(n => preds[n].Where(at.ContainsKey).Select(p => (p, n))).ToList();
            var pos = new Dictionary<IFlowNode, (int x, int y)>();
            if (entries.Count > 0)
            {
                var anchor = entries.OrderBy(e => engine.Order(e.p)).First().p;
                foreach (var n in g) pos[n] = (at[anchor].x + ideal[n].x - ideal[anchor].x, at[anchor].y + ideal[n].y - ideal[anchor].y);
                Align(at[anchor].y, IsStart(anchor));
                // A group the flow runs straight down through goes in the column the flow goes on in (the node it leads to).
                var through = g.SelectMany(n => Edges(n).Where(e => at.ContainsKey(e.target) && !engine.IsBack(n, e.target)
                    && ideal[e.target].x == ideal[n].x && ideal[e.target].y > ideal[n].y && at[e.target].y > at[anchor].y).Select(e => (n, s: e.target))).FirstOrDefault();
                if (through.s is not null && ideal[anchor].x == ideal[through.n].x)
                {
                    var dx = at[through.s].x - pos[through.n].x;
                    foreach (var n in g) pos[n] = (pos[n].x + dx, pos[n].y);
                }
            }
            else
            {
                // A new handler (or a part nothing leads to): on the Start row, right of the flow.
                var root = g.OrderBy(n => engine.Order(n)).First();
                var start = at.Keys.FirstOrDefault(IsStart);
                var y0 = start is not null ? at[start].y : at.Values.Min(p => p.y);
                var x0 = at.Values.Max(p => p.x) + steps.HandlerGap * C;
                foreach (var n in g) pos[n] = (x0 + ideal[n].x - ideal[root].x, y0 + ideal[n].y - ideal[root].y);
                Align(y0, start is not null);
            }
            // A node on the grid that moves down to make room stays on it (R is a whole step rounded to a unit).
            static int Down(int y, int d) => Math.Abs(y - Snap(y, Grid)) <= 1 ? Math.Max(y, Snap(y + d, Grid)) : y + d;
            // On the grid: rows placed from a Start half a step off it go RowPhase steps further (as Layout places them);
            // rows placed from a node on the grid snap to it (the exact row step can be a unit off a whole step).
            void Align(int fromY, bool fromStart)
            {
                if (fromStart && HalfOff(fromY)) foreach (var n in g) pos[n] = (pos[n].x, OnGrid(pos[n].y));
                else if (Math.Abs(fromY - Snap(fromY, Grid)) <= 1) foreach (var n in g) pos[n] = (pos[n].x, Snap(pos[n].y, Grid));
            }
            // Make room: what the group leads to (and what follows it) moves down, or right for a group on a side row.
            // Found through nodes not placed yet as well (a later group), so nothing below is left behind.
            var exits = g.SelectMany(n => Edges(n).Where(e => at.ContainsKey(e.target) && !engine.IsBack(n, e.target)).Select(e => (n, s: e.target))).ToList();
            var follow = new HashSet<IFlowNode>();
            {
                var seen = new HashSet<IFlowNode>(g);
                var todo = new Stack<IFlowNode>(g.SelectMany(n => Edges(n).Where(e => !engine.IsBack(n, e.target)).Select(e => e.target)));
                while (todo.TryPop(out var x))
                    if (seen.Add(x))
                    {
                        if (at.ContainsKey(x)) follow.Add(x);
                        foreach (var (t, _) in Edges(x)) if (!engine.IsBack(x, t)) todo.Push(t);
                    }
                foreach (var e in entries) follow.Remove(e.p);
            }
            var top = g.Min(n => pos[n].y) - R / 2;
            if (exits.Count > 0)
            {
                var horizontal = exits.All(e => Math.Abs(ideal[e.s].y - ideal[e.n].y) < R / 2 && ideal[e.s].x > ideal[e.n].x);
                if (horizontal)
                {
                    var dx = exits.Max(e => pos[e.n].x + ideal[e.s].x - ideal[e.n].x - at[e.s].x);
                    if (dx > 0)
                    {
                        var rowY = exits.Select(e => at[e.s].y).ToList();
                        var minX = exits.Min(e => at[e.s].x);
                        foreach (var x in follow.Where(f => rowY.Any(y => Math.Abs(at[f].y - y) < R / 2) && at[f].x >= minX).ToList())
                            at[x] = (at[x].x + dx, at[x].y);
                    }
                }
                else
                {
                    var down = exits.Where(e => ideal[e.s].y > ideal[e.n].y).ToList();
                    var dy = down.Count == 0 ? 0 : down.Max(e => pos[e.n].y + ideal[e.s].y - ideal[e.n].y - at[e.s].y);
                    if (dy > 0)
                        foreach (var x in follow.Where(f => at[f].y >= top).ToList()) at[x] = (at[x].x, Down(at[x].y, dy));
                }
            }
            // Clear of everything already there: what follows the group moves down a row; anything else, the group steps
            // right a column.
            IFlowNode? Clash()
            {
                foreach (var n in g)
                    foreach (var (o, p) in at)
                        if (Math.Abs(pos[n].y - p.y) < NodeHeight
                            && Math.Abs(pos[n].x - p.x) < Math.Max(NodeWidth, (LabelWidth(LabelOf(n)) + LabelWidth(LabelOf(o))) / 2 * Px + 6 * Px))
                            return o;
                return null;
            }
            for (var i = 0; i < 16 && Clash() is { } hit; i++)
            {
                if (follow.Contains(hit) && at[hit].y >= top)
                    foreach (var x in follow.Where(f => at[f].y >= top).ToList()) at[x] = (at[x].x, Down(at[x].y, R));
                else
                    foreach (var n in g) pos[n] = (pos[n].x + C, pos[n].y);
            }
            foreach (var n in g) at[n] = pos[n];
        }
        foreach (var (n, p) in at)
        {
            n.HorizontalPosition = p.x;
            n.VerticalPosition = p.y;
        }
        // A comment moves with the node it sits beside. A new one that annotates a node goes left of it, on its row.
        var placedComments = new List<(double x0, double y0, double x1, double y1)>();
        foreach (var c in all.Where(IsComment))
        {
            var (w, h) = CommentSize(CommentText(c));
            if (!old.Pos.TryGetValue(Key(c), out var cp)) continue;
            var near = nodes.Where(n => origin.ContainsKey(n)).OrderBy(n => Math.Pow(origin[n].x - cp.x, 2) + Math.Pow(origin[n].y - cp.y, 2)).FirstOrDefault();
            if (near is not null)
            {
                c.HorizontalPosition = cp.x + near.HorizontalPosition - origin[near].x;
                c.VerticalPosition = cp.y + near.VerticalPosition - origin[near].y;
            }
            placedComments.Add((c.HorizontalPosition - w / 2, c.VerticalPosition - h / 2, c.HorizontalPosition + w / 2, c.VerticalPosition + h / 2));
        }
        foreach (var c in all.Where(c => IsComment(c) && !old.Pos.ContainsKey(Key(c))))
        {
            var (w, h) = CommentSize(CommentText(c));
            if (Annotates(c, nodes) is not { } node || LeftOf(node, w, h, nodes, placedComments) is not { } spot) continue;
            (c.HorizontalPosition, c.VerticalPosition) = spot;
            placedComments.Add((spot.x - w / 2, spot.y - h / 2, spot.x + w / 2, spot.y + h / 2));
        }
    }
}
