using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using OmlCli;
using OmlCli.Qa;

namespace ShotTests;

// unit           the PNG reader and writer (every filter type, RGB and RGBA, refusals) and the pixel compare
// decode <png>... PNGs a browser wrote (CDP): read, written again, read back the same
// bench           the time to compare two 1440x900 screenshots (median of 5)
public static class Program
{
    static readonly List<string> Failures = [];
    static void Is(bool ok, string what) { if (!ok) Failures.Add(what); }

    public static int Main(string[] args)
    {
        switch (args.FirstOrDefault())
        {
            case "unit": Unit(); break;
            case "decode": foreach (var f in args.Skip(1)) DecodeFile(f); break;
            case "bench": Bench(); return 0;
            default: Console.Error.WriteLine("unit | decode <png>... | bench"); return 2;
        }
        foreach (var f in Failures) Console.Error.WriteLine("FAIL " + f);
        if (Failures.Count == 0) Console.WriteLine("ok");
        return Failures.Count == 0 ? 0 : 1;
    }

    // Rows of noise with runs of one colour, so that every filter type has something to do; alpha: not opaque.
    static QaImage Sample(int width, int height, bool alpha, int seed)
    {
        var random = new Random(seed);
        var data = new byte[width * height * 4];
        for (var y = 0; y < height; y++)
            for (var x = 0; x < width; x++)
            {
                var o = (y * width + x) * 4;
                var gradient = (x * 7 + y * 3) % 256;
                data[o] = (byte)(random.Next(4) == 0 ? random.Next(256) : gradient);
                data[o + 1] = (byte)(y * 255 / Math.Max(1, height - 1));
                data[o + 2] = (byte)(x < width / 2 ? 20 : 220);
                data[o + 3] = alpha ? (byte)random.Next(256) : (byte)255;
            }
        return new QaImage(width, height, data);
    }

    // The filter type of every row of an encoded PNG.
    static List<int> Filters(byte[] png, int bytesPerPixel)
    {
        var (width, height) = ScreenshotSize.PngSize(png);
        var idat = new MemoryStream();
        for (var at = 8; at + 12 <= png.Length;)
        {
            var length = BinaryPrimitives.ReadInt32BigEndian(png.AsSpan(at));
            if (png.AsSpan(at + 4, 4).SequenceEqual("IDAT"u8)) idat.Write(png, at + 8, length);
            at += 12 + length;
        }
        idat.Position = 0;
        var stride = width * bytesPerPixel;
        var raw = new byte[(stride + 1) * height];
        using (var z = new ZLibStream(idat, CompressionMode.Decompress)) z.ReadExactly(raw);
        return [.. Enumerable.Range(0, height).Select(y => (int)raw[y * (stride + 1)])];
    }

    static void Unit()
    {
        foreach (var alpha in new[] { false, true })
        {
            var image = Sample(37, 23, alpha, 7);
            foreach (var filter in new[] { 0, 1, 2, 3, 4, 5 })
            {
                var label = $"{(alpha ? "RGBA" : "RGB")} filter {filter}";
                var png = ScreenshotSize.Encode(image.Data, image.Width, image.Height, filter, alpha);
                var filters = Filters(png, alpha ? 4 : 3);
                if (filter <= 4) Is(filters.All(f => f == filter), $"{label}: rows are not all filter {filter}: {string.Join(",", filters.Distinct())}");
                else Is(filters.Distinct().Count() >= 2, $"{label}: adaptive filtering used one filter only ({string.Join(",", filters.Distinct())})");
                Is(png[25] == (alpha ? 6 : 2), $"{label}: colour type {png[25]}");
                try
                {
                    var back = QaPng.Decode(png);
                    Is(back.Width == 37 && back.Height == 23, $"{label}: read back as {back.Width}x{back.Height}");
                    Is(back.Data.SequenceEqual(image.Data), $"{label}: the pixels read back are not the ones written");
                }
                catch (Exception e) { Failures.Add($"{label}: {e.Message}"); }
            }
        }
        // QaPng.Encode: RGB for opaque pixels, RGBA otherwise, and the same pixels back.
        foreach (var alpha in new[] { false, true })
        {
            var image = Sample(64, 40, alpha, 3);
            var png = QaPng.Encode(image);
            Is(png[25] == (alpha ? 6 : 2), $"QaPng.Encode of {(alpha ? "translucent" : "opaque")} pixels wrote colour type {png[25]}");
            Is(QaPng.Decode(png).Data.SequenceEqual(image.Data), $"QaPng.Encode {(alpha ? "RGBA" : "RGB")} round trip");
        }
        // The default of the shared encoder is what it always was: RGB, filter 0.
        var plain = Sample(8, 4, false, 1);
        Is(Filters(ScreenshotSize.Encode(plain.Data, 8, 4), 3).All(f => f == 0), "the default encode is not filter 0");

        // What is refused, with a reason that names the problem.
        Refuses(new byte[40], "not a PNG");
        Refuses([], "not a PNG");
        var good = ScreenshotSize.Encode(plain.Data, 8, 4);
        var sixteen = (byte[])good.Clone(); sixteen[24] = 16;
        Refuses(sixteen, "bit depth 16");
        var palette = (byte[])good.Clone(); palette[25] = 3;
        Refuses(palette, "colour type 3");
        var gray = (byte[])good.Clone(); gray[25] = 0;
        Refuses(gray, "colour type 0");
        var interlaced = (byte[])good.Clone(); interlaced[28] = 1;
        Refuses(interlaced, "interlaced");
        Refuses(good[..(good.Length - 30)], "damaged or cut short");

        // The pixel compare.
        var a = Sample(30, 20, false, 5);
        Is(QaPixelMatch.Count(a, a, 0.2) == 0, "an image differs from itself");
        var b = new QaImage(30, 20, (byte[])a.Data.Clone());
        b.Data[(5 * 30 + 6) * 4] ^= 0xFF; b.Data[(5 * 30 + 6) * 4 + 1] ^= 0xFF; b.Data[(5 * 30 + 6) * 4 + 2] ^= 0xFF;
        Is(QaPixelMatch.Count(a, b, 0.2) >= 1, "an inverted pixel is not a difference");
        var diff = QaPixelMatch.Diff(a, b, 0.2);
        Is(diff.Width == 30 && diff.Height == 20 && diff.Data.Length == 30 * 20 * 4, "the diff image has another size");
        Is(diff.Data[(5 * 30 + 6) * 4] == 255 && diff.Data[(5 * 30 + 6) * 4 + 1] == 0 && diff.Data[(5 * 30 + 6) * 4 + 2] == 0, "the differing pixel is not red in the diff image");
        Is(QaPng.Decode(QaPng.Encode(diff)).Data.SequenceEqual(diff.Data), "the diff image does not survive a PNG round trip");
        // Solid squares: the count is the area, a small colour change passes at 0.2 and fails at 0.
        QaImage Solid(int r, int g, int bl, int square)
        {
            var d = new byte[40 * 40 * 4];
            for (var i = 0; i < 1600; i++) (d[i * 4], d[i * 4 + 1], d[i * 4 + 2], d[i * 4 + 3]) = (255, 255, 255, 255);
            for (var y = 10; y < 10 + square; y++)
                for (var x = 10; x < 10 + square; x++) { var o = (y * 40 + x) * 4; (d[o], d[o + 1], d[o + 2]) = ((byte)r, (byte)g, (byte)bl); }
            return new QaImage(40, 40, d);
        }
        Is(QaPixelMatch.Count(Solid(0x33, 0x66, 0x99, 10), Solid(0x33, 0x66, 0x99, 8), 0.2) == 100 - 64, "a square 10 wide against one 8 wide should differ in 36 pixels");
        Is(QaPixelMatch.Count(Solid(0x33, 0x66, 0x99, 10), Solid(0x33, 0x66, 0x9A, 10), 0.2) == 0, "one step of blue differs at threshold 0.2");
        Is(QaPixelMatch.Count(Solid(0x33, 0x66, 0x99, 10), Solid(0x33, 0x66, 0x9A, 10), 0) == 100, "one step of blue does not differ at threshold 0");
        // An anti-aliased column between black and white is not counted, whatever grey it is.
        QaImage Edge(byte grey)
        {
            var d = new byte[5 * 5 * 4];
            for (var y = 0; y < 5; y++)
                for (var x = 0; x < 5; x++) { var v = x < 2 ? (byte)0 : x == 2 ? grey : (byte)255; var o = (y * 5 + x) * 4; (d[o], d[o + 1], d[o + 2], d[o + 3]) = (v, v, v, 255); }
            return new QaImage(5, 5, d);
        }
        Is(QaPixelMatch.Count(Edge(128), Edge(90), 0.2) == 0, "the grey column of an anti-aliased edge was counted");
        Throws(() => QaPixelMatch.Count(a, Sample(31, 20, false, 5), 0.2), "images of two sizes are compared");

        // Masks: a box painted over, clipped to the image, the original untouched.
        var painted = QaPng.Fill(a, [(2.4, 3.6, 5, 4), (28, 18, 10, 10)], (255, 0, 255));
        Is(painted.Data[(4 * 30 + 2) * 4] == 255 && painted.Data[(4 * 30 + 2) * 4 + 1] == 0 && painted.Data[(4 * 30 + 2) * 4 + 2] == 255, "the mask did not paint inside its box");
        Is(painted.Data[(4 * 30 + 1) * 4 + 1] == a.Data[(4 * 30 + 1) * 4 + 1], "the mask painted outside its box");
        Is(painted.Data[(19 * 30 + 29) * 4] == 255 && painted.Data[(19 * 30 + 29) * 4 + 1] == 0, "the mask was not clipped at the image's corner");
        Is(a.Data.SequenceEqual(Sample(30, 20, false, 5).Data), "painting a mask changed the image it was given");
    }

    static void Refuses(byte[] png, string expected)
    {
        try { QaPng.Decode(png); Failures.Add($"a PNG that should be refused ({expected}) was read"); }
        catch (InvalidDataException e) { Is(e.Message.Contains(expected), $"the refusal for ({expected}) says: {e.Message}"); }
        catch (Exception e) { Failures.Add($"({expected}) threw {e.GetType().Name}: {e.Message}"); }
    }

    static void Throws(Action action, string what)
    {
        try { action(); Failures.Add(what); } catch (ArgumentException) { }
    }

    static void DecodeFile(string file)
    {
        var png = File.ReadAllBytes(file);
        try
        {
            var image = QaPng.Decode(png);
            Is(image.Width > 0 && image.Height > 0, $"{file}: no size");
            var again = QaPng.Decode(QaPng.Encode(image));
            Is(again.Width == image.Width && again.Data.SequenceEqual(image.Data), $"{file}: written again, it reads back different");
            Is(QaPixelMatch.Count(image, again, 0.2) == 0, $"{file}: differs from its own copy");
            Console.WriteLine($"decoded {Path.GetFileName(file)}: {image.Width}x{image.Height}, colour type {png[25]}, filters {string.Join(",", Filters(png, png[25] == 6 ? 4 : 3).Distinct().Order())}");
        }
        catch (Exception e) { Failures.Add($"{file}: {e.Message}"); }
    }

    // A page-like 1440x900 image (white, boxes, stripes, text-like noise) and a copy with some rectangles changed.
    static void Bench()
    {
        var random = new Random(11);
        const int w = 1440, h = 900;
        var one = new byte[w * h * 4];
        for (var i = 0; i < w * h; i++) (one[i * 4], one[i * 4 + 1], one[i * 4 + 2], one[i * 4 + 3]) = (255, 255, 255, 255);
        for (var k = 0; k < 120; k++)
        {
            int x0 = random.Next(w - 200), y0 = random.Next(h - 40), bw = 20 + random.Next(180), bh = 8 + random.Next(30);
            byte r = (byte)random.Next(256), g = (byte)random.Next(256), b = (byte)random.Next(256);
            for (var y = y0; y < y0 + bh; y++)
                for (var x = x0; x < x0 + bw; x++)
                {
                    var o = (y * w + x) * 4;
                    var text = (x + y) % 5 == 0 ? 40 : 0;
                    (one[o], one[o + 1], one[o + 2]) = ((byte)Math.Max(0, r - text), (byte)Math.Max(0, g - text), (byte)Math.Max(0, b - text));
                }
        }
        var two = (byte[])one.Clone();
        for (var k = 0; k < 12; k++)
        {
            int x0 = random.Next(w - 100), y0 = random.Next(h - 30);
            for (var y = y0; y < y0 + 20; y++)
                for (var x = x0; x < x0 + 90; x++) { var o = (y * w + x) * 4; two[o] = (byte)(255 - two[o]); }
        }
        var imageOne = new QaImage(w, h, one);
        var imageTwo = new QaImage(w, h, two);
        var same = new QaImage(w, h, (byte[])one.Clone());
        var pngOne = QaPng.Encode(imageOne);
        double Median(Func<object?> run)
        {
            var times = new List<double>();
            run();   // warm up
            for (var i = 0; i < 5; i++) { var t = Stopwatch.StartNew(); run(); times.Add(t.Elapsed.TotalMilliseconds); }
            times.Sort();
            return times[2];
        }
        int diffPixels = 0;
        Console.WriteLine($"1440x900 PNG: {pngOne.Length} bytes (RGB, adaptive filters, deflate optimal)");
        Console.WriteLine($"decode:                 {Median(() => QaPng.Decode(pngOne)):F1} ms");
        Console.WriteLine($"compare identical:      {Median(() => QaPixelMatch.Count(imageOne, same, 0.2)):F1} ms");
        Console.WriteLine($"compare with changes:   {Median(() => diffPixels = QaPixelMatch.Count(imageOne, imageTwo, 0.2)):F1} ms ({diffPixels} pixels differ)");
        Console.WriteLine($"diff image:             {Median(() => QaPixelMatch.Diff(imageOne, imageTwo, 0.2)):F1} ms");
        Console.WriteLine($"encode (baseline/diff): {Median(() => QaPng.Encode(imageOne)):F1} ms");
        var pngTwo = QaPng.Encode(imageTwo);
        Console.WriteLine($"two PNGs, decode both and compare (with changes): {Median(() => QaPixelMatch.Count(QaPng.Decode(pngOne), QaPng.Decode(pngTwo), 0.2)):F1} ms");
        // The worst case: every pixel differs, so every pixel pays the colour distance and the anti-aliasing test.
        var noiseOne = new byte[w * h * 4];
        var noiseTwo = new byte[w * h * 4];
        random.NextBytes(noiseOne); random.NextBytes(noiseTwo);
        for (var i = 3; i < noiseOne.Length; i += 4) (noiseOne[i], noiseTwo[i]) = (255, 255);
        var n1 = new QaImage(w, h, noiseOne); var n2 = new QaImage(w, h, noiseTwo);
        Console.WriteLine($"compare, every pixel differs (noise): {Median(() => QaPixelMatch.Count(n1, n2, 0.2)):F1} ms");
    }
}
