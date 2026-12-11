using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Doc;

/// Legacy Word 97-2003 binary (.doc), implementing the published resolution
/// algorithms: OLE2 container, FIB, piece table with `Prm`s, CHPX/PAPX runs
/// applied over the STSH style chains in specification order, and the
/// PlfLst/PlfLfo list tables. Character positions are counted in UTF-16
/// units, matching the CP-indexed PLC structures.
internal static partial class DocParser
{
    public static Document Parse(byte[] bytes, ConvertOptions? options = null)
    {
        var opts = options ?? ConvertOptions.Default;
        var (wordDoc, table, data, flags) = OpenContainer(bytes);

        long ccpText = Binary.GetU32(wordDoc, 0x4C) ?? 0;
        long ccpFtn = Binary.GetU32(wordDoc, 0x50) ?? 0;
        long ccpHdd = Binary.GetU32(wordDoc, 0x54) ?? 0;
        long ccpMcr = Binary.GetU32(wordDoc, 0x58) ?? 0;
        long ccpAtn = Binary.GetU32(wordDoc, 0x5C) ?? 0;
        long ccpEdn = Binary.GetU32(wordDoc, 0x60) ?? 0;
        long fcClx = Binary.GetU32(wordDoc, 0x1A2) ?? 0;
        long lcbClx = Binary.GetU32(wordDoc, 0x1A6) ?? 0;

        List<Piece> pieces;
        List<byte[]> prcs;
        if (lcbClx > 0)
        {
            (pieces, prcs) = ParseClx(table, fcClx, lcbClx);
        }
        else
        {
            pieces = LegacySinglePiece(wordDoc);
            prcs = [];
        }
        long totalCp = ccpText + ccpFtn + ccpHdd + ccpMcr + ccpAtn + ccpEdn;
        // Compressed (8-bit) piece text decodes in the document's ANSI code
        // page: FibBase.lid, or FibRgW97.lidFE when fFarEast is set.
        ushort? lid;
        if ((flags & 0x4000) != 0)
        {
            ushort? lidFe = Binary.GetU16(wordDoc, 0x3C);
            lid = lidFe is { } fe && fe != 0 ? lidFe : Binary.GetU16(wordDoc, 0x06);
        }
        else
        {
            lid = Binary.GetU16(wordDoc, 0x06);
        }
        var text = ExtractText(wordDoc, pieces, totalCp, LidEncoding(lid ?? 0));

        var chpxRuns = ParseFkps(wordDoc, table, 0xFA, FkpKind.Chpx, data);
        var papxRuns = ParseFkps(wordDoc, table, 0x102, FkpKind.Papx, data);
        var stylesheet = Stsh.Parse(wordDoc, table);
        var listTables = Lists.Parse(wordDoc, table);

        long ednBase = ccpText + ccpFtn + ccpHdd + ccpMcr + ccpAtn;
        var (noteRefs, noteRanges) = ReadNoteTables(wordDoc, table, text, ccpText, ednBase);
        int mainEnd = text.IndexOfCp(ccpText);

        var assembler = new Assembler(
            text, new Runs(chpxRuns), new Runs(papxRuns), stylesheet, listTables, prcs, pieces, noteRefs, data);
        var blocks = assembler.BuildBlocks(0, mainEnd);
        var notes = new List<Note>();
        foreach (var (rangeLo, rangeHi, id, kind) in noteRanges)
        {
            int lo = System.Math.Min(rangeLo, text.Chars.Count);
            int hi = System.Math.Min(rangeHi, text.Chars.Count);
            if (lo >= hi) continue;
            notes.Add(new Note { Id = id, Kind = kind, Blocks = assembler.BuildBlocks(lo, hi) });
        }

        List<Block> headersAndFooters = [];
        if (opts.IncludeHeadersAndFooters && ccpHdd > 0)
        {
            int hddLo = System.Math.Min(text.IndexOfCp(ccpText + ccpFtn), text.Chars.Count);
            int hddHi = System.Math.Min(text.IndexOfCp(ccpText + ccpFtn + ccpHdd), text.Chars.Count);
            if (hddLo < hddHi)
            {
                var hddBlocks = assembler.BuildBlocks(hddLo, hddHi);
                if (hddBlocks.Count > 0)
                {
                    var sections = new List<IReadOnlyList<Block>>(hddBlocks.Count);
                    foreach (var b in hddBlocks) sections.Add([b]);
                    headersAndFooters = HeadersFooters.Deduplicate(sections, opts);
                }
            }
        }

        return new Document
        {
            Blocks = blocks,
            HeadersAndFooters = headersAndFooters,
            Notes = notes,
            Assets = assembler.Assets.Assets,
        };
    }

    /// Note references (CP-indexed) and note body ranges of the footnote and endnote tables.
    private static (Dictionary<int, string> NoteRefs, List<(int Lo, int Hi, string Id, NoteKind Kind)> NoteRanges)
        ReadNoteTables(byte[] wordDoc, byte[] table, TextStream text, long ftnBase, long ednBase)
    {
        var noteRefs = new Dictionary<int, string>();
        var noteRanges = new List<(int Lo, int Hi, string Id, NoteKind Kind)>();
        var noteTables = new (int RefOff, int TxtOff, long NoteBase, string Prefix, NoteKind Kind)[]
        {
            (0xAA, 0xB2, ftnBase, "fn", NoteKind.Footnote),
            (0x20A, 0x212, ednBase, "en", NoteKind.Endnote),
        };
        foreach (var (refOff, txtOff, noteBase, prefix, kind) in noteTables)
        {
            var (refCps, nRefs) = ParsePlc(wordDoc, table, refOff, 2);
            var (txtCps, _) = ParsePlc(wordDoc, table, txtOff, 0);
            for (int i = 0; i < nRefs; i++)
            {
                noteRefs[text.IndexOfCp(refCps[i])] = $"{prefix}{i}";
                if (i + 1 < txtCps.Count)
                {
                    int lo = text.IndexOfCp(noteBase + txtCps[i]);
                    int hi = text.IndexOfCp(noteBase + txtCps[i + 1]);
                    noteRanges.Add((lo, hi, $"{prefix}{i}", kind));
                }
            }
        }
        return (noteRefs, noteRanges);
    }

    private static (byte[] WordDoc, byte[] Table, byte[] Data, ushort Flags) OpenContainer(byte[] bytes)
    {
        OpenMcdf.RootStorage ole;
        try
        {
            // A writable backing stream makes OpenMcdf flush on dispose, which
            // throws on a corrupt FAT; the container is only ever read here.
            ole = OpenMcdf.RootStorage.Open(new MemoryStream(bytes, writable: false));
        }
        catch (Exception e)
        {
            throw ConvertException.Malformed($"not an OLE2 compound file: {Binary.CfbFatError(bytes) ?? e.Message}");
        }
        using (ole)
        {
            var streams = new List<string>();
            try
            {
                // OpenMcdf walks the directory lazily where cfb validates it at
                // open, so the whole tree is forced here under the same mapping.
                foreach (var entry in ole.EnumerateEntries())
                {
                    if (entry.Type == OpenMcdf.EntryType.Stream) streams.Add(entry.Name);
                }
            }
            catch (Exception e)
            {
                throw ConvertException.Malformed(
                    $"not an OLE2 compound file: {Binary.CfbFatError(bytes) ?? e.Message}");
            }

            byte[] wordDoc = ReadStream(ole, streams, "WordDocument");
            if (Binary.GetU16(wordDoc, 0) != 0xA5EC)
                throw ConvertException.MalformedPart("WordDocument", "invalid FIB magic");
            ushort flags = Binary.GetU16(wordDoc, 0x0A) ?? 0;
            if ((flags & 0x0100) != 0) throw ConvertException.Encrypted();
            (string tableName, string otherTable) =
                (flags & 0x0200) != 0 ? ("1Table", "0Table") : ("0Table", "1Table");
            byte[] table = OptionalStream(ole, streams, tableName);
            if (table.Length == 0) table = OptionalStream(ole, streams, otherTable);
            byte[] data = OptionalStream(ole, streams, "Data");
            return (wordDoc, table, data, flags);
        }
    }

    /// CFB names are case-insensitive; a missing stream keeps the requested
    /// spelling so the error names the part the format asked for.
    private static byte[] ReadStream(OpenMcdf.Storage ole, List<string> streams, string name) =>
        Binary.ReadOleStream(ole, streams.Find(s => s.Equals(name, StringComparison.OrdinalIgnoreCase)) ?? name);

    private static byte[] OptionalStream(OpenMcdf.Storage ole, List<string> streams, string name)
    {
        try
        {
            return ReadStream(ole, streams, name);
        }
        catch (Exception)
        {
            // An optional stream: missing or unreadable, the parser goes on without it.
            return [];
        }
    }

    /// Read a PLC's CP array; `dataSize` is the size of one data element.
    private static (List<uint> Cps, int N) ParsePlc(byte[] wordDoc, byte[] table, int fibOff, int dataSize)
    {
        long fc = Binary.GetU32(wordDoc, fibOff) ?? 0;
        long lcb = Binary.GetU32(wordDoc, fibOff + 4) ?? 0;
        if (fc > table.Length || lcb > table.Length - fc) return ([], 0);
        byte[] plc = table[(int)fc..(int)(fc + lcb)];
        if (plc.Length < 8) return ([], 0);
        long n = dataSize == 0 ? lcb / 4 - 1 : (lcb - 4) / (4 + dataSize);
        var cps = new List<uint>();
        for (long i = 0; i <= n; i++) cps.Add(Binary.GetU32(plc, (int)(i * 4)) ?? 0);
        return (cps, (int)n);
    }

    private sealed class Piece
    {
        public uint CpStart;
        public uint CpEnd;
        public long Fc;
        public bool Compressed;
        /// Property modifier: an index into the Clx `Prc` array, when complex.
        public int? PrmPrc;
    }

    private static (List<Piece> Pieces, List<byte[]> Prcs) ParseClx(byte[] table, long fc, long lcb)
    {
        if (fc > table.Length || lcb > table.Length - fc)
            throw ConvertException.Malformed("Clx out of bounds");
        byte[] clx = table[(int)fc..(int)(fc + lcb)];
        var prcs = new List<byte[]>();
        int pos = 0;
        while (true)
        {
            if (pos >= clx.Length) throw ConvertException.Malformed("malformed Clx");
            byte[] rest = clx[pos..];
            switch (rest[0])
            {
                case 1:
                {
                    if (Binary.GetU16(rest, 1) is not { } cb) throw ConvertException.Malformed("bad Prc");
                    if (cb <= rest.Length - 3) prcs.Add(rest[3..(3 + cb)]);
                    pos += 3 + cb;
                    break;
                }
                case 2:
                {
                    if (Binary.GetU32(rest, 1) is not { } lcbPlc) throw ConvertException.Malformed("bad Pcdt");
                    long avail = rest.Length - 5;
                    if (lcbPlc > avail) throw ConvertException.Malformed("PlcPcd out of bounds");
                    byte[] plc = rest[5..(5 + (int)lcbPlc)];
                    return (ParsePlcPcd(plc, prcs), prcs);
                }
                default:
                    throw ConvertException.Malformed("malformed Clx");
            }
        }
    }

    private static List<Piece> ParsePlcPcd(byte[] plc, List<byte[]> prcs)
    {
        if (plc.Length < 4 + 12) throw ConvertException.Malformed("empty piece table");
        int n = (plc.Length - 4) / 12;
        var pieces = new List<Piece>(n);
        for (int i = 0; i < n; i++)
        {
            if (Binary.GetU32(plc, i * 4) is not { } cpStart) throw ConvertException.Malformed("bad cp");
            if (Binary.GetU32(plc, (i + 1) * 4) is not { } cpEnd) throw ConvertException.Malformed("bad cp");
            int pcdOff = (n + 1) * 4 + i * 8;
            if (Binary.GetU32(plc, pcdOff + 2) is not { } fcRaw) throw ConvertException.Malformed("bad pcd");
            ushort prm = Binary.GetU16(plc, pcdOff + 6) ?? 0;
            bool compressed = (fcRaw & 0x4000_0000) != 0;
            long fc = fcRaw & 0x3FFF_FFFF;
            if (compressed) fc /= 2;
            // Prm: the complex form points into the Prc array; the compressed
            // form (Prm0) carries one (isprm, val) pair that decodes to a
            // one-sprm grpprl.
            int? prmPrc = null;
            if ((prm & 1) != 0)
            {
                int idx = prm >> 1;
                if (idx < prcs.Count) prmPrc = idx;
            }
            else if (prm != 0)
            {
                if (Prm0Grpprl(prm) is { } grpprl)
                {
                    prcs.Add(grpprl);
                    prmPrc = prcs.Count - 1;
                }
                else
                {
                    Log.Debug($"Prm0 sprm outside the converted model: 0x{prm:X4}");
                }
            }
            pieces.Add(new Piece
            {
                CpStart = cpStart,
                CpEnd = cpEnd,
                Fc = fc,
                Compressed = compressed,
                PrmPrc = prmPrc
            });
        }
        return pieces;
    }

    /// Decode a `Prm0` (compressed piece Prm): the 7-bit `isprm` selects a Sprm
    /// per the [MS-DOC] Prm0 table, `val` is its one-byte operand. Only sprms
    /// whose properties the converter models materialize; the rest have no
    /// representable effect.
    internal static byte[]? Prm0Grpprl(ushort prm)
    {
        int isprm = (prm >> 1) & 0x7F;
        byte val = (byte)(prm >> 8);
        ushort sprm = isprm switch
        {
            0x0C => 0x260A, // sprmPIlvl
            0x18 => 0x2416, // sprmPFInTable
            0x19 => 0x2417, // sprmPFTtp
            0x55 => 0x0835, // sprmCFBold
            0x56 => 0x0836, // sprmCFItalic
            0x57 => 0x0837, // sprmCFStrike
            0x78 => 0x2640, // sprmPOutLvl
            _ => 0,
        };
        if (sprm == 0) return null;
        return [(byte)(sprm & 0xFF), (byte)(sprm >> 8), val];
    }

    private static List<Piece> LegacySinglePiece(byte[] wordDoc)
    {
        long fcMin = Binary.GetU32(wordDoc, 0x18) ?? 0;
        long fcMac = Binary.GetU32(wordDoc, 0x1C) ?? 0;
        if (fcMac <= fcMin) return [];
        return
        [
            new Piece
            {
                CpStart = 0,
                CpEnd = unchecked((uint)(fcMac - fcMin)),
                Fc = fcMin,
                Compressed = true,
            },
        ];
    }

    /// CPs count UTF-16 units, chars are decoded scalars.
    private sealed class TextStream
    {
        public readonly List<Rune> Chars = [];
        public readonly List<uint> Fcs = [];
        /// CP of each char (running UTF-16 unit count).
        public readonly List<uint> Cps = [];
        /// Piece index of each char, for Prm application.
        public readonly List<uint> PieceOf = [];

        /// First char index at or after the given CP (`Chars.Count` when the
        /// CP is past the end).
        public int IndexOfCp(long cp)
        {
            int lo = 0, hi = Cps.Count;
            while (lo < hi)
            {
                int mid = (int)(((long)lo + hi) / 2);
                if (Cps[mid] < cp) lo = mid + 1;
                else hi = mid;
            }
            return lo;
        }
    }

    /// The ANSI code page for a Word language id (MS-LCID primary language;
    /// Chinese needs the region to pick Simplified vs Traditional).
    internal static Encoding LidEncoding(ushort lid) => (lid & 0x03FF) switch
    {
        0x11 => CodePages.Get(932),
        0x12 => CodePages.Get(949),
        0x04 => lid is 0x0404 or 0x0C04 or 0x1404 or 0x7C04 ? CodePages.Get(950) : CodePages.Get(936),
        0x01 or 0x20 or 0x29 => CodePages.Get(1256), // Arabic script
        0x02 or 0x19 or 0x22 or 0x23 => CodePages.Get(1251), // Cyrillic
        0x05 or 0x0E or 0x15 or 0x18 or 0x1A or 0x1B or 0x24 => CodePages.Get(1250),
        0x08 => CodePages.Get(1253), // Greek
        0x0D => CodePages.Get(1255), // Hebrew
        0x1E => CodePages.Get(874), // Thai
        0x1F or 0x2C => CodePages.Get(1254), // Turkic
        >= 0x25 and <= 0x27 => CodePages.Get(1257), // Baltic
        0x2A => CodePages.Get(1258), // Vietnamese
        _ => CodePages.Get(1252),
    };

    /// Whether `b` starts a two-byte sequence in a double-byte code page.
    private static bool IsLeadByte(Encoding enc, byte b) => enc.CodePage switch
    {
        932 => b is >= 0x81 and <= 0x9F or >= 0xE0 and <= 0xFC,
        936 or 950 or 949 => b is >= 0x81 and <= 0xFE,
        _ => false,
    };
}
