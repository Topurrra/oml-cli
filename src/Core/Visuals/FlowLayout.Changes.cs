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
        var detection = new MoveDetection(old, nodes, key, kept, fresh);
        var moved = detection.Moved();
        var place = fresh.Concat(moved).ToHashSet();
        if (place.Count == 0) return;
        new ChangePlacement(old, all, nodes, key, kept, place, moved, detection.Preds).Run();
        // Quality gate: if an incremental edit still leaves overlaps, arrow-over-node hits, or edge crossings
        // (and autoLayout is allowed), compare against a fresh whole-flow layout and adopt it if strictly cleaner.
        if (!keep)
        {
            var editedPos = nodes.ToDictionary(n => n, n => (n.HorizontalPosition, n.VerticalPosition));
            var editedScore = ScoreLayout(nodes, editedPos);
            if (!editedScore.IsClean)
            {
                var snapshot = nodes.ToDictionary(n => n, n => (n.HorizontalPosition, n.VerticalPosition));
                var commentSnap = all.Where(IsComment).ToDictionary(c => c, c => (c.HorizontalPosition, c.VerticalPosition));
                Layout(owner, fresh: false, split: false);
                var freshPos = nodes.ToDictionary(n => n, n => (n.HorizontalPosition, n.VerticalPosition));
                var freshScore = ScoreLayout(nodes, freshPos);
                if (freshScore.Penalty >= editedScore.Penalty)
                {
                    foreach (var (n, p) in snapshot) { n.HorizontalPosition = p.Item1; n.VerticalPosition = p.Item2; }
                    foreach (var (c, p) in commentSnap) { c.HorizontalPosition = p.Item1; c.VerticalPosition = p.Item2; }
                }
            }
        }
    }

    // Finds the kept nodes that moved: a kept node whose nearest kept predecessors (through deleted, new or other moved
    // nodes) are none of the old ones. Taking a statement out of one place and putting it in another moves only it.
    sealed class MoveDetection
    {
        readonly Dictionary<string, List<string>> oldPreds = new();
        readonly HashSet<string> present;
        readonly Dictionary<IFlowNode, string> key;
        readonly HashSet<IFlowNode> kept, fresh;
        public readonly Dictionary<IFlowNode, List<IFlowNode>> Preds;

        public MoveDetection(
            FlowState old,
            List<IFlowNode> nodes,
            Dictionary<IFlowNode, string> key,
            HashSet<IFlowNode> kept,
            HashSet<IFlowNode> fresh)
        {
            (this.key, this.kept, this.fresh) = (key, kept, fresh);
            Preds = nodes.ToDictionary(n => n, _ => new List<IFlowNode>());
            foreach (var n in nodes) foreach (var (t, _) in Edges(n)) if (Preds.TryGetValue(t, out var list))
                list.Add(n);
            foreach (var (f, t, _) in old.Links)
            {
                if (!oldPreds.TryGetValue(t, out var l)) oldPreds[t] = l = new();
                l.Add(f);
            }
            present = key.Values.ToHashSet();
        }

        HashSet<string> OldAnc(string k, HashSet<string> through)
        {
            var seen = new HashSet<string>();
            var result = new HashSet<string>();
            var todo = new Stack<string>();
            todo.Push(k);
            while (todo.TryPop(out var x))
                foreach (var p in oldPreds.GetValueOrDefault(x) ?? new())
                    if (seen.Add(p))
                    {
                        if (!present.Contains(p) || through.Contains(p)) todo.Push(p); else result.Add(p);
                    }
            return result;
        }

        HashSet<string> NewAnc(IFlowNode n, HashSet<IFlowNode> through)
        {
            var seen = new HashSet<IFlowNode>();
            var result = new HashSet<string>();
            var todo = new Stack<IFlowNode>();
            todo.Push(n);
            while (todo.TryPop(out var x))
                foreach (var p in Preds[x])
                    if (seen.Add(p))
                    {
                        if (fresh.Contains(p) || through.Contains(p)) todo.Push(p); else result.Add(key[p]);
                    }
            return result;
        }

        public HashSet<IFlowNode> Moved()
        {
            var moved =
                kept.Where(
                    n =>
                        !IsStart(n) && n is not IExceptionHandlerNode && oldPreds.ContainsKey(key[n])
                        && Preds[n].Count > 0
                && !OldAnc(key[n], new()).Overlaps(NewAnc(n, new()))).ToHashSet();
            for (var changed = true; changed;)
            {
                changed = false;
                foreach (var n in moved.ToList())
                {
                    var others = moved.Where(o => o != n).ToHashSet();
                    if (OldAnc(key[n], others.Select(o => key[o]).ToHashSet()).Overlaps(NewAnc(n, others)))
                    {
                        moved.Remove(n);
                        changed = true;
                    }
                }
            }
            return moved;
        }
    }

    // Puts the new and moved nodes of an edited flow beside the kept ones, which stay where the developer left them.
    sealed class ChangePlacement
    {
        readonly FlowState old;
        readonly List<IFlowNode> all, nodes;
        readonly HashSet<IFlowNode> place;
        readonly Dictionary<IFlowNode, List<IFlowNode>> preds;
        readonly Steps steps;
        readonly Engine engine;
        readonly Dictionary<IFlowNode, (int x, int y)> ideal;
        // Where each node is now; a placed group is added to it, so the groups after it keep clear of it.
        readonly Dictionary<IFlowNode, (int x, int y)> at;
        // Where each node was before the edit, for the comments that sit beside them.
        readonly Dictionary<IFlowNode, (int x, int y)> origin;
        readonly int row, col;

        public ChangePlacement(
            FlowState old,
            List<IFlowNode> all,
            List<IFlowNode> nodes,
            Dictionary<IFlowNode, string> key,
            HashSet<IFlowNode> kept,
            HashSet<IFlowNode> place, HashSet<IFlowNode> moved, Dictionary<IFlowNode, List<IFlowNode>> preds)
        {
            (this.old, this.all, this.nodes, this.place, this.preds) = (old, all, nodes, place, preds);
            // The developer's own row and column steps, exactly (their most common vertical and horizontal link), so
            // new rows line up with the old ones; else the inferred or default steps.
            var starts = nodes.Where(IsStart).Select(n => key[n]).ToHashSet();
            steps = EditSteps(old, InferOld(old, starts), starts);
            engine = new Engine(nodes, snap: false, figures: false);
            foreach (var n in kept.Where(n => n is L.IIfNode))
                foreach (var (t, _) in Edges(n))
                    if (kept.Contains(t) && t.HorizontalPosition - n.HorizontalPosition > Grid * 2
                        && Math.Abs(t.VerticalPosition - n.VerticalPosition) < Grid * 2)
                        engine.Prefer(n, t);
            engine.Run(steps);
            ideal = nodes.ToDictionary(n => n, n => engine.Position(n));
            at =
                nodes.Where(n => !place.Contains(n))
                    .ToDictionary(n => n, n => (x: n.HorizontalPosition, y: n.VerticalPosition));
            origin = at.ToDictionary(p => p.Key, p => p.Value);
            foreach (var n in moved) origin[n] = old.Pos[key[n]];
            (row, col) = ((int)Math.Round(steps.R), (int)Math.Round(steps.C));
        }

        public void Run()
        {
            foreach (var g in Groups().OrderBy(g => g.Min(n => ideal[n].y)).ThenBy(g => g.Min(n => ideal[n].x)))
                PlaceGroup(g);
            ResolveEditCrowdingAndArrows();
            foreach (var (n, p) in at)
            {
                n.HorizontalPosition = p.x;
                n.VerticalPosition = p.y;
            }
            PlaceComments();
            ShiftOntoCanvas(all);
        }

        // Edit-preserving ODC-style OpenGap(1300) + ArrowsOverNodes(500):
        // If any newly placed/moved node is crowded (< MinNodeDistance or overlapping boxes) or causes an
        // edge touching it to pass within ArrowClearance (500) of an unrelated node, nudge ONLY the newly
        // placed node to the nearest clean grid-snapped cell so human-placed kept nodes stay put.
        void ResolveEditCrowdingAndArrows()
        {
            static bool Crowded(IFlowNode a, (int x, int y) pa, IFlowNode b, (int x, int y) pb)
            {
                var dx = (double)pa.x - pb.x;
                var dy = (double)pa.y - pb.y;
                if (dx * dx + dy * dy < MinNodeDistance * MinNodeDistance) return true;
                return Boxes(a, pa.x, pa.y).Any(ba => Boxes(b, pb.x, pb.y).Any(bb => Hit(ba, bb)));
            }

            var placed = place.Where(at.ContainsKey).ToList();
            if (placed.Count == 0) return;

            bool HasBadArrow(IFlowNode node, (int x, int y) candidate)
            {
                var orig = at[node];
                at[node] = candidate;
                try
                {
                    return ArrowsOverNodes(nodes, at).Any(h =>
                        ReferenceEquals(h.from, node) || ReferenceEquals(h.to, node) || ReferenceEquals(h.hit, node));
                }
                finally
                {
                    at[node] = orig;
                }
            }

            int CrossingsWith(IFlowNode node, (int x, int y) candidate)
            {
                var orig = at[node];
                at[node] = candidate;
                try { return ScoreLayout(nodes, at).Crossings; }
                finally { at[node] = orig; }
            }

            for (var pass = 0; pass < 32; pass++)
            {
                var movedAny = false;
                var curCrossings = ScoreLayout(nodes, at).Crossings;
                foreach (var n in placed)
                {
                    var p = at[n];
                    var isCrowded = at.Any(kv => !ReferenceEquals(kv.Key, n) && Crowded(n, p, kv.Key, kv.Value));
                    var hasArrowHit = !isCrowded && HasBadArrow(n, p);
                    var hasCrossing = !isCrowded && !hasArrowHit && curCrossings > 0;
                    if (!isCrowded && !hasArrowHit && !hasCrossing) continue;

                    for (var ring = 1; ring <= 8; ring++)
                    {
                        var candidates = new[]
                        {
                            (x: Snap(p.x + ring * col, Grid), y: p.y),
                            (x: p.x, y: Snap(p.y + ring * row, Grid)),
                            (x: Snap(p.x + ring * col, Grid), y: Snap(p.y + ring * row, Grid)),
                            (x: Snap(p.x - ring * col, Grid), y: p.y),
                        };
                        var picked = false;
                        foreach (var cand in candidates)
                        {
                            if (cand.x < CanvasMargin || cand.y < CanvasMargin) continue;
                            if (at.Any(kv => !ReferenceEquals(kv.Key, n) && Crowded(n, cand, kv.Key, kv.Value)))
                                continue;
                            if (HasBadArrow(n, cand)) continue;
                            var nextCross = CrossingsWith(n, cand);
                            if (hasCrossing ? nextCross >= curCrossings : nextCross > curCrossings) continue;
                            at[n] = cand;
                            curCrossings = nextCross;
                            movedAny = true;
                            picked = true;
                            break;
                        }
                        if (picked) break;
                    }
                }
                if (!movedAny) break;
            }
        }

        // Moves a conflicting side-branch leaf End (0 outgoing edges, 1 predecessor to its right) beside its
        // predecessor so a newly inserted spine branch stays plumb with zero X crossing.
        bool RelocateLeafEnd(IFlowNode hit, List<IFlowNode> g, Dictionary<IFlowNode, (int x, int y)> pos)
        {
            if (hit is not L.IEndNode || Edges(hit).Any()) return false;
            var ps = preds.GetValueOrDefault(hit);
            if (ps is not { Count: 1 } || !at.TryGetValue(ps[0], out var pp)) return false;
            var hp = at[hit];
            if (pp.x <= hp.x) return false;
            foreach (var cand in new[]
            {
                (x: Snap(pp.x + col, Grid), y: pp.y),
                (x: pp.x, y: Snap(pp.y + row, Grid)),
            })
            {
                if (cand.x < CanvasMargin || cand.y < CanvasMargin) continue;
                var taken = at.Any(kv => !ReferenceEquals(kv.Key, hit)
                                         && Math.Abs(kv.Value.x - cand.x) < NodeWidth
                                         && Math.Abs(kv.Value.y - cand.y) < NodeHeight)
                            || g.Any(n => Math.Abs(pos[n].x - cand.x) < NodeWidth
                                          && Math.Abs(pos[n].y - cand.y) < NodeHeight);
                if (taken) continue;
                at[hit] = cand;
                return true;
            }
            return false;
        }

        // The nodes to place, connected among themselves.
        List<List<IFlowNode>> Groups()
        {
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
            return groups;
        }

        // A node on the grid that moves down to make room stays on it (a step is a whole step rounded to a unit).
        static int Down(int y, int d) => Math.Abs(y - Snap(y, Grid)) <= 1 ? Math.Max(y, Snap(y + d, Grid)) : y + d;

        void PlaceGroup(List<IFlowNode> g)
        {
            var entries = g.SelectMany(n => preds[n].Where(at.ContainsKey).Select(p => (p, n))).ToList();
            var pos = entries.Count > 0 ? PositionBelowEntry(g, entries) : PositionAsHandler(g);
            var (follow, top) = MakeRoom(g, pos, entries);
            ClearOfNeighbours(g, pos, follow, top);
            foreach (var n in g) at[n] = pos[n];
        }

        // On the grid: rows placed from a Start half a step off it go RowPhase steps further (as Layout places them);
        // rows placed from a node on the grid snap to it (the exact row step can be a unit off a whole step).
        static void Align(List<IFlowNode> g, Dictionary<IFlowNode, (int x, int y)> pos, int fromY, bool fromStart)
        {
            if (fromStart && HalfOff(fromY)) foreach (var n in g) pos[n] = (pos[n].x, OnGrid(pos[n].y));
            else if (Math.Abs(fromY - Snap(fromY, Grid)) <= 1) foreach (var n in g)
                pos[n] = (pos[n].x, Snap(pos[n].y, Grid));
        }

        Dictionary<IFlowNode, (int x, int y)> PositionBelowEntry(
            List<IFlowNode> g, List<(IFlowNode p, IFlowNode n)> entries)
        {
            var pos = new Dictionary<IFlowNode, (int x, int y)>();
            var anchor = entries.OrderBy(e => engine.Order(e.p)).First().p;
            foreach (var n in g)
                pos[n] = (at[anchor].x + ideal[n].x - ideal[anchor].x, at[anchor].y + ideal[n].y - ideal[anchor].y);
            Align(g, pos, at[anchor].y, IsStart(anchor));
            // A group the flow runs straight down through goes in the column the flow goes on in (the node it leads
            // to).
            var through = g.SelectMany(n => Edges(n).Where(e => at.ContainsKey(e.target) && !engine.IsBack(n, e.target)
                && ideal[e.target].x == ideal[n].x && ideal[e.target].y > ideal[n].y && at[e.target].y > at[anchor].y)
                    .Select(e => (n, s: e.target))).FirstOrDefault();
            if (through.s is not null && ideal[anchor].x == ideal[through.n].x)
            {
                var dx = at[through.s].x - pos[through.n].x;
                foreach (var n in g) pos[n] = (pos[n].x + dx, pos[n].y);
            }
            return pos;
        }

        // A new handler (or a part nothing leads to): on the Start row, right of the flow.
        Dictionary<IFlowNode, (int x, int y)> PositionAsHandler(List<IFlowNode> g)
        {
            var pos = new Dictionary<IFlowNode, (int x, int y)>();
            var root = g.OrderBy(n => engine.Order(n)).First();
            var start = at.Keys.FirstOrDefault(IsStart);
            var y0 = start is not null ? at[start].y : at.Values.Min(p => p.y);
            var x0 = at.Values.Max(p => p.x) + steps.HandlerGap * col;
            foreach (var n in g) pos[n] = (x0 + ideal[n].x - ideal[root].x, y0 + ideal[n].y - ideal[root].y);
            Align(g, pos, y0, start is not null);
            return pos;
        }

        // Make room: what the group leads to (and what follows it) moves down, or right for a group on a side row.
        // Found through nodes not placed yet as well (a later group), so nothing below is left behind.
        (HashSet<IFlowNode> follow, int top) MakeRoom(
            List<IFlowNode> g, Dictionary<IFlowNode, (int x, int y)> pos, List<(IFlowNode p, IFlowNode n)> entries)
        {
            var exits =
                g.SelectMany(
                    n =>
                        Edges(n).Where(e => at.ContainsKey(e.target) && !engine.IsBack(n, e.target))
                            .Select(e => (n, s: e.target))).ToList();
            var follow = new HashSet<IFlowNode>();
            var seen = new HashSet<IFlowNode>(g);
            var todo =
                new Stack<IFlowNode>(
                    g.SelectMany(n => Edges(n).Where(e => !engine.IsBack(n, e.target)).Select(e => e.target)));
            while (todo.TryPop(out var x))
                if (seen.Add(x))
                {
                    if (at.ContainsKey(x)) follow.Add(x);
                    foreach (var (t, _) in Edges(x)) if (!engine.IsBack(x, t)) todo.Push(t);
                }
            foreach (var e in entries) follow.Remove(e.p);
            var top = g.Min(n => pos[n].y) - row / 2;
            if (exits.Count == 0) return (follow, top);
            var horizontal =
                exits.All(e => Math.Abs(ideal[e.s].y - ideal[e.n].y) < row / 2 && ideal[e.s].x > ideal[e.n].x);
            if (horizontal)
            {
                var dx = exits.Max(e => pos[e.n].x + ideal[e.s].x - ideal[e.n].x - at[e.s].x);
                if (dx > 0)
                {
                    var rowY = exits.Select(e => at[e.s].y).ToList();
                    var minX = exits.Min(e => at[e.s].x);
                    foreach (var x in follow.Where(
                        f => rowY.Any(y => Math.Abs(at[f].y - y) < row / 2) && at[f].x >= minX).ToList())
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
            return (follow, top);
        }

        // Clear of everything already there: what follows the group moves down a row; anything else, the group steps
        // right a column.
        void ClearOfNeighbours(
            List<IFlowNode> g, Dictionary<IFlowNode, (int x, int y)> pos, HashSet<IFlowNode> follow, int top)
        {
            IFlowNode? Clash()
            {
                foreach (var n in g)
                    foreach (var (o, p) in at)
                        if (Math.Abs(pos[n].y - p.y) < NodeHeight
                            && Math.Abs(pos[n].x - p.x) < Math.Max(
                                NodeWidth, (LabelWidth(LabelOf(n)) + LabelWidth(LabelOf(o))) / 2 * Px + 6 * Px))
                            return o;
                return null;
            }
            for (var i = 0; i < 16 && Clash() is { } hit; i++)
            {
                if (follow.Contains(hit) && at[hit].y >= top)
                    foreach (var x in follow.Where(f => at[f].y >= top).ToList()) at[x] = (at[x].x, Down(at[x].y, row));
                else if (RelocateLeafEnd(hit, g, pos))
                    continue;
                else
                    foreach (var n in g) pos[n] = (pos[n].x + col, pos[n].y);
            }
        }

        // A comment moves with the node it sits beside. A new one that annotates a node goes left of it, on its row.
        void PlaceComments()
        {
            var placedComments = new List<(double x0, double y0, double x1, double y1)>();
            foreach (var c in all.Where(IsComment))
            {
                var (w, h) = CommentSize(CommentText(c));
                if (!old.Pos.TryGetValue(Key(c), out var cp)) continue;
                var near =
                    nodes.Where(n => origin.ContainsKey(n))
                        .OrderBy(n => Math.Pow(origin[n].x - cp.x, 2) + Math.Pow(origin[n].y - cp.y, 2))
                        .FirstOrDefault();
                if (near is not null)
                {
                    c.HorizontalPosition = cp.x + near.HorizontalPosition - origin[near].x;
                    c.VerticalPosition = cp.y + near.VerticalPosition - origin[near].y;
                }
                placedComments.Add(
                    (
                        c.HorizontalPosition - w / 2,
                        c.VerticalPosition - h / 2,
                        c.HorizontalPosition + w / 2,
                        c.VerticalPosition + h / 2));
            }
            foreach (var c in all.Where(c => IsComment(c) && !old.Pos.ContainsKey(Key(c))))
            {
                var (w, h) = CommentSize(CommentText(c));
                if (Annotates(c, nodes) is not { } node || LeftOf(node, w, h, nodes, placedComments) is not { } spot)
                    continue;
                (c.HorizontalPosition, c.VerticalPosition) = spot;
                placedComments.Add((spot.x - w / 2, spot.y - h / 2, spot.x + w / 2, spot.y + h / 2));
            }
        }
    }
}
