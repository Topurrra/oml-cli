using System.Collections.Concurrent;
using OmlDoc.Package;

namespace OmlDoc.Formats.Pdf;

internal sealed record PdfPageNode(
    PdfObj PageDict,
    List<PdfObj> InheritedResources,
    double[]? MediaBox);

/// PDF document structure: xref/XRef stream resolution, /ObjStm unpacking,
/// encryption detection, page tree flattening, and thread-safe lazy object access.
internal sealed class PdfDocument
{
    private enum XrefKind : byte { Normal, Compressed }
    private readonly record struct XrefEntry(XrefKind Kind, int OffsetOrStmNum, int GenOrIndex);

    private readonly byte[] _bytes;
    private readonly Dictionary<int, XrefEntry> _xref = [];
    private readonly ConcurrentDictionary<int, PdfObj> _objects = new();
    private readonly ConcurrentDictionary<int, Dictionary<int, PdfObj>> _objStms = new();
    private readonly ConcurrentDictionary<int, PdfFont> _fontCache = new();
    private readonly object _resolveLock = new();
    private long _totalDecompressed;

    public PdfObj Trailer { get; private set; } = PdfObj.Null;

    private PdfDocument(byte[] bytes) => _bytes = bytes;

    public ulong RemainingBudget()
    {
        long used = Interlocked.Read(ref _totalDecompressed);
        return (ulong)used >= Limits.MaxTotalBytes ? 0 : Limits.MaxTotalBytes - (ulong)used;
    }

    public void ChargeDecompressed(ulong bytes)
    {
        long total = Interlocked.Add(ref _totalDecompressed, (long)bytes);
        if ((ulong)total > Limits.MaxTotalBytes)
            throw ConvertException.ResourceLimit("max_total_bytes", "PDF decompressed streams exceed total cap");
    }

    public ConcurrentDictionary<int, PdfFont> FontCache => _fontCache;

    public static PdfDocument Open(byte[] bytes)
    {
        int window = Math.Min(bytes.Length, 1024);
        if (bytes.AsSpan(0, window).IndexOf("%PDF-"u8) < 0)
            throw ConvertException.Malformed("not a PDF: missing %PDF- header");

        var doc = new PdfDocument(bytes);
        doc.LoadXrefAndTrailer();

        if (doc.Trailer.DictGet("Encrypt") is { Kind: not PdfKind.Null })
            throw ConvertException.Encrypted();

        return doc;
    }

    private void LoadXrefAndTrailer()
    {
        long? startXref = FindLastStartXref(_bytes);
        if (startXref is { } off && off >= 0 && off < _bytes.Length)
        {
            if (TryParseXrefChain((int)off))
                return;
        }

        // Damaged/incremental fallback: scan object definitions directly in the byte stream.
        ScanObjectsFallback();
    }

    private static long? FindLastStartXref(byte[] bytes)
    {
        int searchFrom = Math.Max(0, bytes.Length - 2048);
        int relSearch = bytes.AsSpan(searchFrom).LastIndexOf("startxref"u8);
        int absStart = relSearch >= 0 ? searchFrom + relSearch : bytes.AsSpan().LastIndexOf("startxref"u8);
        if (absStart < 0) return null;

        var lexer = new PdfLexer(bytes, absStart + 9);
        var obj = lexer.ReadObject();
        return obj?.AsInt();
    }

    private bool TryParseXrefChain(int initialOffset)
    {
        var seenOffsets = new HashSet<int>();
        int? nextOffset = initialOffset;
        PdfObj? firstTrailer = null;

        for (int hop = 0; hop < 64 && nextOffset is { } curOff; hop++)
        {
            if (curOff < 0 || curOff >= _bytes.Length || !seenOffsets.Add(curOff)) break;
            var lexer = new PdfLexer(_bytes, curOff);
            lexer.SkipWsAndComments();
            if (lexer.Pos >= _bytes.Length) break;

            if (lexer.Pos + 4 <= _bytes.Length && _bytes.AsSpan(lexer.Pos, 4).SequenceEqual("xref"u8))
            {
                lexer.Pos += 4;
                if (!ParseClassicXrefSection(ref lexer, out var tr)) return firstTrailer is not null;
                firstTrailer ??= tr;
                if (tr.DictGet("XRefStm")?.AsInt() is { } xstm && xstm > 0 && xstm < _bytes.Length)
                {
                    if (seenOffsets.Add((int)xstm))
                        _ = TryParseXrefStreamSection((int)xstm, out _);
                }
                nextOffset = tr.DictGet("Prev")?.AsInt() is { } p && p > 0 && p < int.MaxValue ? (int)p : null;
            }
            else
            {
                // PDF 1.5+ Cross-Reference Stream
                if (!TryParseXrefStreamSection(curOff, out var tr)) return firstTrailer is not null;
                firstTrailer ??= tr;
                nextOffset = tr.DictGet("Prev")?.AsInt() is { } p && p > 0 && p < int.MaxValue ? (int)p : null;
            }
        }

        if (firstTrailer is not null)
        {
            Trailer = firstTrailer;
            return true;
        }
        return false;
    }

    private bool ParseClassicXrefSection(ref PdfLexer lexer, out PdfObj trailer)
    {
        trailer = PdfObj.Null;
        while (true)
        {
            lexer.SkipWsAndComments();
            if (lexer.Pos >= _bytes.Length) return false;
            if (lexer.Pos + 7 <= _bytes.Length && _bytes.AsSpan(lexer.Pos, 7).SequenceEqual("trailer"u8))
            {
                lexer.Pos += 7;
                trailer = lexer.ReadObject() ?? PdfObj.Null;
                return trailer.Kind == PdfKind.Dict;
            }

            var startObj = lexer.ReadObject();
            var countObj = lexer.ReadObject();
            if (startObj?.AsInt() is not { } startId || countObj?.AsInt() is not { } count || count < 0
                || count > 2_000_000)
                return false;

            for (int k = 0; k < (int)count; k++)
            {
                lexer.SkipWsAndComments();
                var offObj = lexer.ReadObject();
                var genObj = lexer.ReadObject();
                string flag = lexer.ReadBareKeyword();
                if (offObj?.AsInt() is not { } off || genObj?.AsInt() is not { } gen)
                    return false;
                if (flag == "n" && off > 0 && off <= int.MaxValue)
                {
                    _xref.TryAdd((int)(startId + k), new XrefEntry(XrefKind.Normal, (int)off, (int)gen));
                }
            }
        }
    }

    private bool TryParseXrefStreamSection(int off, out PdfObj trailerDict)
    {
        trailerDict = PdfObj.Null;
        var lexer = new PdfLexer(_bytes, off);
        if (lexer.ReadObject()?.AsInt() is not { } || lexer.ReadObject()?.AsInt() is not { }
            || lexer.ReadBareKeyword() != "obj")
            return false;
        var streamObj = lexer.ReadObject();
        if (streamObj is null || streamObj.Kind != PdfKind.Stream || streamObj.StreamVal is null)
            return false;
        if (streamObj.DictGet("Type")?.AsName() != "XRef")
            return false;

        trailerDict = streamObj;
        byte[] decoded = PdfFilters.Decode(streamObj.StreamVal, this);

        var wArr = streamObj.DictGet("W")?.ArrayVal;
        if (wArr is null || wArr.Count < 3) return false;
        int w0 = (int)(wArr[0].AsInt() ?? 0);
        int w1 = (int)(wArr[1].AsInt() ?? 0);
        int w2 = (int)(wArr[2].AsInt() ?? 0);
        int rowLen = w0 + w1 + w2;
        if (w0 < 0 || w1 < 0 || w2 < 0 || w0 > 8 || w1 > 8 || w2 > 8 || rowLen <= 0) return false;

        int size = (int)(streamObj.DictGet("Size")?.AsInt() ?? 0);
        var ranges = new List<(int Start, int Count)>();
        if (streamObj.DictGet("Index") is { Kind: PdfKind.Array } idxArr)
        {
            for (int i = 0; i + 1 < idxArr.ArrayVal.Count; i += 2)
            {
                int s = (int)(idxArr.ArrayVal[i].AsInt() ?? 0);
                int c = (int)(idxArr.ArrayVal[i + 1].AsInt() ?? 0);
                if (c > 0) ranges.Add((s, c));
            }
        }
        else if (size > 0)
        {
            ranges.Add((0, size));
        }

        static ulong ReadField(byte[] buf, int pos, int len)
        {
            ulong v = 0;
            for (int i = 0; i < len; i++) v = (v << 8) | buf[pos + i];
            return v;
        }

        int dPos = 0;
        foreach (var (startId, count) in ranges)
        {
            for (int k = 0; k < count; k++)
            {
                if (dPos + rowLen > decoded.Length) break;
                int type = w0 == 0 ? 1 : (int)ReadField(decoded, dPos, w0);
                ulong f1 = ReadField(decoded, dPos + w0, w1);
                ulong f2 = ReadField(decoded, dPos + w0 + w1, w2);
                dPos += rowLen;

                int objNum = startId + k;
                if (type == 1 && f1 > 0 && f1 <= int.MaxValue)
                {
                    _xref.TryAdd(objNum, new XrefEntry(XrefKind.Normal, (int)f1, (int)f2));
                }
                else if (type == 2 && f1 <= int.MaxValue && f2 <= int.MaxValue)
                {
                    _xref.TryAdd(objNum, new XrefEntry(XrefKind.Compressed, (int)f1, (int)f2));
                }
            }
        }
        return true;
    }

    private void ScanObjectsFallback()
    {
        var span = _bytes.AsSpan();
        int i = 0;
        while (i < span.Length)
        {
            int idxRel = span[i..].IndexOf(" obj"u8);
            if (idxRel < 0) break;
            int objKwPos = i + idxRel;

            // Walk backward over `N <ws> G` immediately preceding ` obj`.
            int p = objKwPos - 1;
            while (p >= 0 && span[p] is >= (byte)'0' and <= (byte)'9') p--;
            while (p >= 0 && PdfLexer.IsWs(span[p])) p--;
            while (p >= 0 && span[p] is >= (byte)'0' and <= (byte)'9') p--;
            int objStart = p + 1;
            if (p >= 0 && !PdfLexer.IsWs(span[p]))
            {
                i = objKwPos + 4;
                continue;
            }

            var lexer = new PdfLexer(_bytes, objStart);
            var nObj = lexer.ReadObject();
            var gObj = lexer.ReadObject();
            if (nObj?.AsInt() is { } num && gObj?.AsInt() is not null && lexer.ReadBareKeyword() == "obj")
            {
                var val = lexer.ReadObject();
                if (val is not null) _objects[(int)num] = val;
                i = Math.Max(objKwPos + 4, lexer.Pos);
            }
            else
            {
                i = objKwPos + 4;
            }
        }

        int trIdx = span.LastIndexOf("trailer"u8);
        if (trIdx >= 0)
        {
            var lexer = new PdfLexer(_bytes, trIdx + 7);
            Trailer = lexer.ReadObject() ?? PdfObj.Null;
        }
    }

    public PdfObj? Resolve(PdfObj? obj)
    {
        if (obj is null) return null;
        if (obj.Kind != PdfKind.Ref) return obj;
        var seen = new HashSet<int>();
        PdfObj? cur = obj;
        while (cur is { Kind: PdfKind.Ref })
        {
            if (!seen.Add(cur.RefNum)) return PdfObj.Null; // cyclic ref guard
            cur = GetObject(cur.RefNum);
        }
        return cur;
    }

    public PdfObj? GetObject(int objNum)
    {
        if (_objects.TryGetValue(objNum, out var cached)) return cached;

        lock (_resolveLock)
        {
            if (_objects.TryGetValue(objNum, out cached)) return cached;
            if (!_xref.TryGetValue(objNum, out var entry)) return null;

            PdfObj? parsed = entry.Kind == XrefKind.Normal
                ? ParseIndirectObjectAt(entry.OffsetOrStmNum)
                : ResolveFromObjStm(entry.OffsetOrStmNum, entry.GenOrIndex, objNum);

            if (parsed is not null) _objects[objNum] = parsed;
            return parsed;
        }
    }

    private PdfObj? ParseIndirectObjectAt(int offset)
    {
        if (offset < 0 || offset >= _bytes.Length) return null;
        var lexer = new PdfLexer(_bytes, offset);
        if (lexer.ReadObject()?.AsInt() is null || lexer.ReadObject()?.AsInt() is null)
            return null;
        if (lexer.ReadBareKeyword() != "obj") return null;
        return lexer.ReadObject();
    }

    private PdfObj? ResolveFromObjStm(int stmNum, int indexInStm, int targetObjNum)
    {
        if (!_objStms.TryGetValue(stmNum, out var map))
        {
            map = UnpackObjStm(stmNum);
            _objStms[stmNum] = map;
        }
        return map.GetValueOrDefault(targetObjNum);
    }

    private Dictionary<int, PdfObj> UnpackObjStm(int stmNum)
    {
        var map = new Dictionary<int, PdfObj>();
        if (!_xref.TryGetValue(stmNum, out var entry) || entry.Kind != XrefKind.Normal) return map;
        var stmObj = ParseIndirectObjectAt(entry.OffsetOrStmNum);
        if (stmObj is null || stmObj.Kind != PdfKind.Stream || stmObj.StreamVal is null) return map;

        int n = (int)(stmObj.DictGet("N")?.AsInt() ?? 0);
        int first = (int)(stmObj.DictGet("First")?.AsInt() ?? 0);
        if (n <= 0 || first < 0) return map;

        byte[] data = PdfFilters.Decode(stmObj.StreamVal, this, Resolve);
        var hdrLexer = new PdfLexer(data, 0);
        var entries = new List<(int Num, int Off)>(n);
        for (int i = 0; i < n; i++)
        {
            if (hdrLexer.ReadObject()?.AsInt() is not { } objId || hdrLexer.ReadObject()?.AsInt() is not { } relOff)
                break;
            entries.Add(((int)objId, (int)(first + relOff)));
        }
        for (int i = 0; i < entries.Count; i++)
        {
            var (id, off) = entries[i];
            if (off < 0 || off >= data.Length) continue;
            var objLexer = new PdfLexer(data, off);
            if (objLexer.ReadObject() is { } parsed) map[id] = parsed;
        }
        return map;
    }

    public List<PdfPageNode> ReadPages()
    {
        var root = Resolve(Trailer.DictGet("Root"));
        if (root is null || root.Kind == PdfKind.Null)
            throw ConvertException.Malformed("PDF trailer missing /Root catalog");
        if (root.DictGet("Encrypt") is { Kind: not PdfKind.Null })
            throw ConvertException.Encrypted();

        var pagesRoot = Resolve(root.DictGet("Pages"));
        if (pagesRoot is null || pagesRoot.Kind == PdfKind.Null)
            throw ConvertException.Malformed("PDF catalog missing /Pages tree");

        var result = new List<PdfPageNode>();
        var visited = new HashSet<int>();
        if (root.DictGet("Pages") is { Kind: PdfKind.Ref } rootPagesRef) visited.Add(rootPagesRef.RefNum);

        var stack = new List<(PdfObj Node, List<PdfObj> Resources, double[]? MediaBox, int Depth)>
        {
            (pagesRoot, new List<PdfObj>(), ExtractMediaBox(pagesRoot), 0),
        };

        while (stack.Count > 0)
        {
            var (node, inheritedRes, mediaBox, depth) = stack[^1];
            stack.RemoveAt(stack.Count - 1);

            if (depth > 64)
                throw ConvertException.Malformed("PDF page tree nesting exceeds limit");

            List<PdfObj> resList = inheritedRes;
            if (Resolve(node.DictGet("Resources")) is { Kind: PdfKind.Dict } ownRes)
                resList = [.. inheritedRes, ownRes];

            double[]? box = ExtractMediaBox(node) ?? mediaBox;
            string? type = Resolve(node.DictGet("Type"))?.AsName();

            if (type == "Pages" || (type is null && node.DictGet("Kids") is not null))
            {
                var kids = Resolve(node.DictGet("Kids"));
                if (kids is null || kids.Kind != PdfKind.Array) continue;
                // Push reversed so kids pop in document order.
                for (int i = kids.ArrayVal.Count - 1; i >= 0; i--)
                {
                    var kidRef = kids.ArrayVal[i];
                    if (kidRef.Kind == PdfKind.Ref && !visited.Add(kidRef.RefNum))
                        throw ConvertException.Malformed("cyclic /Pages tree in PDF");
                    var kid = Resolve(kidRef);
                    if (kid is not null && kid.Kind != PdfKind.Null)
                        stack.Add((kid, resList, box, depth + 1));
                }
            }
            else if (type == "Page" || node.DictGet("Contents") is not null)
            {
                result.Add(new PdfPageNode(node, resList, box));
            }
        }
        return result;
    }

    private double[]? ExtractMediaBox(PdfObj node)
    {
        var arr = Resolve(node.DictGet("MediaBox"));
        if (arr is null || arr.Kind != PdfKind.Array || arr.ArrayVal.Count < 4) return null;
        var vals = new double[4];
        for (int i = 0; i < 4; i++)
        {
            var n = Resolve(arr.ArrayVal[i])?.AsDouble();
            if (n is null) return null;
            vals[i] = n.Value;
        }
        return vals;
    }

    public byte[] ReadStreamBytes(PdfStreamData stm) => PdfFilters.Decode(stm, this, Resolve);
}
