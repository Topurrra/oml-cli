namespace OmlCli.Core.Visuals;

static partial class ImageTrace
{
    // 5x5 maximum (rows, then columns): 2 pixels around. `scratch` is a buffer of the same size.
    static void Dilate(float[] source, float[] result, float[] scratch, int w, int h)
    {
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var m = 0f;
                for (var d = Math.Max(0, x - 2); d <= Math.Min(w - 1, x + 2); d++) m = Math.Max(m, source[y * w + d]);
                scratch[y * w + x] = m;
            }
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var m = 0f;
                for (var d = Math.Max(0, y - 2); d <= Math.Min(h - 1, y + 2); d++) m = Math.Max(m, scratch[d * w + x]);
                result[y * w + x] = m;
            }
    }

    // 3x3 minimum (rows, then columns), edges clamped. `scratch` is a buffer of the same size.
    static void Erode(float[] source, float[] result, float[] scratch, int w, int h)
    {
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x;
                scratch[i] =
                    Math.Min(
                        source[i],
                        Math.Min(source[y * w + Math.Max(0, x - 1)], source[y * w + Math.Min(w - 1, x + 1)]));
            }
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
                result[y * w + x] =
                    Math.Min(
                        scratch[y * w + x],
                        Math.Min(scratch[Math.Max(0, y - 1) * w + x], scratch[Math.Min(h - 1, y + 1) * w + x]));
    }

    static double Area(List<(double X, double Y)> loop)
    {
        double a = 0;
        for (int i = 0, j = loop.Count - 1; i < loop.Count; j = i++)
            a += (loop[j].X + loop[i].X) * (loop[j].Y - loop[i].Y);
        return a / 2;
    }

    // Marching squares at 0.5 over pixel centres, with a border of zeros so every contour closes. Each crossing on a
    // grid edge starts exactly one segment and ends one, all with the inside on the same side, so outlines and holes
    // come out with opposite directions and the nonzero fill rule draws holes as holes.
    // `next` is a reusable buffer of 2 x (w + 2) x (h + 2) entries.
    static IEnumerable<List<(double X, double Y)>> Contours(float[] f, int w, int h, int[] next)
    {
        int gw = w + 2, gh = h + 2;
        double F(int gx, int gy) => gx < 1 || gy < 1 || gx > w || gy > h ? 0 : f[(gy - 1) * w + gx - 1];
        Array.Fill(next, -1);
        int H(int gx, int gy) => 2 * (gy * gw + gx); int V(int gx, int gy) => 2 * (gy * gw + gx) + 1;
        Span<double> v = stackalloc double[4];
        Span<int> ids = stackalloc int[4];
        Span<int> cross = stackalloc int[4];
        Span<bool> enter = stackalloc bool[4];
        for (var gy = 0; gy < gh - 1; gy++)
            for (var gx = 0; gx < gw - 1; gx++)
            {
                v[0] = F(gx, gy); v[1] = F(gx + 1, gy); v[2] = F(gx + 1, gy + 1); v[3] = F(gx, gy + 1);
                var bits =
                    (v[0] >= 0.5 ? 1 : 0) | (v[1] >= 0.5 ? 2 : 0) | (v[2] >= 0.5 ? 4 : 0) | (v[3] >= 0.5 ? 8 : 0);
                if (bits is 0 or 15) continue;
                ids[0] = H(gx, gy); ids[1] = V(gx + 1, gy); ids[2] = H(gx, gy + 1); ids[3] = V(gx, gy);
                var count = 0;
                for (var e = 0; e < 4; e++)
                {
                    bool a = v[e] >= 0.5, b = v[(e + 1) % 4] >= 0.5;
                    if (a != b) { cross[count] = ids[e]; enter[count] = !a; count++; }
                }
                var connected = count == 4 && (v[0] + v[1] + v[2] + v[3]) / 4 >= 0.5;
                for (var c = 0; c < count; c++)
                    if (enter[c]) next[cross[c]] = cross[connected ? (c + count - 1) % count : (c + 1) % count];
            }
        (double, double) Point(int id)
        {
            var cell = id >> 1; int gx = cell % gw, gy = cell / gw;
            if ((id & 1) == 0)
            {
                double a = F(gx, gy), b = F(gx + 1, gy);
                return (gx + (0.5 - a) / (b - a) - 0.5, gy - 0.5);
            }
            else { double a = F(gx, gy), b = F(gx, gy + 1); return (gx - 0.5, gy + (0.5 - a) / (b - a) - 0.5); }
        }
        for (var start = 0; start < next.Length; start++)
        {
            if (next[start] < 0) continue;
            var loop = new List<(double X, double Y)>();
            for (var id = start; next[id] >= 0;)
            {
                loop.Add(Point(id));
                var after = next[id]; next[id] = -1; id = after;
            }
            yield return loop;
        }
    }
}
