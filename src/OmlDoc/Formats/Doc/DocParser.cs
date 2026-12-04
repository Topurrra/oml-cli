using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Doc;

/// Legacy Word 97-2003 binary (.doc), implementing the published resolution
/// algorithms: OLE2 container, FIB, piece table with `Prm`s, CHPX/PAPX runs
/// applied over the STSH style chains in specification order, and the
/// PlfLst/PlfLfo list tables. Character positions are counted in UTF-16
/// units, matching the CP-indexed PLC structures.
internal static class DocParser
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

        // Note references (CP-indexed) and note body ranges.
        var noteRefs = new Dictionary<int, string>();
        var noteRanges = new List<(int Lo, int Hi, string Id, NoteKind Kind)>();
        long ftnBase = ccpText;
        long ednBase = ccpText + ccpFtn + ccpHdd + ccpMcr + ccpAtn;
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
                throw ConvertException.Malformed($"not an OLE2 compound file: {Binary.CfbFatError(bytes) ?? e.Message}");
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
        catch
        {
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

    // -----------------------------------------------------------------------
    // Piece table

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
            pieces.Add(new Piece { CpStart = cpStart, CpEnd = cpEnd, Fc = fc, Compressed = compressed, PrmPrc = prmPrc });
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

    // -----------------------------------------------------------------------
    // Text extraction: CPs count UTF-16 units, chars are decoded scalars.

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

    private static TextStream ExtractText(byte[] wordDoc, List<Piece> pieces, long totalCp, Encoding encoding)
    {
        var text = new TextStream();
        long cp = 0;
        for (int pieceIdx = 0; pieceIdx < pieces.Count; pieceIdx++)
        {
            var piece = pieces[pieceIdx];
            if (cp >= totalCp) break;
            long len = System.Math.Max(0, (long)piece.CpEnd - piece.CpStart);
            len = System.Math.Min(len, totalCp - cp);
            if (piece.Compressed)
            {
                if (piece.Fc > wordDoc.Length || len > wordDoc.Length - piece.Fc) continue;
                byte[] bytes = wordDoc[(int)piece.Fc..(int)(piece.Fc + len)];
                // Byte-accurate accounting: in a compressed piece each CP is one
                // byte, so a double-byte character occupies two CPs and its FC is
                // the lead byte's. Each sequence decodes in isolation so a bad
                // one cannot desynchronize the char/CP/FC arrays.
                int i = 0;
                while (i < bytes.Length)
                {
                    int seq = IsLeadByte(encoding, bytes[i]) && i + 1 < bytes.Length ? 2 : 1;
                    string s = encoding.GetString(bytes, i, seq);
                    foreach (var rune in s.EnumerateRunes())
                    {
                        text.Chars.Add(rune);
                        text.Fcs.Add(unchecked((uint)(piece.Fc + i)));
                        text.Cps.Add(unchecked((uint)cp));
                        text.PieceOf.Add(unchecked((uint)pieceIdx));
                    }
                    cp += seq;
                    i += seq;
                }
            }
            else
            {
                long byteLen = len * 2;
                if (piece.Fc > wordDoc.Length || byteLen > wordDoc.Length - piece.Fc) continue;
                byte[] bytes = wordDoc[(int)piece.Fc..(int)(piece.Fc + byteLen)];
                var units = Binary.Utf16leUnits(bytes).ToList();
                int unitIdx = 0;
                while (unitIdx < units.Count)
                {
                    char u = (char)units[unitIdx];
                    int width = 1;
                    Rune rune;
                    if (char.IsHighSurrogate(u) && unitIdx + 1 < units.Count && char.IsLowSurrogate((char)units[unitIdx + 1]))
                    {
                        rune = new Rune(char.ConvertToUtf32(u, (char)units[unitIdx + 1]));
                        width = 2;
                    }
                    else
                    {
                        rune = char.IsSurrogate(u) ? new Rune(0xFFFD) : new Rune(u);
                    }
                    text.Chars.Add(rune);
                    text.Fcs.Add(unchecked((uint)(piece.Fc + unitIdx * 2)));
                    text.Cps.Add(unchecked((uint)cp));
                    text.PieceOf.Add(unchecked((uint)pieceIdx));
                    unitIdx += width;
                    cp += width;
                }
            }
        }
        return text;
    }

    // -----------------------------------------------------------------------
    // Formatting runs (CHPX / PAPX out of FKP pages)

    private enum FkpKind
    {
        Chpx,
        Papx,
    }

    private sealed class RunProps
    {
        /// Raw CHPX grpprl (application depends on the style base).
        public byte[] Chpx = [];
        public ushort Istd;
        public PapDelta Pap = new();
    }

    private sealed class Run
    {
        public uint FcStart;
        public uint FcEnd;
        public RunProps Props = new();
    }

    private sealed class Runs
    {
        private readonly List<Run> _runs;

        public Runs(List<Run> runs) => _runs = runs.OrderBy(r => r.FcStart).ToList();

        public RunProps? Lookup(uint fc)
        {
            int lo = 0, hi = _runs.Count;
            while (lo < hi)
            {
                int mid = (int)(((long)lo + hi) / 2);
                if (_runs[mid].FcStart <= fc) lo = mid + 1;
                else hi = mid;
            }
            if (lo == 0) return null;
            var run = _runs[lo - 1];
            return fc < run.FcEnd ? run.Props : null;
        }
    }

    private static List<Run> ParseFkps(byte[] wordDoc, byte[] table, int fibOff, FkpKind kind, byte[] data)
    {
        var runs = new List<Run>();
        long fc = Binary.GetU32(wordDoc, fibOff) ?? 0;
        long lcb = Binary.GetU32(wordDoc, fibOff + 4) ?? 0;
        if (fc > table.Length || lcb > table.Length - fc) return runs;
        byte[] plc = table[(int)fc..(int)(fc + lcb)];
        if (plc.Length < 8) return runs;
        int n = (plc.Length - 4) / 8;
        for (int i = 0; i < n; i++)
        {
            if (Binary.GetU32(plc, (n + 1) * 4 + i * 4) is not { } pnRaw) continue;
            long pageOff = (pnRaw & 0x3F_FFFF) * 512;
            if (pageOff > wordDoc.Length - 512) continue;
            byte[] page = wordDoc[(int)pageOff..((int)pageOff + 512)];
            ParseFkpPage(page, kind, data, runs);
        }
        return runs;
    }

    private static void ParseFkpPage(byte[] page, FkpKind kind, byte[] data, List<Run> runs)
    {
        int count = page[511];
        if (count == 0) return;
        int entrySize = kind == FkpKind.Papx ? 13 : 1;
        for (int k = 0; k < count; k++)
        {
            if (Binary.GetU32(page, k * 4) is not { } fcStart) continue;
            if (Binary.GetU32(page, (k + 1) * 4) is not { } fcEnd) continue;
            int bOffsetPos = (count + 1) * 4 + k * entrySize;
            if (bOffsetPos >= page.Length) continue;
            byte bOffset = page[bOffsetPos];
            var props = new RunProps();
            if (bOffset != 0 && bOffset * 2 < page.Length)
            {
                int off = bOffset * 2;
                if (kind == FkpKind.Chpx)
                {
                    int cb = page[off];
                    if (cb <= page.Length - off - 1) props.Chpx = page[(off + 1)..(off + 1 + cb)];
                }
                else
                {
                    int cb = page[off];
                    // A zero first byte means the count is the *next* byte and
                    // counts words, not the usual odd byte count.
                    int start = cb == 0 ? off + 2 : off + 1;
                    int len = cb == 0 ? (off + 1 < page.Length ? page[off + 1] : 0) * 2 : cb * 2 - 1;
                    if (start <= page.Length && len <= page.Length - start)
                    {
                        byte[] grpprl = page[start..(start + len)];
                        if (grpprl.Length >= 2)
                        {
                            props.Istd = BitConverter.ToUInt16(grpprl, 0);
                            Sprm.ApplyPapSprms(grpprl[2..], data, props.Pap);
                        }
                    }
                }
            }
            runs.Add(new Run { FcStart = fcStart, FcEnd = fcEnd, Props = props });
        }
    }

    // -----------------------------------------------------------------------
    // List numbering state.

    internal sealed class Counters
    {
        /// Numbering state keyed by list identity (`lsid`): every LFO
        /// referencing the same list continues its sequence.
        private readonly Dictionary<uint, (ulong[] Values, bool[] Started)> _state = [];
        /// (ilfo, level) pairs whose first-use start-at override has fired.
        private readonly HashSet<(ushort Ilfo, int Level)> _overridden = [];

        /// Advance the sequence for a paragraph numbered by (ilfo, level) and
        /// return its effective number plus, when the level's number text is
        /// not reproducible from the marker kind alone, the composite label.
        public (ulong Number, string? Label) Next(ushort ilfo, ListDef list, int level)
        {
            level = Math.Min(level, Lists.Levels - 1);
            var def = list.Levels[level];
            bool firstUse = _overridden.Add((ilfo, level));
            if (!_state.TryGetValue(list.Lsid, out var state))
            {
                state = (new ulong[Lists.Levels], new bool[Lists.Levels]);
                _state[list.Lsid] = state;
            }
            var (values, started) = state;
            ulong value;
            // An LFO start-at override restarts the shared sequence at its
            // value the first time that LFO numbers this level.
            if (list.StartOverride[level] is { } s && firstUse) value = s;
            else if (started[level]) value = values[level] == ulong.MaxValue ? ulong.MaxValue : values[level] + 1;
            else value = def.Start;
            values[level] = value;
            started[level] = true;
            // Using this level restarts deeper levels according to their own
            // restart rules (fNoRestart/ilvlRestartLim).
            for (int deeper = level + 1; deeper < list.Levels.Length; deeper++)
            {
                bool triggered = list.Levels[deeper].Restart is not { } lim || (uint)level < lim;
                if (triggered) started[deeper] = false;
            }
            return (value, CompositeLabel(list, values, started, level));
        }
    }

    /// Render a level's number text against the current sequence values; null
    /// when it matches the default label the renderer produces anyway.
    private static string? CompositeLabel(ListDef list, ulong[] values, bool[] started, int level)
    {
        var def = list.Levels[level];
        if (def.Marker is not { } marker) return null;
        return Numbering.CompositeLabel(
            def.Pattern,
            marker,
            values[level],
            l => list.Levels[Math.Min(l, Lists.Levels - 1)].Marker ?? MarkerKind.Decimal,
            l =>
            {
                int k = Math.Min(l, Lists.Levels - 1);
                return started[k] ? values[k] : list.Levels[k].Start;
            });
    }

    // -----------------------------------------------------------------------
    // Assembly: text stream + formatting runs -> model.

    /// A paragraph's resolved properties: the style chain's contribution
    /// merged with the PAPX and any piece `Prm`.
    private sealed class EffectivePap
    {
        public ushort Istd;
        public PapDelta Effective = new();
    }

    private sealed class ParaBuilder
    {
        private readonly List<Inline> _inlines = [];
        private readonly List<FieldFrame> _fields = [];
        private readonly StringBuilder _text = new();
        private Style _style = Style.Plain;

        private void FlushText()
        {
            if (_text.Length == 0) return;
            string text = _text.ToString();
            _text.Clear();
            var inline = new Inline.Text(text, _style);
            PushToTarget(inline);
        }

        private void PushToTarget(Inline inline)
        {
            if (_fields.Count > 0)
            {
                var f = _fields[^1];
                if (!f.InResult) f.Instr += Inline.ToPlainText([inline]);
                else f.Inlines.Add(inline);
            }
            else
            {
                _inlines.Add(inline);
            }
        }

        public void PushChar(Rune c, Style style)
        {
            if (style != _style)
            {
                FlushText();
                _style = style;
            }
            if (c.Value <= 0xFFFF) _text.Append((char)c.Value);
            else _text.Append(c.ToString());
        }

        public void PushInline(Inline inline)
        {
            FlushText();
            if (_fields.Count > 0)
            {
                var f = _fields[^1];
                if (f.InResult) f.Inlines.Add(inline);
            }
            else
            {
                _inlines.Add(inline);
            }
        }

        public void FieldBegin()
        {
            FlushText();
            _fields.Add(new FieldFrame());
        }

        public void FieldSeparate()
        {
            FlushText();
            if (_fields.Count > 0) _fields[^1].InResult = true;
        }

        public void FieldEnd()
        {
            FlushText();
            if (_fields.Count == 0) return;
            var frame = _fields[^1];
            _fields.RemoveAt(_fields.Count - 1);
            foreach (var inline in Fields.FieldResult(frame.Instr, frame.Inlines))
            {
                if (_fields.Count > 0)
                {
                    var f = _fields[^1];
                    if (f.InResult) f.Inlines.Add(inline);
                }
                else
                {
                    _inlines.Add(inline);
                }
            }
        }

        public List<Inline> Finish()
        {
            FlushText();
            while (_fields.Count > 0) FieldEnd();
            return _inlines;
        }
    }

    private sealed class Assembler
    {
        private readonly TextStream _text;
        private readonly Runs _chpx;
        private readonly Runs _papx;
        private readonly Stylesheet _stylesheet;
        private readonly Lists _lists;
        private readonly List<byte[]> _prcs;
        private readonly List<Piece> _pieces;
        private readonly Dictionary<int, string> _noteRefs;
        private readonly Counters _counters = new();
        /// The Data stream, for `sprmCPicLocation` picture payloads.
        private readonly byte[] _data;
        public readonly AssetSink Assets = new();

        public Assembler(
            TextStream text,
            Runs chpx,
            Runs papx,
            Stylesheet stylesheet,
            Lists lists,
            List<byte[]> prcs,
            List<Piece> pieces,
            Dictionary<int, string> noteRefs,
            byte[] data)
        {
            _text = text;
            _chpx = chpx;
            _papx = papx;
            _stylesheet = stylesheet;
            _lists = lists;
            _prcs = prcs;
            _pieces = pieces;
            _noteRefs = noteRefs;
            _data = data;
        }

        public List<Block> BuildBlocks(int lo, int hi)
        {
            var blocks = new List<Block>();
            var listRun = new List<ListEntry>();
            var styled = new StyledRun();
            var cellBlocks = new List<Block>();
            var cellStyled = new StyledRun();
            var row = new List<List<Block>>();
            var tableRows = new List<DocRow>();
            var para = new ParaBuilder();

            int i = lo;
            int end = Math.Min(hi, _text.Chars.Count);
            while (i < end)
            {
                var c = _text.Chars[i];
                uint fc = _text.Fcs[i];
                if (_noteRefs.TryGetValue(i, out var noteId))
                {
                    para.PushInline(new Inline.NoteRef(noteId));
                    i++;
                    continue;
                }
                switch (c.Value)
                {
                    case 0x0D or 0x07 or 0x0C or 0x0E:
                    {
                        var pap = ResolvePap(fc, i);
                        var inlines = para.Finish();
                        para = new ParaBuilder();
                        bool isCellMark = c.Value == 0x07;
                        if ((pap.Effective.InTable ?? false) || isCellMark)
                        {
                            // A table is a hard boundary for top-level list and
                            // styled runs, even while its rows are accumulated.
                            styled.Flush(blocks);
                            ListAssembler.FlushList(blocks, listRun);
                            // Nested-table content (table depth > 1, inner
                            // cell/row terminators) flattens into the outer
                            // cell as paragraphs.
                            bool inner = (pap.Effective.Itap ?? 1) > 1
                                || (pap.Effective.InnerCell ?? false)
                                || (pap.Effective.InnerTtp ?? false);
                            if (inner)
                            {
                                EmitCellParagraph(pap, inlines, cellBlocks, cellStyled);
                            }
                            else if (isCellMark && (pap.Effective.Ttp ?? false))
                            {
                                cellStyled.Flush(cellBlocks);
                                // Row end: the TTP mark's PAPX carries the TAP
                                // (boundaries, merge flags, header row).
                                if (row.Count > 0)
                                {
                                    tableRows.Add(new DocRow { Cells = row, Tap = pap.Effective.Tap?.Clone() });
                                    row = [];
                                }
                            }
                            else if (isCellMark)
                            {
                                EmitCellParagraph(pap, inlines, cellBlocks, cellStyled);
                                cellStyled.Flush(cellBlocks);
                                row.Add(cellBlocks);
                                cellBlocks = [];
                            }
                            else
                            {
                                EmitCellParagraph(pap, inlines, cellBlocks, cellStyled);
                            }
                        }
                        else
                        {
                            FlushTable(blocks, tableRows, ref row, ref cellBlocks);
                            EmitParagraph(pap, inlines, blocks, listRun, styled);
                        }
                        break;
                    }
                    case 0x0B:
                        para.PushInline(new Inline.LineBreak());
                        break;
                    case 0x13:
                        para.FieldBegin();
                        break;
                    case 0x14:
                        para.FieldSeparate();
                        break;
                    case 0x15:
                        para.FieldEnd();
                        break;
                    case 0x09:
                        para.PushChar(new Rune(' '), CharStyle(fc, i));
                        break;
                    case 0x1E:
                        para.PushChar(new Rune('-'), CharStyle(fc, i));
                        break;
                    // Inline picture special character: extract the payload
                    // pointed at by sprmCPicLocation.
                    case 0x01:
                        if (PictureAt(fc) is { } image) para.PushInline(image);
                        break;
                    default:
                        if (!Rune.IsControl(c)) para.PushChar(c, CharStyle(fc, i));
                        break;
                }
                i++;
            }
            var tail = para.Finish();
            cellStyled.Flush(cellBlocks);
            FlushTable(blocks, tableRows, ref row, ref cellBlocks);
            if (!Inline.AreEmpty(tail))
            {
                styled.Flush(blocks);
                ListAssembler.FlushList(blocks, listRun);
                blocks.Add(new Block.Paragraph(tail));
            }
            styled.Flush(blocks);
            ListAssembler.FlushList(blocks, listRun);
            return blocks;
        }

        /// Effective character style in specification order: paragraph/character
        /// style chain -> CHPX (toggles vs the style base) -> piece Prm.
        private Style CharStyle(uint fc, int charIndex)
        {
            ushort paraIstd = _papx.Lookup(fc)?.Istd ?? 0;
            byte[] chpx = _chpx.Lookup(fc)?.Chpx ?? [];
            ushort istd = Sprm.ChpxIstd(chpx) ?? paraIstd;
            var baseStyle = _stylesheet.Get(istd).Chp;
            var style = Sprm.ApplyChpx(chpx, baseStyle, baseStyle);
            if (PiecePrm(charIndex) is { } piecePrc) style = Sprm.ApplyChpx(piecePrc, style, baseStyle);
            return style;
        }

        private byte[]? PiecePrm(int charIndex)
        {
            if (charIndex >= _text.PieceOf.Count) return null;
            int pieceIdx = (int)_text.PieceOf[charIndex];
            if (pieceIdx >= _pieces.Count) return null;
            if (_pieces[pieceIdx].PrmPrc is not { } prcIdx) return null;
            return prcIdx < _prcs.Count ? _prcs[prcIdx] : null;
        }

        /// Paragraph properties in specification order: style chain -> PAPX ->
        /// piece Prm.
        private EffectivePap ResolvePap(uint fc, int charIndex)
        {
            ushort istd;
            PapDelta papxDelta;
            if (_papx.Lookup(fc) is { } p)
            {
                istd = p.Istd;
                papxDelta = p.Pap.Clone();
            }
            else
            {
                istd = 0;
                papxDelta = new PapDelta();
            }
            var effective = _stylesheet.Get(istd).Pap.Clone().Merge(papxDelta);
            if (PiecePrm(charIndex) is { } prm)
            {
                var prmDelta = new PapDelta();
                Sprm.ApplyPapSprms(prm, [], prmDelta);
                effective = effective.Merge(prmDelta);
            }
            return new EffectivePap { Istd = istd, Effective = effective };
        }

        private void EmitParagraph(
            EffectivePap pap,
            List<Inline> inlines,
            List<Block> blocks,
            List<ListEntry> listRun,
            StyledRun styled)
        {
            var style = _stylesheet.Get(pap.Istd);
            // A styled container absorbs its blank paragraphs: they are the
            // blank lines of a code block.
            if (style.Block is { } blockStyle)
            {
                ListAssembler.FlushList(blocks, listRun);
                styled.Push(blockStyle, inlines, blocks);
                return;
            }
            if (Inline.AreEmpty(inlines))
            {
                styled.Flush(blocks);
                ListAssembler.FlushList(blocks, listRun);
                return;
            }
            byte? heading = style.Heading ?? pap.Effective.Outline?.Level;
            if (heading is { } level)
            {
                styled.Flush(blocks);
                ListAssembler.FlushList(blocks, listRun);
                var content = inlines;
                Delta.RebaseEmphasis(content, style.Chp);
                // A numbered heading advances its sequence and keeps its number
                // visible - headings have no native numbering in the output.
                if (HeadingLabel(pap) is { } label)
                {
                    content.Insert(0, new Inline.Text(label, Style.Plain));
                }
                blocks.Add(new Block.Heading(level, null, content));
                return;
            }
            // ilfo 0xF801 marks a paragraph whose list numbering is suppressed.
            ushort ilfo = pap.Effective.Ilfo ?? 0;
            if (ilfo != 0 && ilfo != 0xF801)
            {
                int ilvl = pap.Effective.Ilvl ?? 0;
                var list = _lists.Get(ilfo) ?? ListDef.Unknown(ilfo);
                var def = list.Levels[Math.Min(ilvl, Lists.Levels - 1)];
                if (def.Marker is { } marker)
                {
                    var (number, label) = marker.Ordered() ? _counters.Next(ilfo, list, ilvl) : (0ul, (string?)null);
                    styled.Flush(blocks);
                    listRun.Add(new ListEntry
                    {
                        Level = ilvl,
                        Key = new ListKey(list.Lsid, marker),
                        Number = number,
                        Label = label,
                        Blocks = [new Block.Paragraph(inlines)],
                    });
                    return;
                }
                // Marker "none": numbering suppressed, plain paragraph.
            }
            styled.Flush(blocks);
            ListAssembler.FlushList(blocks, listRun);
            blocks.Add(new Block.Paragraph(inlines));
        }

        /// Emit one paragraph into the current table cell. Styled runs are
        /// scoped to the cell and are flushed before ordinary cell content.
        private void EmitCellParagraph(EffectivePap pap, List<Inline> inlines, List<Block> blocks, StyledRun styled)
        {
            if (_stylesheet.Get(pap.Istd).Block is { } blockStyle)
            {
                styled.Push(blockStyle, inlines, blocks);
            }
            else
            {
                styled.Flush(blocks);
                if (!Inline.AreEmpty(inlines)) blocks.Add(new Block.Paragraph(inlines));
            }
        }

        /// Extract the inline picture whose PICF + OfficeArt data the character's
        /// CHPX points at (`sprmCPicLocation`), retaining it as an asset.
        /// Unsupported or unreachable payloads degrade with a log.
        private Inline? PictureAt(uint fc)
        {
            if (_chpx.Lookup(fc) is not { } props) return null;
            if (Sprm.ChpxPicLocation(props.Chpx) is not { } offset32) return null;
            long offset = offset32;
            if (offset > _data.Length - 6) return null;
            if (Binary.GetU32(_data, (int)offset) is not { } lcb32) return null;
            long lcb = lcb32;
            int cbHeader = Binary.GetU16(_data, (int)offset + 4) ?? 0;
            if (lcb > _data.Length - offset)
            {
                Log.Debug("picture data out of bounds in the Data stream");
                return null;
            }
            byte[] picf = _data[(int)offset..(int)(offset + lcb)];
            byte[] art = picf[Math.Min(cbHeader, picf.Length)..];
            if (OfficeArt.FirstBlip(art, (int)Package.Limits.MaxEntryBytes) is not { } blip)
            {
                Log.Debug("skipping picture with no supported blip payload");
                return null;
            }
            string part = $"data/pic{offset}.{blip.Extension}";
            var id = Assets.Add(blip.MediaType, part, blip.Bytes);
            return new Inline.Image("", new ImageSource.Asset(id));
        }

        /// The visible number label of a numbered heading paragraph, with its
        /// trailing separator; advances the list sequence.
        private string? HeadingLabel(EffectivePap pap)
        {
            ushort ilfo = pap.Effective.Ilfo ?? 0;
            if (ilfo == 0 || ilfo == 0xF801) return null;
            int ilvl = pap.Effective.Ilvl ?? 0;
            if (_lists.Get(ilfo) is not { } list) return null;
            var def = list.Levels[Math.Min(ilvl, Lists.Levels - 1)];
            if (def.Marker is not { } marker || !marker.Ordered()) return null;
            var (number, label) = _counters.Next(ilfo, list, ilvl);
            return $"{label ?? marker.Label(number)} ";
        }

        private static void FlushTable(
            List<Block> blocks,
            List<DocRow> tableRows,
            ref List<List<Block>> row,
            ref List<Block> cellBlocks)
        {
            if (cellBlocks.Count > 0)
            {
                row.Add(cellBlocks);
                cellBlocks = [];
            }
            if (row.Count > 0)
            {
                tableRows.Add(new DocRow { Cells = row, Tap = null });
                row = [];
            }
            if (tableRows.Count == 0) return;
            var rows = tableRows.Select(r => r.IntoGridRow()).ToList();
            tableRows.Clear();
            if (Grid.BuildEdgeTable(rows) is { } block) blocks.Add(block);
        }
    }

    /// One accumulated table row: cell contents plus the TAP from the row-end
    /// mark (absent for rows without `sprmTDefTable`).
    private sealed class DocRow
    {
        public List<List<Block>> Cells = [];
        public Tap? Tap;

        public GridRow IntoGridRow()
        {
            bool header = Tap?.Header ?? false;
            var tap = Tap ?? new Tap();
            var cells = new List<(List<Block> Blocks, CellProp Prop)>();
            for (int k = 0; k < Cells.Count; k++)
            {
                var tc = k < tap.Cells.Count ? tap.Cells[k] : default(TapCell);
                // Without a TAP boundary, a synthetic index-based edge keeps
                // the flat column behavior.
                long right = k + 1 < tap.Boundaries.Count ? tap.Boundaries[k + 1] : (k + 1L) * 1000;
                cells.Add((Cells[k], new CellProp
                {
                    MergeFirst = tc.HorzFirst,
                    MergeCont = tc.HorzCont,
                    VmergeFirst = tc.VertRestart,
                    VmergeCont = tc.VertCont,
                    Right = right,
                }));
            }
            return new GridRow { Cells = cells, Header = header };
        }
    }
}
