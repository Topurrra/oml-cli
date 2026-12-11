using System.Runtime.InteropServices;

namespace OmlCli.Qa;

// The pixel difference of `expect screenshot`: a port of pixelmatch (https://github.com/mapbox/pixelmatch, ISC licence,
// Copyright (c) 2019, Mapbox; the notice is in src/Qa/PIXELMATCH-NOTICE.md and THIRD-PARTY-NOTICES.md). Two pixels
// differ when their colour distance in YIQ space (the perceived difference, alpha blended onto white) is over a
// threshold; a pixel that looks like the anti-aliased edge of a shape in either image is not counted. threshold is 0 to
// 1, the default of Playwright and e2e is 0.2.
static class QaPixelMatch
{
    // 35215 is the largest possible YIQ distance.
    const double MaxDelta = 35215;

    // How many pixels differ. When diff is given (same size), it gets the picture of the difference: the first image
    // faded, differing pixels red, anti-aliased ones (not counted) yellow.
    public static int Count(QaImage a, QaImage b, double threshold, byte[]? diff = null)
    {
        if (a.Width != b.Width || a.Height != b.Height) throw new ArgumentException("the images differ in size");
        var width = a.Width;
        var one = a.Data;
        var two = b.Data;
        var maxDelta = MaxDelta * threshold * threshold;
        var words1 = MemoryMarshal.Cast<byte, uint>(one);
        var words2 = MemoryMarshal.Cast<byte, uint>(two);
        var count = 0;
        for (var i = 0; i < words1.Length; i++)
        {
            if (words1[i] == words2[i])
            {
                if (diff is not null) Gray(one, i * 4, diff);
                continue;
            }
            var pos = i * 4;
            var delta = ColorDelta(one, two, pos, pos, false);
            if (Math.Abs(delta) > maxDelta)
            {
                int x = i % width, y = i / width;
                if (Antialiased(one, x, y, width, a.Height, two) || Antialiased(two, x, y, width, a.Height, one))
                {
                    if (diff is not null) Paint(diff, pos, 255, 255, 0);
                }
                else
                {
                    if (diff is not null) Paint(diff, pos, 255, 0, 0);
                    count++;
                }
            }
            else if (diff is not null) Gray(one, pos, diff);
        }
        return count;
    }

    public static QaImage Diff(QaImage a, QaImage b, double threshold)
    {
        var data = new byte[a.Data.Length];
        Count(a, b, threshold, data);
        return new QaImage(a.Width, a.Height, data);
    }

    static void Paint(byte[] output, int pos, byte r, byte g, byte b) =>
        (output[pos], output[pos + 1], output[pos + 2], output[pos + 3]) = (r, g, b, 255);

    // An unchanged pixel as a faded grey (its brightness at 10% strength over white).
    static void Gray(byte[] img, int pos, byte[] output)
    {
        var y = Rgb2y(img[pos], img[pos + 1], img[pos + 2]);
        var value = (byte)Math.Clamp(255 + (y - 255) * (0.1 * img[pos + 3] / 255), 0, 255);
        Paint(output, pos, value, value, value);
    }

    // Is the pixel at x, y an anti-aliasing pixel in img (its neighbours go from darker to lighter, and the extremes
    // sit among equal pixels in one of the two images)?
    static bool Antialiased(byte[] img, int x1, int y1, int width, int height, byte[] img2)
    {
        int x0 = Math.Max(x1 - 1, 0), y0 = Math.Max(y1 - 1, 0), x2 = Math.Min(x1 + 1, width - 1),
            y2 = Math.Min(y1 + 1, height - 1);
        var pos = (y1 * width + x1) * 4;
        var zeroes = x1 == x0 || x1 == x2 || y1 == y0 || y1 == y2 ? 1 : 0;
        double min = 0, max = 0;
        int minX = 0, minY = 0, maxX = 0, maxY = 0;
        for (var x = x0; x <= x2; x++)
            for (var y = y0; y <= y2; y++)
            {
                if (x == x1 && y == y1) continue;
                var delta = ColorDelta(img, img, pos, (y * width + x) * 4, true);
                if (delta == 0)
                {
                    zeroes++;
                    if (zeroes > 2) return false;
                }
                else if (delta < min) { min = delta; minX = x; minY = y; }
                else if (delta > max) { max = delta; maxX = x; maxY = y; }
            }
        if (min == 0 || max == 0) return false;
        return HasManySiblings(img, minX, minY, width, height) && HasManySiblings(img, maxX, maxY, width, height)
            || HasManySiblings(img2, minX, minY, width, height) && HasManySiblings(img2, maxX, maxY, width, height);
    }

    // Three or more of the eight neighbours have exactly this pixel's colour.
    static bool HasManySiblings(byte[] img, int x1, int y1, int width, int height)
    {
        int x0 = Math.Max(x1 - 1, 0), y0 = Math.Max(y1 - 1, 0), x2 = Math.Min(x1 + 1, width - 1),
            y2 = Math.Min(y1 + 1, height - 1);
        var pos = (y1 * width + x1) * 4;
        var zeroes = x1 == x0 || x1 == x2 || y1 == y0 || y1 == y2 ? 1 : 0;
        for (var x = x0; x <= x2; x++)
            for (var y = y0; y <= y2; y++)
            {
                if (x == x1 && y == y1) continue;
                var pos2 = (y * width + x) * 4;
                if (img[pos] == img[pos2] && img[pos + 1] == img[pos2 + 1] && img[pos + 2] == img[pos2 + 2]
                    && img[pos + 3] == img[pos2 + 3]) zeroes++;
                if (zeroes > 2) return true;
            }
        return false;
    }

    // The colour distance of two pixels in YIQ space, alpha blended onto white; negative when the first is lighter.
    // yOnly: the brightness difference alone (the anti-aliasing test).
    static double ColorDelta(byte[] img1, byte[] img2, int k, int m, bool yOnly)
    {
        double r1 = img1[k], g1 = img1[k + 1], b1 = img1[k + 2], a1 = img1[k + 3];
        double r2 = img2[m], g2 = img2[m + 1], b2 = img2[m + 2], a2 = img2[m + 3];
        if (a1 == a2 && r1 == r2 && g1 == g2 && b1 == b2) return 0;
        if (a1 < 255) { a1 /= 255; r1 = Blend(r1, a1); g1 = Blend(g1, a1); b1 = Blend(b1, a1); }
        if (a2 < 255) { a2 /= 255; r2 = Blend(r2, a2); g2 = Blend(g2, a2); b2 = Blend(b2, a2); }
        var y = Rgb2y(r1, g1, b1) - Rgb2y(r2, g2, b2);
        if (yOnly) return y;
        var i = Rgb2i(r1, g1, b1) - Rgb2i(r2, g2, b2);
        var q = Rgb2q(r1, g1, b1) - Rgb2q(r2, g2, b2);
        var delta = 0.5053 * y * y + 0.299 * i * i + 0.1957 * q * q;
        return y > 0 ? -delta : delta;
    }

    static double Blend(double c, double a) => 255 + (c - 255) * a;
    static double Rgb2y(double r, double g, double b) => r * 0.29889531 + g * 0.58662247 + b * 0.11448223;
    static double Rgb2i(double r, double g, double b) => r * 0.59597799 - g * 0.27417610 - b * 0.32180189;
    static double Rgb2q(double r, double g, double b) => r * 0.21147017 - g * 0.52261711 + b * 0.31114694;
}
