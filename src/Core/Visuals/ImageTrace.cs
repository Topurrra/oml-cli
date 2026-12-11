using System.Xml.Linq;
using SkiaSharp;

namespace OmlCli.Core.Visuals;

// Raster to vector tracing for logos and icons. Our own code (no Potrace or other GPL code):
//  1. palette: colours of flat areas, added one by one until every pixel is a palette colour or a mix of two
//     (anti-aliased edges are mixes, so they never become colours of their own), refined by k-means;
//  2. layers: one per colour, largest area first; each layer also reaches up to 2 pixels under the layers drawn after
//     it (not at their outer edges), so neighbouring colours overlap instead of meeting edge to edge and no gap shows;
//  3. contours: marching squares on each layer's soft coverage (alpha times colour weight), which places edges between
//     pixels from the anti-aliasing, so straight and round edges come out smooth instead of as stairs;
//  4. speckles under --min-area go, then corners are found by the turning angle and the parts between corners are
//     fitted with lines and cubic Béziers within --tolerance pixels (least squares with Newton reparametrization).
static partial class ImageTrace
{
    internal sealed record Options(
        int Colors, double? Tolerance, double? MinArea, int AlphaThreshold, bool TransparentBackground = false);
    internal sealed record Result(XDocument Svg, int Colors, int Paths, string? Note, string? RemovedBackground);

    const double ColorDistance = 36; // a pixel this close (RGB distance) to a palette colour or a mix of two is explained
    const double CornerDegrees = 55;

    internal static Result Trace(SKBitmap bitmap, Options o)
    {
        int w = bitmap.Width, h = bitmap.Height, n = w * h;
        var px = ImageIco.Pixels(bitmap, SKColorType.Rgba8888);
        int T = o.AlphaThreshold;
        var opaque = new bool[n]; var opaqueCount = 0;
        for (var i = 0; i < n; i++) if (opaque[i] = px[i * 4 + 3] >= T) opaqueCount++;
        if (opaqueCount == 0)
            throw new InvalidDataException(
                $"The image has no pixels with alpha {T} or more, so there is nothing to trace.");

        var flat = FlatPixels(px, opaque, w, h);
        // Distinct colours with counts; too many distinct colours (photos) fall back to 5-bit buckets.
        var (colors, flatCount, allCount, entryOf) = Histogram(px, opaque, flat, n, 0);
        if (colors.Count > 65536) (colors, flatCount, allCount, entryOf) = Histogram(px, opaque, flat, n, 3);
        var (palette, unexplained) = BuildPalette(o, colors, flatCount, allCount, opaqueCount);

        var notes = new List<string>();
        NotePhoto(notes, o, palette, colors, flatCount, opaqueCount, unexplained);
        NoteTranslucent(notes, px, w, h, T);

        var k = palette.Count;
        var explained = ExplainColors(colors, palette);
        var (order, removedBackground) = OrderLayers(o, w, h, palette, opaque, entryOf, explained.PointOf, notes);
        var rank = new int[k]; for (var r = 0; r < k; r++) rank[order[r]] = r;

        var minArea = o.MinArea ?? Math.Max(4, n / 50000.0);
        var root =
            new XElement(
                Ns + "svg",
                new XAttribute("viewBox", $"0 0 {w} {h}"),
                new XAttribute("width", w),
                new XAttribute("height", h));
        // Without anti-aliasing (every opaque pixel is a palette colour) outlines are pixel stairs: smooth them more
        // and allow a wider default tolerance, so straight edges come out straight.
        var softAlpha = false;
        for (var i = 0; i < n && !softAlpha; i++) softAlpha = px[i * 4 + 3] is > 0 and < 255;
        var hard = colors.Count <= k && !softAlpha;
        var tolerance = o.Tolerance ?? (hard ? 0.6 : 0.3);
        var paths =
            AddLayers(
                root,
                px,
                (w, h),
                T,
                entryOf,
                explained,
                rank,
                order,
                palette,
                removedBackground is not null,
                minArea,
                tolerance,
                hard);
        if (paths == 0)
            throw new InvalidDataException(
                removedBackground is not null ? "Only the background was found; nothing is left without it."
                : FormattableString.Invariant(
                    $"Every shape is smaller than --min-area ({minArea:0.##} square pixels), so nothing was traced. Lower --min-area."));
        return new(new XDocument(root), k, paths, notes.Count == 0 ? null : string.Join(" ", notes), removedBackground);
    }

    // Each palette colour as every distinct colour sees it: a mix of two with weight T for the second, or the colour
    // itself.
    sealed record Explained(int[] A, int[] B, double[] T, int[] PointOf);

    // Flat pixels: opaque and like all four neighbours. Anti-aliased edges are not flat.
    static bool[] FlatPixels(byte[] px, bool[] opaque, int w, int h)
    {
        var flat = new bool[w * h];
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var i = y * w + x; if (!opaque[i]) continue;
                bool Like(int j) =>
                    opaque[j]
                    && Math.Max(
                        Math.Abs(px[i * 4] - px[j * 4]),
                        Math.Max(Math.Abs(px[i * 4 + 1] - px[j * 4 + 1]), Math.Abs(px[i * 4 + 2] - px[j * 4 + 2])))
                            <= 8;
                flat[i] =
                    (x == 0 || Like(i - 1)) && (x == w - 1 || Like(i + 1)) && (y == 0 || Like(i - w))
                    && (y == h - 1 || Like(i + w));
            }
        return flat;
    }

    // Colours of flat areas, added one by one until every pixel is a palette colour or a mix of two; also the weight of
    // the pixels that no palette colour explains.
    static (List<double[]> palette, double unexplained) BuildPalette(
        Options o, List<double[]> colors, List<int> flatCount, List<int> allCount, int opaqueCount)
    {
        var flatTotal = flatCount.Sum();
        var max = o.Colors > 0 ? o.Colors : 16;
        var palette = new List<double[]>();
        double unexplained;
        while (true)
        {
            unexplained = 0;
            var buckets = new Dictionary<int, (double r, double g, double b, double mass)>();
            for (var e = 0; e < colors.Count; e++)
            {
                var c = colors[e];
                var point = palette.Count == 0 ? double.MaxValue : palette.Min(p => Dist(c, p));
                var mix = Math.Min(point, MixDistance(c, palette).dist);
                double mass =
                    (point > ColorDistance ? flatCount[e] : 0) + (mix > ColorDistance ? allCount[e] - flatCount[e] : 0);
                if (mass == 0) continue;
                unexplained += mass;
                var key = ((int)c[0] >> 4 << 8) | ((int)c[1] >> 4 << 4) | ((int)c[2] >> 4);
                var bucket = buckets.GetValueOrDefault(key);
                // Flat pixels count more: a colour of its own fills areas, a mix only lines edges.
                var weight = flatCount[e] * 4 + (allCount[e] - flatCount[e]);
                buckets[key] =
                    (
                        bucket.r + c[0] * weight,
                        bucket.g + c[1] * weight,
                        bucket.b + c[2] * weight,
                        bucket.mass + weight);
            }
            var enough =
                palette.Count > 0
                && (o.Colors > 0 ? palette.Count >= max : palette.Count >= max
                || unexplained <= Math.Max(8, opaqueCount * 0.002));
            if (enough || buckets.Count == 0) break;
            var best = buckets.Values.MaxBy(b => b.mass);
            palette.Add([best.r / best.mass, best.g / best.mass, best.b / best.mass]);
            KMeans(palette, colors, flatCount, allCount, flatTotal > 0);
        }
        return (palette, unexplained);
    }

    // Photos and gradients: interior (flat) pixels far from every palette colour, or almost no flat areas at all.
    static void NotePhoto(
        List<string> notes,
        Options o,
        List<double[]> palette,
        List<double[]> colors,
        List<int> flatCount,
        int opaqueCount,
        double unexplained)
    {
        double flatError = 0; var flatPixels = flatCount.Sum();
        for (var e = 0; e < colors.Count; e++) if (flatCount[e] > 0)
            flatError += flatCount[e] * palette.Min(p => Dist(colors[e], p));
        flatError = flatPixels == 0 ? 0 : flatError / flatPixels;
        var flatShare = (double)flatPixels / opaqueCount;
        if ((opaqueCount >= 4096 && flatShare < 0.25) || flatError > 6
            || (o.Colors == 0 && unexplained > opaqueCount * 0.02))
            notes.Add(
                "This looks like a photo or a gradient (smooth shading that flat colour areas cannot match). Tracing is meant for logos and icons; for photos use --mode embed.");
    }

    // Semi-transparent areas (shadows, glass) are not just the soft rim of a shape: alpha there is even, not changing.
    static void NoteTranslucent(List<string> notes, byte[] px, int w, int h, int alphaThreshold)
    {
        long visible = 0, translucent = 0;
        for (var y = 0; y < h; y++)
            for (var x = 0; x < w; x++)
            {
                var a = px[(y * w + x) * 4 + 3];
                if (a == 0) continue;
                visible++;
                if (a is < 16 or > 239) continue;
                bool Even(int j) => Math.Abs(px[j * 4 + 3] - a) <= 24;
                if ((x == 0 || Even(y * w + x - 1)) && (x == w - 1 || Even(y * w + x + 1))
                    && (y == 0 || Even((y - 1) * w + x)) && (y == h - 1 || Even((y + 1) * w + x))) translucent++;
            }
        if (translucent > Math.Max(64, visible * 0.05))
            notes.Add(
                FormattableString.Invariant(
                    $"{100.0 * translucent / visible:0.#}% of the visible area is semi-transparent (a shadow or a see-through shape). Tracing makes such areas solid (alpha {alphaThreshold} or more) or leaves them out; --alpha-threshold moves the line."));
    }

    // Each distinct colour: a palette colour (flat pixels), or a mix of two with weight t for the second.
    static Explained ExplainColors(List<double[]> colors, List<double[]> palette)
    {
        var k = palette.Count;
        var expA = new int[colors.Count];
        var expB = new int[colors.Count];
        var expT = new double[colors.Count];
        var pointOf = new int[colors.Count];
        for (var e = 0; e < colors.Count; e++)
        {
            var c = colors[e];
            pointOf[e] = Enumerable.Range(0, k).MinBy(p => Dist(c, palette[p]));
            var (dist, a, b, t) = MixDistance(c, palette);
            if (a >= 0 && dist + 4 < Dist(c, palette[pointOf[e]])) (expA[e], expB[e], expT[e]) = (a, b, t);
            else (expA[e], expB[e], expT[e]) = (pointOf[e], pointOf[e], 0);
        }
        return new(expA, expB, expT, pointOf);
    }

    // The palette indexes largest area first. With --transparent-bg the colour that fills at least half of the border
    // and touches all four edges is drawn first and then left out, so the logo stands on a transparent background.
    static (int[] order, string? removedBackground) OrderLayers(
        Options o,
        int w,
        int h,
        List<double[]> palette,
        bool[] opaque,
        int[] entryOf,
        int[] pointOf,
        List<string> notes)
    {
        var k = palette.Count;
        var area = new long[k];
        for (var i = 0; i < w * h; i++) if (opaque[i]) area[pointOf[entryOf[i]]]++;
        var order = Enumerable.Range(0, k).OrderByDescending(p => area[p]).ToArray();
        string? removedBackground = null;
        if (!o.TransparentBackground) return (order, removedBackground);
        var border = new long[k]; var edges = new int[k]; long borderPixels = 0;
        for (var side = 0; side < 4; side++)
        {
            var seen = new bool[k];
            var count = side < 2 ? w : h;
            for (var j = 0; j < count; j++)
            {
                var i = side switch { 0 => j, 1 => (h - 1) * w + j, 2 => j * w, _ => j * w + w - 1 };
                borderPixels++;
                if (!opaque[i]) continue;
                var label = pointOf[entryOf[i]]; border[label]++; seen[label] = true;
            }
            for (var p = 0; p < k; p++) if (seen[p]) edges[p]++;
        }
        var bg = Enumerable.Range(0, k).MaxBy(p => border[p]);
        if (border[bg] * 2 >= borderPixels && edges[bg] == 4 && k > 1)
        {
            order = [bg, .. order.Where(p => p != bg)];
            var c = palette[bg];
            removedBackground = $"#{(int)Math.Round(c[0]):x2}{(int)Math.Round(c[1]):x2}{(int)Math.Round(c[2]):x2}";
        }
        else
            notes.Add(
                "--transparent-bg: no colour fills at least half of the border on all four edges, so nothing was left out.");
        return (order, removedBackground);
    }

    // One path per colour, in layer order; returns how many were written.
    static int AddLayers(
        XElement root,
        byte[] px,
        (int w, int h) size,
        int T,
        int[] entryOf,
        Explained x,
        int[] rank,
        int[] order,
        List<double[]> palette,
        bool skipFirstLayer, double minArea, double tolerance, bool hard)
    {
        var (w, h) = size;
        int n = w * h, k = palette.Count;
        // Cover 0.5 at exactly the threshold alpha, which counts as opaque (contours take 0.5 as inside).
        var cover = new float[n];
        for (var i = 0; i < n; i++) cover[i] = Math.Min(1f, px[i * 4 + 3] / (2f * T));
        // Layer r covers its own pixels, and reaches under higher layers only where layers r and up cover a whole 3x3
        // neighbourhood, and only up to 2 pixels from its own pixels. Where a higher layer meets the background or a
        // lower layer, its anti-aliased edge then lies over what it really borders, never over a layer in between (a
        // halo), and a lower layer never grows shapes of its own inside a higher one (blobs in thin letters).
        var own = new float[n];
        var stack = new float[n];
        var under = new float[n];
        var near = new float[n];
        var field = new float[n];
        var paths = 0; var next = new int[2 * (w + 2) * (h + 2)];
        for (var r = 0; r < k; r++)
        {
            for (var i = 0; i < n; i++)
            {
                if (cover[i] == 0) { own[i] = stack[i] = 0; continue; }
                var e = entryOf[i];
                int la = rank[x.A[e]], lb = rank[x.B[e]];
                double mine = (la == r ? 1 - x.T[e] : 0) + (lb == r ? x.T[e] : 0), up =
                    (la >= r ? 1 - x.T[e] : 0) + (lb >= r ? x.T[e] : 0);
                own[i] = (float)(cover[i] * mine); stack[i] = (float)(cover[i] * up);
            }
            Erode(stack, under, field, w, h);
            Dilate(own, near, field, w, h);
            for (var i = 0; i < n; i++) field[i] = Math.Max(own[i], Math.Min(under[i], near[i]));
            var segs = new List<SvgPath.Seg>();
            foreach (var loop in Contours(field, w, h, next))
            {
                if (Math.Abs(Area(loop)) < minArea) continue;
                Fit(loop, tolerance, hard ? 4 : 2, segs);
            }
            if (segs.Count == 0 || (r == 0 && skipFirstLayer)) continue;
            var color = palette[order[r]];
            root.Add(
                new XElement(
                    Ns + "path",
                    new XAttribute(
                        "fill",
                        $"#{(int)Math.Round(color[0]):x2}{(int)Math.Round(color[1]):x2}{(int)Math.Round(color[2]):x2}"),
                new XAttribute("d", SvgPath.Write(segs, 3))));
            paths++;
        }
        return paths;
    }

    static readonly XNamespace Ns = "http://www.w3.org/2000/svg";

    static (List<double[]> colors, List<int> flat, List<int> all, int[] entryOf) Histogram(
        byte[] px, bool[] opaque, bool[] flat, int n, int shift)
    {
        var index = new Dictionary<int, int>();
        var colors = new List<double[]>();
        var flatCount = new List<int>();
        var allCount = new List<int>();
        var sums = new List<double[]>(); var entryOf = new int[n];
        for (var i = 0; i < n; i++)
        {
            if (px[i * 4 + 3] == 0) continue;
            var key = ((px[i * 4] >> shift) << 16) | ((px[i * 4 + 1] >> shift) << 8) | (px[i * 4 + 2] >> shift);
            if (!index.TryGetValue(key, out var e))
            {
                e = index[key] = colors.Count;
                colors.Add(new double[3]);
                sums.Add(new double[3]);
                flatCount.Add(0);
                allCount.Add(0);
            }
            entryOf[i] = e;
            if (!opaque[i]) continue;
            sums[e][0] += px[i * 4]; sums[e][1] += px[i * 4 + 1]; sums[e][2] += px[i * 4 + 2];
            allCount[e]++; if (flat[i]) flatCount[e]++;
        }
        // Entries seen only in pixels under the alpha threshold keep their bucket colour; they do not count.
        foreach (var (key, e) in index)
            colors[e] = allCount[e] > 0 ? [sums[e][0] / allCount[e], sums[e][1] / allCount[e], sums[e][2] / allCount[e]]
                : [(key >> 16 & 255) << shift, (key >> 8 & 255) << shift, (key & 255) << shift];
        return (colors, flatCount, allCount, entryOf);
    }

    static double Dist(double[] a, double[] b)
    {
        double dr = a[0] - b[0], dg = a[1] - b[1], db = a[2] - b[2];
        return Math.Sqrt(dr * dr + dg * dg + db * db);
    }

    // Distance from c to the nearest segment between two palette colours, and where on it c lies.
    static (double dist, int a, int b, double t) MixDistance(double[] c, List<double[]> palette)
    {
        (double dist, int a, int b, double t) best = (double.MaxValue, -1, -1, 0);
        for (var a = 0; a < palette.Count; a++)
            for (var b = a + 1; b < palette.Count; b++)
            {
                double[] pa = palette[a], pb = palette[b];
                double vx = pb[0] - pa[0], vy = pb[1] - pa[1], vz = pb[2] - pa[2], len = vx * vx + vy * vy + vz * vz;
                if (len == 0) continue;
                var t = Math.Clamp(((c[0] - pa[0]) * vx + (c[1] - pa[1]) * vy + (c[2] - pa[2]) * vz) / len, 0, 1);
                double dx = pa[0] + vx * t - c[0], dy = pa[1] + vy * t - c[1], dz = pa[2] + vz * t - c[2];
                var d = Math.Sqrt(dx * dx + dy * dy + dz * dz);
                if (d < best.dist) best = (d, a, b, t);
            }
        return best;
    }

    // Lloyd iterations over the flat colours (all colours when nothing is flat).
    static void KMeans(List<double[]> palette, List<double[]> colors, List<int> flat, List<int> all, bool useFlat)
    {
        for (var iteration = 0; iteration < 6; iteration++)
        {
            var sums = palette.Select(_ => new double[4]).ToArray();
            for (var e = 0; e < colors.Count; e++)
            {
                double weight = useFlat ? flat[e] : all[e];
                if (weight == 0) continue;
                var c = colors[e]; var best = 0; var bestD = double.MaxValue;
                for (var p = 0; p < palette.Count; p++)
                {
                    var d = Dist(c, palette[p]);
                    if (d < bestD) (best, bestD) = (p, d);
                }
                sums[best][0] += c[0] * weight;
                sums[best][1] += c[1] * weight;
                sums[best][2] += c[2] * weight;
                sums[best][3] += weight;
            }
            for (var p = 0; p < palette.Count; p++)
                if (sums[p][3] > 0)
                    palette[p] = [sums[p][0] / sums[p][3], sums[p][1] / sums[p][3], sums[p][2] / sums[p][3]];
        }
    }
}
