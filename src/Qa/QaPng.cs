using System.IO.Compression;

namespace OmlCli.Qa;

// RGBA pixels of a screenshot, rows top to bottom, 4 bytes a pixel.
sealed class QaImage(int width, int height, byte[] data)
{
    public int Width { get; } = width;
    public int Height { get; } = height;
    public byte[] Data { get; } = data;
}

// The PNG side of `expect screenshot`, with no image library: the reading and writing are ScreenshotSize's
// (System.IO.Compression only), with a plain reason when a file is one it does not read. A browser writes 8-bit RGB or
// RGBA, non-interlaced, which is what is read; a baseline is written the same way (RGB when every pixel is opaque, else
// RGBA), each row with the filter that compresses it best.
static class QaPng
{
    const long MaxPixels = 100_000_000;

    public static QaImage Decode(byte[] png)
    {
        if (png.Length < 33
            || !png.AsSpan(0, 8).SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A })
            || !png.AsSpan(12, 4).SequenceEqual("IHDR"u8))
            throw new InvalidDataException("it is not a PNG file");
        var (width, height) = ScreenshotSize.PngSize(png);
        if (width <= 0 || height <= 0 || (long)width * height > MaxPixels)
            throw new InvalidDataException($"its size, {width}x{height}, is not one this reader takes");
        if (png[24] != 8 || png[25] is not (2 or 6) || png[28] != 0)
            throw new InvalidDataException(
                $"it is a PNG of {(png[28] != 0 ? "interlaced " : "")}colour type {png[25]} and bit depth {png[24]}; only 8-bit RGB and RGBA without interlacing are read (what browsers write)");
        return ScreenshotSize.Decode(png) is { } rgba ? new QaImage(width, height, rgba)
            : throw new InvalidDataException("its pixel data is damaged or cut short");
    }

    public static byte[] Encode(QaImage image)
    {
        var opaque = true;
        for (var i = 3; i < image.Data.Length && opaque; i += 4) opaque = image.Data[i] == 255;
        return ScreenshotSize.Encode(image.Data, image.Width, image.Height, filter: 5, alpha: !opaque,
            level: CompressionLevel.Optimal);
    }

    // A copy with each box (x, y, width, height in pixels of this image, clipped to it) painted opaque in the colour.
    public static QaImage Fill(QaImage image, IEnumerable<(double X, double Y, double Width, double Height)> boxes,
        (byte R, byte G, byte B) color)
    {
        var data = (byte[])image.Data.Clone();
        foreach (var box in boxes)
        {
            int x0 = Math.Max(0, (int)Math.Round(box.X)), y0 = Math.Max(0, (int)Math.Round(box.Y));
            int x1 = Math.Min(image.Width, (int)Math.Round(box.X + box.Width)),
                y1 = Math.Min(image.Height, (int)Math.Round(box.Y + box.Height));
            for (var y = y0; y < y1; y++)
                for (var x = x0; x < x1; x++)
                {
                    var o = (y * image.Width + x) * 4;
                    (data[o], data[o + 1], data[o + 2], data[o + 3]) = (color.R, color.G, color.B, 255);
                }
        }
        return new QaImage(image.Width, image.Height, data);
    }
}
