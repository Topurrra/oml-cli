using System.IO.Compression;

namespace OmlSearch.Index;

/// <summary>
/// Codec of compressed stored bodies: raw Deflate from the framework (chosen over Brotli in S5b: the same size, and
/// +120 KB instead of +835 KB in the AOT exe; see RESULTS.md). Level Optimal: Fastest is 8% smaller than plain text,
/// Optimal and SmallestSize about 13%, with the same build time.
/// </summary>
internal static class BodyCodec
{
    private const CompressionLevel Level = CompressionLevel.Optimal;

    public static byte[] Compress(byte[] raw)
    {
        using var ms = new MemoryStream(raw.Length);
        using (var ds = new DeflateStream(ms, Level, leaveOpen: true))
        {
            ds.Write(raw);
        }

        return ms.ToArray();
    }

    /// <summary>
    /// Inflates exactly <paramref name="rawLen"/> bytes into <paramref name="dest"/>; false when the frame is damaged
    /// or the length is wrong.
    /// </summary>
    public static bool TryDecompress(ReadOnlySpan<byte> frame, byte[] dest, int rawLen)
    {
        try
        {
            using var input = new MemoryStream(frame.ToArray(), writable: false);
            using var ds = new DeflateStream(input, CompressionMode.Decompress);
            var total = 0;
            while (total < rawLen)
            {
                var n = ds.Read(dest, total, rawLen - total);
                if (n == 0) return false;
                total += n;
            }

            return ds.ReadByte() < 0;
        }
        catch (InvalidDataException)
        {
            return false;
        }
    }
}
