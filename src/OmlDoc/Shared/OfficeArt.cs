using System.IO.Compression;

namespace OmlDoc.Shared;

/// OfficeArt (MS-ODRAW) blip extraction shared by the legacy binary
/// formats: DOC picture data and the PPT Pictures stream. Only the picture
/// payloads are extracted; drawing geometry is out of scope.
public static class OfficeArt
{
    /// An extracted picture payload.
    public readonly record struct Blip(string MediaType, string Extension, byte[] Bytes);

    /// (verAndInstance, recType, body) of the OfficeArt record at off - the
    /// same 8-byte header the PPT record stream uses.
    internal static (ushort VerInst, ushort RecType, byte[] Body)? RecordAt(byte[] data, int off, int end)
    {
        if (off < 0 || off > end - 8 || end > data.Length) return null;
        ushort verInst = BitConverter.ToUInt16(data, off);
        ushort recType = BitConverter.ToUInt16(data, off + 2);
        uint len = BitConverter.ToUInt32(data, off + 4);
        if (len > (uint)(end - off - 8)) return null;
        int start = off + 8;
        return (verInst, recType, data[start..(start + (int)len)]);
    }

    /// Decode one blip record (recType 0xF01A-0xF01F). Metafile blips may be
    /// deflate-compressed; the output is bounded by the declared
    /// uncompressed size, capped at maxBytes.
    internal static Blip? DecodeBlip(ushort verInst, ushort recType, byte[] body, int maxBytes)
    {
        int instance = verInst >> 4;
        switch (recType)
        {
            // Bitmap blips: rgbUid1 (16), + rgbUid2 (16) for the doubled
            // instance, then the picture bytes, with one tag byte first.
            case 0xF01D or 0xF01E:
            {
                bool doubled = instance is 0x46B or 0x6E3 or 0x6E1;
                int start = (doubled ? 32 : 16) + 1;
                if (start > body.Length) return null;
                var (media, ext) = recType == 0xF01D ? ("image/jpeg", "jpg") : ("image/png", "png");
                return new Blip(media, ext, body[start..]);
            }
            // Metafile blips: rgbUid (16/32), then a 34-byte metafile header
            // (cbSize, bounds, ptSize, cbSave, compression, filter).
            case 0xF01A or 0xF01B:
            {
                bool doubled = instance is 0x3D5 or 0x217;
                int header = doubled ? 32 : 16;
                if (body.Length < header + 34) return null;
                uint cbSize = BitConverter.ToUInt32(body, header);
                byte compression = body[header + 32];
                var data = body[(header + 34)..];
                var (media, ext) = recType == 0xF01A ? ("image/emf", "emf") : ("image/wmf", "wmf");
                byte[] bytes;
                if (compression == 0x00)
                {
                    // 0x00 = deflate-compressed; 0xFE = uncompressed.
                    int limit = (int)Math.Min(cbSize, (uint)maxBytes);
                    if (Inflate(data, limit) is not { } inflated) return null;
                    bytes = inflated;
                }
                else
                {
                    bytes = data;
                }
                return new Blip(media, ext, bytes);
            }
            default:
                return null;
        }
    }

    private static byte[]? Inflate(byte[] data, int limit)
    {
        try
        {
            using var input = new MemoryStream(data);
            using var deflate = new DeflateStream(input, CompressionMode.Decompress);
            var output = new MemoryStream();
            var buffer = new byte[81920];
            int total = 0;
            while (total < limit)
            {
                int n = deflate.Read(buffer, 0, Math.Min(buffer.Length, limit - total));
                if (n == 0) break;
                output.Write(buffer, 0, n);
                total += n;
            }
            return output.ToArray();
        }
        catch (InvalidDataException)
        {
            return null;
        }
    }

    /// Find and decode the first blip in a run of OfficeArt records,
    /// descending into containers. Bounded traversal: record counts and
    /// nesting beyond any real drawing abort the search.
    public static Blip? FirstBlip(byte[] data, int maxBytes)
    {
        var stack = new List<(int Cursor, int End)> { (0, data.Length) };
        uint visited = 0;
        while (stack.Count > 0)
        {
            var (cursor, end) = stack[^1];
            if (cursor >= end)
            {
                stack.RemoveAt(stack.Count - 1);
                continue;
            }
            if (RecordAt(data, cursor, end) is not { } record)
            {
                stack.RemoveAt(stack.Count - 1);
                continue;
            }
            var (verInst, recType, body) = record;
            if (cursor > int.MaxValue - 8) return null;
            int bodyStart = cursor + 8;
            if (bodyStart > int.MaxValue - body.Length) return null;
            int bodyEnd = bodyStart + body.Length;
            stack[^1] = (bodyEnd, end);
            visited++;
            if (visited > 10_000 || stack.Count > 16) return null;
            if (DecodeBlip(verInst, recType, body, maxBytes) is { } blip) return blip;
            if (recType == 0xF007)
            {
                int innerStart = bodyStart + (FbseBlipOffset(body) ?? body.Length);
                if (innerStart < bodyEnd) stack.Add((innerStart, bodyEnd));
                continue;
            }
            if ((verInst & 0xF) == 0xF) stack.Add((bodyStart, bodyEnd));
        }
        return null;
    }

    /// Offset of the embedded blip record inside an FBSE (0xF007) body: the
    /// 36-byte header plus the entry's name.
    private static int? FbseBlipOffset(byte[] body) =>
        body.Length > 33 ? 36 + body[33] : null;

    /// Decode the blip embedded in an FBSE (0xF007) record body, if present.
    public static Blip? FbseBlip(byte[] body, int maxBytes)
    {
        if (FbseBlipOffset(body) is not { } offset) return null;
        if (RecordAt(body, offset, body.Length) is not { } record) return null;
        return DecodeBlip(record.VerInst, record.RecType, record.Body, maxBytes);
    }
}
