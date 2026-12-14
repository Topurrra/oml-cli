using System.Buffers;
using System.IO.Compression;
using OmlDoc.Package;

namespace OmlDoc.Formats.Pdf;

/// Bounded PDF stream filter pipeline (FlateDecode, ASCIIHex, ASCII85, LZW,
/// RunLengthDecode, plus TIFF/PNG predictors) enforcing Limits.MaxEntryBytes
/// and a shared per-document MaxTotalBytes budget.
internal static class PdfFilters
{
    public static byte[] Decode(
        PdfStreamData stream,
        PdfDocument doc,
        Func<PdfObj?, PdfObj?>? resolve = null) => DecodeCore(stream, doc, resolve, skipLast: 0);

    /// The stream's filter names, in order (empty when unfiltered).
    internal static List<string> FilterNames(PdfStreamData stream, Func<PdfObj?, PdfObj?>? resolve)
    {
        var filters = new List<string>(2);
        if (!stream.Dict.TryGetValue("Filter", out var filterObj)) return filters;
        filterObj = resolve?.Invoke(filterObj) ?? filterObj;
        if (filterObj.AsName() is { } single) filters.Add(single);
        else if (filterObj.Kind == PdfKind.Array)
        {
            foreach (var item in filterObj.ArrayVal)
            {
                var resolved = resolve?.Invoke(item) ?? item;
                if (resolved.AsName() is { } name) filters.Add(name);
            }
        }
        return filters;
    }

    /// Decode every filter except the last one (F5 image seam): what remains is exactly what the
    /// final codec expects - for DCTDecode the JPEG file itself, for CCITTFaxDecode the fax data.
    internal static byte[] DecodeExceptLast(
        PdfStreamData stream,
        PdfDocument doc,
        Func<PdfObj?, PdfObj?>? resolve) => DecodeCore(stream, doc, resolve, skipLast: 1);

    private static byte[] DecodeCore(
        PdfStreamData stream,
        PdfDocument doc,
        Func<PdfObj?, PdfObj?>? resolve,
        int skipLast)
    {
        var raw = stream.Source.AsSpan(stream.Offset, stream.Length);
        if (!stream.Dict.TryGetValue("Filter", out var filterObj))
            return raw.ToArray();

        filterObj = resolve?.Invoke(filterObj) ?? filterObj;
        var filters = FilterNames(stream, resolve);
        if (filters.Count == 0) return raw.ToArray();

        var parmsList = new List<PdfObj?>(filters.Count);
        if (stream.Dict.TryGetValue("DecodeParms", out var dpObj))
        {
            dpObj = resolve?.Invoke(dpObj) ?? dpObj;
            if (dpObj.Kind == PdfKind.Array)
            {
                foreach (var p in dpObj.ArrayVal) parmsList.Add(resolve?.Invoke(p) ?? p);
            }
            else
            {
                parmsList.Add(dpObj);
            }
        }

        int count = Math.Max(0, filters.Count - skipLast);
        byte[] current = raw.ToArray();
        for (int i = 0; i < count; i++)
        {
            var parms = i < parmsList.Count ? parmsList[i] : null;
            current = ApplyFilter(filters[i], current, parms, doc, resolve);
        }
        return current;
    }

    private static byte[] ApplyFilter(
        string name, byte[] input, PdfObj? parms, PdfDocument doc, Func<PdfObj?, PdfObj?>? resolve)
    {
        byte[] decoded = name switch
        {
            "FlateDecode" or "Fl" => FlateDecode(input, doc),
            "ASCIIHexDecode" or "AHx" => AsciiHexDecode(input),
            "ASCII85Decode" or "A85" => Ascii85Decode(input),
            "RunLengthDecode" or "RL" => RunLengthDecode(input, doc),
            "LZWDecode" or "LZW" => LzwDecode(input, parms, doc, resolve),
            "DCTDecode" or "DCT" or "JPXDecode" or "CCITTFaxDecode" or "CCF" or "JBIG2Decode" => [],
            _ => throw ConvertException.Malformed($"unsupported PDF filter /{name}"),
        };

        if (parms?.AsDict() is { } dp && dp.TryGetValue("Predictor", out var predObj))
        {
            int predictor = (int)((resolve?.Invoke(predObj) ?? predObj).AsInt() ?? 1);
            if (predictor > 1)
            {
                int colors = Math.Clamp(
                    (int)((resolve?.Invoke(dp.GetValueOrDefault("Colors"))
                        ?? dp.GetValueOrDefault("Colors"))?.AsInt() ?? 1),
                    1, 64);
                int bpc = Math.Clamp(
                    (int)((resolve?.Invoke(dp.GetValueOrDefault("BitsPerComponent"))
                        ?? dp.GetValueOrDefault("BitsPerComponent"))?.AsInt() ?? 8),
                    1, 16);
                int cols = Math.Clamp(
                    (int)((resolve?.Invoke(dp.GetValueOrDefault("Columns"))
                        ?? dp.GetValueOrDefault("Columns"))?.AsInt() ?? 1),
                    1, 1_000_000);
                decoded = ApplyPredictor(decoded, predictor, colors, bpc, cols);
            }
        }
        return decoded;
    }

    private static byte[] FlateDecode(byte[] input, PdfDocument doc)
    {
        try
        {
            using var ms = new MemoryStream(input, writable: false);
            using var zlib = new ZLibStream(ms, CompressionMode.Decompress);
            return ReadBounded(zlib, input.Length, doc);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            // Fallback for PDF producers that emit raw deflate without zlib wrapper.
            try
            {
                int skip = input.Length >= 2 && (input[0] & 0x0F) == 8 ? 2 : 0;
                using var ms = new MemoryStream(input, skip, input.Length - skip, writable: false);
                using var def = new DeflateStream(ms, CompressionMode.Decompress);
                return ReadBounded(def, input.Length, doc);
            }
            catch (Exception inner) when (inner is InvalidDataException or IOException)
            {
                throw ConvertException.Malformed($"corrupt FlateDecode stream: {inner.Message}");
            }
        }
    }

    private static byte[] ReadBounded(Stream stream, int initialHint, PdfDocument doc)
    {
        ulong remaining = doc.RemainingBudget();
        ulong cap = Math.Min(Limits.MaxEntryBytes, remaining);
        ulong capPlusOne = cap + 1;

        var output = new MemoryStream(Math.Clamp(initialHint * 2, 256, 4 * 1024 * 1024));
        byte[] buf = ArrayPool<byte>.Shared.Rent(16384);
        ulong read = 0;
        try
        {
            while (read < capPlusOne)
            {
                int want = (int)Math.Min((ulong)buf.Length, capPlusOne - read);
                int n = stream.Read(buf, 0, want);
                if (n == 0) break;
                output.Write(buf, 0, n);
                read += (ulong)n;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }

        if (read > cap)
        {
            throw remaining < Limits.MaxEntryBytes
                ? ConvertException.ResourceLimit("max_total_bytes", "PDF decompressed streams exceed archive total cap")
                : ConvertException.ResourceLimit("max_entry_bytes", "PDF stream exceeds decompressed entry cap");
        }

        doc.ChargeDecompressed(read);
        return output.ToArray();
    }

    private static byte[] AsciiHexDecode(byte[] input)
    {
        var outBytes = new List<byte>(input.Length / 2);
        int high = -1;
        foreach (byte b in input)
        {
            if (b == (byte)'>') break;
            if (PdfLexer.TryHex(b, out int d))
            {
                if (high < 0) high = d;
                else { outBytes.Add((byte)((high << 4) | d)); high = -1; }
            }
        }
        if (high >= 0) outBytes.Add((byte)(high << 4));
        return outBytes.ToArray();
    }

    private static byte[] Ascii85Decode(byte[] input)
    {
        var outBytes = new List<byte>(input.Length);
        uint tuple = 0;
        int count = 0;
        for (int i = 0; i < input.Length; i++)
        {
            byte b = input[i];
            if (b == (byte)'~' && i + 1 < input.Length && input[i + 1] == (byte)'>') break;
            if (PdfLexer.IsWs(b)) continue;
            if (b == (byte)'z' && count == 0)
            {
                outBytes.Add(0); outBytes.Add(0); outBytes.Add(0); outBytes.Add(0);
                continue;
            }
            if (b is < (byte)'!' or > (byte)'u') continue;
            tuple = tuple * 85 + (uint)(b - (byte)'!');
            count++;
            if (count == 5)
            {
                outBytes.Add((byte)(tuple >> 24));
                outBytes.Add((byte)(tuple >> 16));
                outBytes.Add((byte)(tuple >> 8));
                outBytes.Add((byte)tuple);
                tuple = 0;
                count = 0;
            }
        }
        if (count > 1)
        {
            for (int k = count; k < 5; k++) tuple = tuple * 85 + 84;
            for (int k = 0; k < count - 1; k++)
                outBytes.Add((byte)(tuple >> (24 - k * 8)));
        }
        return outBytes.ToArray();
    }

    private static byte[] RunLengthDecode(byte[] input, PdfDocument doc)
    {
        var outBytes = new List<byte>(input.Length);
        int i = 0;
        while (i < input.Length)
        {
            byte len = input[i++];
            if (len == 128) break;
            if (len < 128)
            {
                int count = len + 1;
                if (i + count > input.Length) count = input.Length - i;
                for (int k = 0; k < count; k++) outBytes.Add(input[i++]);
            }
            else
            {
                if (i >= input.Length) break;
                byte val = input[i++];
                int count = 257 - len;
                for (int k = 0; k < count; k++) outBytes.Add(val);
            }
            if ((ulong)outBytes.Count > Limits.MaxEntryBytes)
                throw ConvertException.ResourceLimit("max_entry_bytes", "RunLengthDecode exceeds cap");
        }
        doc.ChargeDecompressed((ulong)outBytes.Count);
        return outBytes.ToArray();
    }

    private static byte[] LzwDecode(byte[] input, PdfObj? parms, PdfDocument doc, Func<PdfObj?, PdfObj?>? resolve)
    {
        int earlyChange = 1;
        if (parms?.AsDict() is { } dp && dp.TryGetValue("EarlyChange", out var ec))
            earlyChange = (int)((resolve?.Invoke(ec) ?? ec).AsInt() ?? 1);

        var output = new List<byte>(input.Length * 2);
        var table = new List<byte[]>(4096);
        void ResetTable()
        {
            table.Clear();
            for (int c = 0; c < 256; c++) table.Add([(byte)c]);
            table.Add([]); // 256 Clear
            table.Add([]); // 257 EOD
        }

        ResetTable();
        int codeSize = 9;
        int bitPos = 0;
        int totalBits = input.Length * 8;

        int ReadCode()
        {
            if (bitPos + codeSize > totalBits) return 257;
            int val = 0;
            for (int k = 0; k < codeSize; k++)
            {
                int bIdx = bitPos >> 3;
                int bit = 7 - (bitPos & 7);
                val = (val << 1) | ((input[bIdx] >> bit) & 1);
                bitPos++;
            }
            return val;
        }

        byte[]? prev = null;
        while (true)
        {
            int code = ReadCode();
            if (code == 257) break;
            if (code == 256)
            {
                ResetTable();
                codeSize = 9;
                prev = null;
                continue;
            }
            byte[] entry;
            if (code < table.Count)
            {
                entry = table[code];
            }
            else if (code == table.Count && prev is not null)
            {
                entry = new byte[prev.Length + 1];
                Buffer.BlockCopy(prev, 0, entry, 0, prev.Length);
                entry[prev.Length] = prev[0];
            }
            else
            {
                break;
            }

            output.AddRange(entry);
            if ((ulong)output.Count > Limits.MaxEntryBytes)
                throw ConvertException.ResourceLimit("max_entry_bytes", "LZWDecode exceeds cap");

            if (prev is not null && table.Count < 4096)
            {
                var nextEntry = new byte[prev.Length + 1];
                Buffer.BlockCopy(prev, 0, nextEntry, 0, prev.Length);
                nextEntry[prev.Length] = entry[0];
                table.Add(nextEntry);

                int nextLimit = (1 << codeSize) - earlyChange;
                if (table.Count >= nextLimit && codeSize < 12) codeSize++;
            }
            prev = entry;
        }

        doc.ChargeDecompressed((ulong)output.Count);
        return output.ToArray();
    }

    private static byte[] ApplyPredictor(byte[] data, int predictor, int colors, int bpc, int cols)
    {
        int bpp = Math.Max(1, (colors * bpc + 7) / 8);
        int rowBytes = Math.Max(1, (cols * colors * bpc + 7) / 8);

        if (predictor == 2)
        {
            var output = (byte[])data.Clone();
            for (int rowStart = 0; rowStart < output.Length; rowStart += rowBytes)
            {
                int rowEnd = Math.Min(output.Length, rowStart + rowBytes);
                for (int i = rowStart + bpp; i < rowEnd; i++)
                    output[i] = unchecked((byte)(output[i] + output[i - bpp]));
            }
            return output;
        }

        if (predictor is >= 10 and <= 15)
        {
            int stride = rowBytes + 1;
            int rows = data.Length / stride;
            var output = new byte[rows * rowBytes];
            for (int r = 0; r < rows; r++)
            {
                int src = r * stride;
                byte algo = data[src++];
                int dst = r * rowBytes;
                int prevDst = (r - 1) * rowBytes;

                for (int c = 0; c < rowBytes; c++)
                {
                    byte raw = data[src + c];
                    byte left = c >= bpp ? output[dst + c - bpp] : (byte)0;
                    byte up = r > 0 ? output[prevDst + c] : (byte)0;
                    byte upLeft = (r > 0 && c >= bpp) ? output[prevDst + c - bpp] : (byte)0;

                    output[dst + c] = algo switch
                    {
                        0 => raw,
                        1 => unchecked((byte)(raw + left)),
                        2 => unchecked((byte)(raw + up)),
                        3 => unchecked((byte)(raw + ((left + up) >> 1))),
                        4 => unchecked((byte)(raw + Paeth(left, up, upLeft))),
                        _ => raw,
                    };
                }
            }
            return output;
        }

        return data;
    }

    private static byte Paeth(byte a, byte b, byte c)
    {
        int p = a + b - c;
        int pa = Math.Abs(p - a);
        int pb = Math.Abs(p - b);
        int pc = Math.Abs(p - c);
        if (pa <= pb && pa <= pc) return a;
        return pb <= pc ? b : c;
    }
}
