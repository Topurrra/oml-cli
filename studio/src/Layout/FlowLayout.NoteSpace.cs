using System;
using System.Collections.Generic;
using System.Linq;

namespace ServiceStudioBridge.Layout
{
    public static partial class FlowLayout
    {
        // Cost along one axis of a note at lo..lo+size, linked to points given doubled
        // (a2 = 2 * position, so a centre stays an integer): k * TIGHT per squared
        // distance from each point to the note, plus the squared distance from the
        // point to the note's centre. With k = 0 and one point, it is the squared
        // distance a note moves from where it was.
        private static long AxisCost(int[] a2, int k, int lo, int size)
        {
            long cost = 0;
            foreach (var a in a2)
            {
                long d = a < 2L * lo ? 2L * lo - a : a > 2L * (lo + size) ? a - 2L * (lo + size) : 0;
                long c = a - 2L * lo - size;
                cost += k * TIGHT * d * d + c * c;
            }
            return cost;
        }

        // The position along one axis with the lowest cost (the cost is convex).
        private static int AxisBest(int[] a2, int k, int size)
        {
            int lo = 0, hi = 1 << 20;
            while (hi - lo > 2)
            {
                var m1 = lo + (hi - lo) / 3;
                var m2 = hi - (hi - lo) / 3;
                if (AxisCost(a2, k, m1, size) <= AxisCost(a2, k, m2, size)) hi = m2; else lo = m1;
            }
            var best = lo;
            for (var v = lo; v <= hi; v++) if (AxisCost(a2, k, v, size) < AxisCost(a2, k, best, size)) best = v;
            return best;
        }

        // True when a note's top-left corner (x, y) is in none of the blocked areas:
        // open rectangles x1 < x < x2, y1 < y < y2 of top-left corners.
        private static bool Free(int x, int y, int[][] blocked)
        {
            return x >= 0 && y >= 0 && !blocked.Any(b => b[0] < x && x < b[1] && b[2] < y && y < b[3]);
        }

        // The rows (top y) from which the link of a w by h note whose left edge is at
        // x, drawn from the note's centre to the point e, would run through the box
        // { x1, y1, x2, y2 } (e and box doubled): an open interval { below, above }
        // of rows, or null when no row would.
        private static long[]? LinkRows(int x, int w, int h, long[] e, long[] box)
        {
            long cx = 2L * x + w, px = e[0], py = e[1];
            long left = cx < px ? cx : px, right = cx < px ? px : cx;
            long bx1 = box[0] > left ? box[0] : left, bx2 = box[2] < right ? box[2] : right;
            if (bx1 > bx2) return null;
            long lo, hi;
            if (cx == px)
            {
                if (box[1] > py) { lo = box[1]; hi = BIG; }
                else { lo = -BIG; hi = box[3]; }
            }
            else
            {
                // d from the point along x, the link is within the box's rows for a note
                // centre (cy) between py + (y1 - py) * span / d and py + (y2 - py) * span / d.
                long span = cx > px ? cx - px : px - cx;
                long near = cx > px ? bx1 - px : px - bx2, far = cx > px ? bx2 - px : px - bx1;
                lo = BIG;
                hi = -BIG;
                foreach (var d in new[] { near, far })
                {
                    var a = d == 0 ? (box[1] < py ? -BIG : BIG) : py + FloorDiv((box[1] - py) * span, d);
                    var b = d == 0 ? (box[3] > py ? BIG : -BIG) : py + CeilDiv((box[3] - py) * span, d);
                    if (a < lo) lo = a;
                    if (b > hi) hi = b;
                }
            }
            return new[] { lo <= -BIG ? -BIG : FloorDiv(lo - h, 2) - 1, hi >= BIG ? BIG : CeilDiv(hi - h, 2) + 1 };
        }

        // The rows (top y) at which a w by h note whose left edge is at x would come
        // within CLEAR of the connector { x1, y1, x2, y2 } (doubled): an open
        // interval { below, above } of rows, or null when none would.
        private static long[]? LineRows(int x, int w, int h, long[] line)
        {
            long l = 2L * (x - CLEAR), r = 2L * (x + w + CLEAR);
            long ax = line[0], ay = line[1], bx = line[2], by = line[3];
            if (ax > bx) { ax = line[2]; ay = line[3]; bx = line[0]; by = line[1]; }
            if (bx < l || ax > r) return null;
            long lo = ay < by ? ay : by, hi = ay < by ? by : ay;
            if (ax != bx)
            {
                long cl = ax > l ? ax : l, cr = bx < r ? bx : r;
                var yl = ay * (bx - ax) + (by - ay) * (cl - ax);
                var yr = ay * (bx - ax) + (by - ay) * (cr - ax);
                lo = FloorDiv(yl < yr ? yl : yr, bx - ax);
                hi = CeilDiv(yl < yr ? yr : yl, bx - ax);
            }
            return new[] { FloorDiv(lo, 2) - h - CLEAR - 1, CeilDiv(hi, 2) + CLEAR + 1 };
        }

        // Where a w by h note comes to rest: the free top-left corner with the lowest
        // cost, as { x, y, tier }. The cost is separate along each axis, so for each
        // x worth trying (the best position along x, or the edge of a blocked area)
        // the best y is the best position along y, or an edge of the rows shut in
        // that column: blocked areas, the rows where the note would lie on a
        // connector (wires), and the rows from which one of the note's links (ends,
        // doubled) would run through a box it must miss (avoid, per link). Tier 0
        // keeps clear of all of them; when no place does, tier 1 lets the links
        // cross a node, and tier 2 is merely free.
        private static int[] Settle(
            int w, int h, int[] ax2, int[] ay2, int k, int[][] blocked, long[][] ends, long[][][] avoid, long[][] wires)
        {
            var xs = new[] { AxisBest(ax2, k, w), 0 }.Concat(blocked.SelectMany(b => new[] { b[0], b[1] }))
                .Where(v => v >= 0).Distinct().OrderBy(v => v).ToArray();
            var best = AxisBest(ay2, k, h);
            for (var pass = ends.Length > 0 ? 0 : wires.Length > 0 ? 1 : 2; pass < 3; pass++)
            {
                int[]? spot = null;
                var lowest = -1L;
                foreach (var x in xs)
                {
                    var costX = AxisCost(ax2, k, x, w);
                    if (spot != null && costX > lowest) continue;
                    var merged = ShutRows(x, w, h, pass, blocked, ends, avoid, wires);
                    var around = merged.FirstOrDefault(r => r[0] < best && best < r[1]);
                    foreach (var y in (around == null ? new long[] { best } : around).Where(v => v >= 0 && v < BIG / 2))
                    {
                        var cost = costX + AxisCost(ay2, k, (int)y, h);
                        if (spot == null || cost < lowest
                            || cost == lowest && (y < spot[1] || y == spot[1] && x < spot[0]))
                        {
                            lowest = cost;
                            spot = new[] { x, (int)y, pass };
                        }
                    }
                }
                if (spot != null) return spot;
            }
            return new[] { xs[xs.Length - 1], 0, 2 };
        }

        // The rows shut to a note whose left edge is at x, at Settle's pass: merged open intervals, in order.
        private static List<long[]> ShutRows(
            int x, int w, int h, int pass, int[][] blocked, long[][] ends, long[][][] avoid, long[][] wires)
        {
            var shut = blocked.Where(b => b[0] < x && x < b[1]).Select(b => new long[] { b[2], b[3] })
                .Concat(new[] { new[] { -BIG, 0L } });
            if (pass < 2) shut = shut.Concat(wires.Select(line => LineRows(x, w, h, line)).OfType<long[]>());
            if (pass < 1)
            {
                shut = shut.Concat(ends.SelectMany((e, i) => avoid[i].Select(box => LinkRows(x, w, h, e, box)))
                    .OfType<long[]>());
            }
            var merged = Array.Empty<long[]>().ToList();
            foreach (var r in shut.OrderBy(r => r[0]).ThenBy(r => r[1]))
            {
                if (merged.Count > 0 && r[0] < merged[merged.Count - 1][1])
                {
                    if (r[1] > merged[merged.Count - 1][1]) merged[merged.Count - 1][1] = r[1];
                }
                else merged.Add(new[] { r[0], r[1] });
            }
            return merged;
        }

        // The first free top-left corner from (x, y) one way along a row (dx = 1 right,
        // -1 left) or a column (dy = 1 down, -1 up), or null when there is none.
        private static int[]? Slide(int x, int y, int dx, int dy, int[][] blocked)
        {
            var spans = (dx != 0
                    ? blocked.Where(b => b[2] < y && y < b[3]).Select(b => new[] { b[0], b[1] })
                    : blocked.Where(b => b[0] < x && x < b[1]).Select(b => new[] { b[2], b[3] }))
                .OrderBy(r => r[0]).ThenBy(r => r[1]);
            var merged = Array.Empty<int[]>().ToList();
            foreach (var r in spans)
            {
                if (merged.Count > 0 && r[0] < merged[merged.Count - 1][1])
                {
                    if (r[1] > merged[merged.Count - 1][1]) merged[merged.Count - 1][1] = r[1];
                }
                else merged.Add(new[] { r[0], r[1] });
            }
            var v = dx != 0 ? x : y;
            var around = merged.FirstOrDefault(r => r[0] < v && v < r[1]);
            if (around != null) v = dx + dy > 0 ? around[1] : around[0];
            if (v < 0) return null;
            return dx != 0 ? new[] { v, y } : new[] { x, v };
        }

        // Top-left corners at which a w by h note would come within gap of another note at (x, y, w, h).
        private static int[] NoteBlock(int w, int h, int[] other, int gap)
        {
            return new[]
            {
                other[0] - w - gap, other[0] + other[2] + gap, other[1] - h - gap, other[1] + other[3] + gap
            };
        }
    }
}
