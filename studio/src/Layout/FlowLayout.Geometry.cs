using System.Linq;

namespace ServiceStudioBridge.Layout
{
    public static partial class FlowLayout
    {
        // Integer geometry on the grid and on doubled model units: no floating point anywhere, so the same flow
        // comes out identical on every machine (LAYOUT.md, Changing the algorithm).
        private static int Abs(int v) { return v < 0 ? -v : v; }
        private static int Min(int a, int b) { return a < b ? a : b; }
        private static int Max(int a, int b) { return a > b ? a : b; }
        private static int Sign(int v) { return v > 0 ? 1 : v < 0 ? -1 : 0; }

        // Direction of a connector as one of 8 compass steps, clockwise from north.
        private static int Dir(int dx, int dy)
        {
            return Sign(dx) == 0 ? (dy < 0 ? 0 : 4) : Sign(dx) > 0 ? 2 + Sign(dy) : 6 - Sign(dy);
        }

        // True when the cell (cx, cy) lies on the straight connector between two cells.
        private static bool Through(int ax, int ay, int bx, int by, int cx, int cy)
        {
            if ((cx == ax && cy == ay) || (cx == bx && cy == by)) return false;
            if ((bx - ax) * (cy - ay) - (by - ay) * (cx - ax) != 0) return false;
            return (cx - ax) * (cx - bx) <= 0 && (cy - ay) * (cy - by) <= 0;
        }

        private static int Side(int ax, int ay, int bx, int by, int cx, int cy)
        {
            return Sign((bx - ax) * (cy - ay) - (by - ay) * (cx - ax));
        }

        private static bool Crosses(int ax, int ay, int bx, int by, int cx, int cy, int dx, int dy)
        {
            if ((ax == cx && ay == cy) || (ax == dx && ay == dy) || (bx == cx && by == cy) || (bx == dx && by == dy))
                return false;
            return Side(ax, ay, bx, by, cx, cy) * Side(ax, ay, bx, by, dx, dy) < 0
                && Side(cx, cy, dx, dy, ax, ay) * Side(cx, cy, dx, dy, bx, by) < 0;
        }

        // True when the cell (c, q) is on the straight connector between two
        // cells, or less than half a cell from it along its own column or row
        // (rows in half rows: half a cell is one of them).
        private static bool Near(int c1, int r1, int c2, int r2, int c, int q)
        {
            if ((c - c1) * (c - c2) < 0 && Abs((r2 - r1) * (c - c1) - (q - r1) * (c2 - c1)) < Abs(c2 - c1))
                return true;
            return (q - r1) * (q - r2) < 0 && 2 * Abs((c2 - c1) * (q - r1) - (c - c1) * (r2 - r1)) < Abs(r2 - r1);
        }

        private static long FloorDiv(long a, long b)
        {
            var q = a / b;
            return q * b != a && (a < 0) != (b < 0) ? q - 1 : q;
        }

        private static long CeilDiv(long a, long b) { return -FloorDiv(-a, b); }

        // True when the segment between two points misses the box { x1, y1, x2, y2 }; all doubled.
        private static bool Misses(long ax, long ay, long bx, long by, long[] box)
        {
            if (ax < box[0] && bx < box[0] || ax > box[2] && bx > box[2]
                || ay < box[1] && by < box[1] || ay > box[3] && by > box[3])
                return true;
            long sx = bx - ax, sy = by - ay;
            var c = new[]
            {
                sx * (box[1] - ay) - sy * (box[0] - ax),
                sx * (box[1] - ay) - sy * (box[2] - ax),
                sx * (box[3] - ay) - sy * (box[0] - ax),
                sx * (box[3] - ay) - sy * (box[2] - ax),
            };
            return c.All(v => v > 0) || c.All(v => v < 0);
        }
    }
}
