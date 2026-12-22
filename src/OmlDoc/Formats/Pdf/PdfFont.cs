using System.Text;

namespace OmlDoc.Formats.Pdf;

/// Resolved PDF font: encoding/ToUnicode decoding, bold/italic style hints,
/// and normalized 1.0-em glyph advance widths.
internal sealed class PdfFont
{
    public static readonly PdfFont Default = CreateDefault();

    public bool Bold { get; private init; }
    public bool Italic { get; private init; }
    public bool IsCid { get; private init; }
    public PdfCMap? CMap { get; private init; }
    public string[]? SingleByteTable { get; private init; }
    public bool HasExplicitEncoding { get; private init; }
    public double DefaultWidthEm { get; private init; } = 0.5;
    public double SpaceWidthEm { get; private init; } = 0.28;
    public int FirstChar { get; private init; }
    public double[]? WidthsEm { get; private init; }
    public Dictionary<int, double>? CidWidthsEm { get; private init; }

    private static PdfFont CreateDefault() => new()
    {
        SingleByteTable = PdfEncodings.WinAnsi,
        HasExplicitEncoding = true,
    };

    public static PdfFont Resolve(PdfObj? fontObj, PdfDocument doc)
    {
        if (fontObj is null) return Default;
        if (fontObj.Kind == PdfKind.Ref)
        {
            if (doc.FontCache.TryGetValue(fontObj.RefNum, out var cached)) return cached;
            var deref = doc.Resolve(fontObj);
            if (deref is null || deref.Kind == PdfKind.Null) return Default;
            var built = Build(deref, doc);
            doc.FontCache.TryAdd(fontObj.RefNum, built);
            return built;
        }
        return Build(fontObj, doc);
    }

    private static PdfFont Build(PdfObj dict, PdfDocument doc)
    {
        string? subtype = doc.Resolve(dict.DictGet("Subtype"))?.AsName();
        string? baseFont = doc.Resolve(dict.DictGet("BaseFont"))?.AsName()
            ?? doc.Resolve(dict.DictGet("Name"))?.AsName()
            ?? "";

        bool isType3 = subtype == "Type3";
        bool isCid = subtype == "Type0";

        double scale = 0.001;
        if (isType3 && doc.Resolve(dict.DictGet("FontMatrix")) is { Kind: PdfKind.Array } fm && fm.ArrayVal.Count >= 1)
        {
            double sx = doc.Resolve(fm.ArrayVal[0])?.AsDouble() ?? 0.001;
            if (sx > 0 && sx <= 1.0) scale = sx;
        }

        // FontDescriptor (direct or via CID DescendantFonts[0])
        PdfObj? descendant = null;
        if (isCid && doc.Resolve(dict.DictGet("DescendantFonts")) is { Kind: PdfKind.Array } descArr
            && descArr.ArrayVal.Count > 0)
            descendant = doc.Resolve(descArr.ArrayVal[0]);

        var fd = doc.Resolve(dict.DictGet("FontDescriptor")) ?? doc.Resolve(descendant?.DictGet("FontDescriptor"));

        bool bold = false;
        bool italic = false;
        double missingWidth = 500;
        if (fd is not null)
        {
            long flags = doc.Resolve(fd.DictGet("Flags"))?.AsInt() ?? 0;
            if ((flags & (1 << 6)) != 0) italic = true;
            if ((flags & (1 << 18)) != 0) bold = true;
            if ((doc.Resolve(fd.DictGet("FontWeight"))?.AsDouble() ?? 0) >= 600) bold = true;
            if (Math.Abs(doc.Resolve(fd.DictGet("ItalicAngle"))?.AsDouble() ?? 0) > 0.5) italic = true;
            if (doc.Resolve(fd.DictGet("MissingWidth"))?.AsDouble() is { } mw && mw > 0) missingWidth = mw;
        }

        // BaseFont name style heuristics
        string bfLower = baseFont.ToLowerInvariant();
        if (bfLower.Contains("bold", StringComparison.Ordinal) ||
            bfLower.Contains("heavy", StringComparison.Ordinal) ||
            bfLower.Contains("black", StringComparison.Ordinal) ||
            bfLower.Contains("semibold", StringComparison.Ordinal) ||
            bfLower.Contains("demibold", StringComparison.Ordinal))
        {
            bold = true;
        }
        if (bfLower.Contains("italic", StringComparison.Ordinal) ||
            bfLower.Contains("oblique", StringComparison.Ordinal) ||
            bfLower.Contains("slant", StringComparison.Ordinal))
        {
            italic = true;
        }

        // /ToUnicode CMap
        PdfCMap? cmap = null;
        if (doc.Resolve(dict.DictGet("ToUnicode")) is { Kind: PdfKind.Stream, StreamVal: { } cmapStm })
        {
            try
            {
                cmap = PdfCMap.Parse(doc.ReadStreamBytes(cmapStm));
            }
            catch (ConvertException e) when (!e.IsFatal) { } // corrupt ToUnicode: fall back to the font encoding
        }

        int firstChar = (int)(doc.Resolve(dict.DictGet("FirstChar"))?.AsInt() ?? 0);
        double[]? widthsEm = null;
        if (doc.Resolve(dict.DictGet("Widths")) is { Kind: PdfKind.Array } wArr)
        {
            widthsEm = new double[wArr.ArrayVal.Count];
            for (int i = 0; i < wArr.ArrayVal.Count; i++)
                widthsEm[i] = (doc.Resolve(wArr.ArrayVal[i])?.AsDouble() ?? missingWidth) * scale;
        }

        Dictionary<int, double>? cidWidthsEm = null;
        double defaultWidthEm = missingWidth * scale;
        if (isCid && descendant is not null)
        {
            double dw = doc.Resolve(descendant.DictGet("DW"))?.AsDouble() ?? 1000.0;
            defaultWidthEm = dw * 0.001;
            if (doc.Resolve(descendant.DictGet("W")) is { Kind: PdfKind.Array } cwArr)
                cidWidthsEm = ParseCidWidths(cwArr.ArrayVal, doc);
        }

        bool hasExplicitEnc = false;
        string[]? table = null;
        var encObj = doc.Resolve(dict.DictGet("Encoding"));
        if (encObj is not null && encObj.Kind != PdfKind.Null)
        {
            if (encObj.AsName() is { } encName)
            {
                table = BaseTableFor(encName);
                hasExplicitEnc = true;
            }
            else if (encObj.Kind == PdfKind.Dict)
            {
                string? baseName = doc.Resolve(encObj.DictGet("BaseEncoding"))?.AsName();
                table = baseName is not null
                    ? (string[])BaseTableFor(baseName).Clone()
                    : (string[])PdfEncodings.WinAnsi.Clone();
                hasExplicitEnc = true;
                if (doc.Resolve(encObj.DictGet("Differences")) is { Kind: PdfKind.Array } diffs)
                {
                    int cur = 0;
                    foreach (var d in diffs.ArrayVal)
                    {
                        var item = doc.Resolve(d);
                        if (item is null) continue;
                        if (item.AsInt() is { } code) cur = (int)Math.Clamp(code, 0, 255);
                        else if (item.AsName() is { } gName && cur < 256)
                        {
                            table[cur] = PdfEncodings.LookupGlyph(gName) ?? "";
                            cur++;
                        }
                    }
                }
            }
        }

        if (table is null && !isCid)
            table = PdfEncodings.WinAnsi;

        // Determine representative space width in em units
        double spaceEm = 0.28;
        if (cmap is not null)
        {
            // Look up a code that maps to " " in CMap if single-byte
            if (widthsEm is not null)
            {
                for (int c = firstChar; c < firstChar + widthsEm.Length; c++)
                {
                    if (cmap.TryMap((ulong)c, 1, out var s) && s == " " && widthsEm[c - firstChar] > 0.05)
                    {
                        spaceEm = widthsEm[c - firstChar];
                        break;
                    }
                }
            }
        }
        else if (widthsEm is not null && 32 >= firstChar && 32 < firstChar + widthsEm.Length
            && widthsEm[32 - firstChar] > 0.05)
        {
            spaceEm = widthsEm[32 - firstChar];
        }

        return new PdfFont
        {
            Bold = bold,
            Italic = italic,
            IsCid = isCid,
            CMap = cmap,
            SingleByteTable = table,
            HasExplicitEncoding = hasExplicitEnc,
            DefaultWidthEm = defaultWidthEm,
            SpaceWidthEm = spaceEm,
            FirstChar = firstChar,
            WidthsEm = widthsEm,
            CidWidthsEm = cidWidthsEm,
        };
    }

    private static string[] BaseTableFor(string name) => name switch
    {
        "MacRomanEncoding" => PdfEncodings.MacRoman,
        "StandardEncoding" => PdfEncodings.Standard,
        "PDFDocEncoding" => PdfEncodings.PdfDoc,
        _ => PdfEncodings.WinAnsi,
    };

    private static Dictionary<int, double> ParseCidWidths(List<PdfObj> arr, PdfDocument doc)
    {
        var map = new Dictionary<int, double>();
        int i = 0;
        while (i < arr.Count)
        {
            int cFirst = (int)(doc.Resolve(arr[i++])?.AsInt() ?? 0);
            if (i >= arr.Count) break;
            var next = doc.Resolve(arr[i++]);
            if (next is null) break;
            if (next.Kind == PdfKind.Array)
            {
                for (int k = 0; k < next.ArrayVal.Count; k++)
                {
                    double w = (doc.Resolve(next.ArrayVal[k])?.AsDouble() ?? 1000) * 0.001;
                    map[cFirst + k] = w;
                }
            }
            else if (next.AsInt() is { } cLast && i < arr.Count)
            {
                double w = (doc.Resolve(arr[i++])?.AsDouble() ?? 1000) * 0.001;
                if (cLast >= cFirst && cLast - cFirst < 65536)
                {
                    for (int c = cFirst; c <= cLast; c++) map[c] = w;
                }
            }
        }
        return map;
    }

    public (string Text, double WidthEm) DecodeAndMeasure(byte[] raw, double charSpacingEm, double wordSpacingEm)
    {
        var (text, width, _, _) = DecodeAndMeasureWithCharEnds(raw, charSpacingEm, wordSpacingEm, trackChars: false);
        return (text, width);
    }

    // Pooled decode scratch. Pages extract in parallel and PdfFont instances are shared across pages, so the
    // buffers are per-thread. The returned char-end list is reused: it is only valid until the next decode
    // call on the same thread, and both callers (ShowString/ShowArray) consume it immediately.
    [ThreadStatic] private static StringBuilder? t_sb;
    [ThreadStatic] private static List<double>? t_ends;

    /// Cached single-char strings for the ASCII range, so the CID fallback below stops allocating one string
    /// per glyph (the per-glyph ToString showed up in the arXiv extract-phase allocation profile).
    private static readonly string[] AsciiSingles = MakeAsciiSingles();

    private static string[] MakeAsciiSingles()
    {
        var a = new string[0x5F];
        for (int c = 0x20; c <= 0x7E; c++) a[c - 0x20] = ((char)c).ToString();
        return a;
    }

    public (string Text, double WidthEm, List<double>? CharEnds, bool Incomplete) DecodeAndMeasureWithCharEnds(
        byte[] raw, double charSpacingEm, double wordSpacingEm, bool trackChars = true)
    {
        var sb = t_sb ??= new StringBuilder();
        var charEnds = trackChars ? (t_ends ??= new List<double>()) : null;
        sb.Clear();
        charEnds?.Clear();
        if (raw.Length == 0) return ("", 0, charEnds, false);
        double width = 0;

        bool incomplete = false;
        void AppendPiece(string piece, double adv)
        {
            if (piece.Length == 0)
            {
                incomplete = true;
                width += adv;
                return;
            }
            if (piece.Contains('\uFFFD')) incomplete = true;
            sb.Append(piece);
            if (charEnds is not null)
            {
                double step = adv / piece.Length;
                for (int k = 1; k <= piece.Length; k++)
                    charEnds.Add(width + step * k);
            }
            width += adv;
        }

        if (CMap is { } cmap)
        {
            var lens = cmap.CodeLengths;
            int pos = 0;
            while (pos < raw.Length)
            {
                bool matched = false;
                for (int li = lens.Length - 1; li >= 0; li--)
                {
                    int blen = lens[li];
                    if (pos + blen > raw.Length) continue;
                    ulong code = 0;
                    for (int k = 0; k < blen; k++) code = (code << 8) | raw[pos + k];
                    if (cmap.TryMap(code, blen, out var unicode))
                    {
                        double adv = GlyphWidthEm((int)code) + charSpacingEm;
                        if (unicode == " " || (blen == 1 && code == 32)) adv += wordSpacingEm;
                        AppendPiece(unicode, adv);
                        pos += blen;
                        matched = true;
                        break;
                    }
                }
                if (!matched)
                {
                    int step = lens.Length > 0 && IsCid && lens[^1] == 2 && pos + 2 <= raw.Length ? 2 : 1;
                    ulong code = 0;
                    for (int k = 0; k < step; k++) code = (code << 8) | raw[pos + k];
                    string piece = step == 1 && SingleByteTable is not null ? SingleByteTable[raw[pos]] : "";
                    double adv = GlyphWidthEm((int)code) + charSpacingEm;
                    if (code == 32) adv += wordSpacingEm;
                    AppendPiece(piece, adv);
                    pos += step;
                }
            }
            return (sb.ToString(), width, charEnds, incomplete);
        }

        if (IsCid)
        {
            for (int pos = 0; pos + 1 < raw.Length; pos += 2)
            {
                int code = (raw[pos] << 8) | raw[pos + 1];
                string piece = code is >= 0x20 and <= 0x7E ? AsciiSingles[code - 0x20] : "";
                double adv = GlyphWidthEm(code) + charSpacingEm;
                if (code == 32) adv += wordSpacingEm;
                AppendPiece(piece, adv);
            }
            return (sb.ToString(), width, charEnds, incomplete || raw.Length % 2 != 0);
        }

        var table = SingleByteTable ?? PdfEncodings.WinAnsi;
        for (int i = 0; i < raw.Length; i++)
        {
            byte b = raw[i];
            double w = GlyphWidthEm(b);
            string piece = "";
            if (!HasExplicitEncoding && b < 0x20)
            {
                if (w >= 0.15) piece = " ";
            }
            else
            {
                piece = table[b];
            }
            double adv = w + charSpacingEm;
            if (b == 32) adv += wordSpacingEm;
            AppendPiece(piece, adv);
        }
        return (sb.ToString(), width, charEnds, incomplete);
    }

    private double GlyphWidthEm(int code)
    {
        if (IsCid && CidWidthsEm is not null)
            return CidWidthsEm.TryGetValue(code, out double cw) ? cw : DefaultWidthEm;
        if (WidthsEm is not null)
        {
            int idx = code - FirstChar;
            if ((uint)idx < (uint)WidthsEm.Length) return WidthsEm[idx];
        }
        return DefaultWidthEm;
    }
}
