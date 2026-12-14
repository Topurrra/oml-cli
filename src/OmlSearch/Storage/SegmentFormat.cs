using System.Buffers.Binary;

namespace OmlSearch.Storage;

internal enum SegmentSection
{
    DocMeta = 0,
    DocBlob = 1,
    TermDictIndex = 2,
    TermDictBytes = 3,
    TermMeta = 4,
    BlockIndex = 5,
    Postings = 6,
    ExactIndex = 7,
    ExactBytes = 8,
    ExactPostings = 9,
    VocabIndex = 10,
    VocabBytes = 11,
    SymBuckets = 12,
    SymPool = 13,
    Signature = 14,
}

internal readonly record struct SectionSlice(long Offset, long Length);

/// <summary>
/// v3 SymSpell delete table. SymBuckets = directory int32[2^D + 1] (first bucket per top-D-bit hash prefix),
/// then uint32 value per bucket (vid, or PoolFlag | pool int offset of [count, vid...]), then uint16 key per bucket
/// (the 16 hash bits below the prefix). Buckets are sorted by full 64-bit hash, one per distinct hash, exactly as
/// in v2; only D + 16 hash bits are kept, so a lookup can also return a colliding bucket, and the reader verifies
/// each candidate (the probe must be an allowed delete variant of the word) before using it.
/// </summary>
internal static class SymLayout
{
    public const int MaxDirBits = 16;
    public const uint PoolFlag = 0x80000000u;

    /// <summary>About one bucket per directory slot, at most 2^16 slots (256 KB).</summary>
    public static int DirBitsFor(int bucketCount) =>
        bucketCount <= 1
            ? 0
            : Math.Min(
                MaxDirBits, 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)(bucketCount - 1)));

    public static int Prefix(ulong hash, int dirBits) => dirBits == 0 ? 0 : (int)(hash >> (64 - dirBits));

    public static ushort Key(ulong hash, int dirBits) => (ushort)(hash >> (48 - dirBits));

    public static long BucketsBytes(long bucketCount, int dirBits) => (((1L << dirBits) + 1) * 4) + (bucketCount * 6);
}

internal readonly struct SegmentHeader
{
    public const uint Magic = 0x324C4D4F; // "OML2" little-endian

    /// <summary>
    /// Written version. v3 (S3) stores the SymSpell delete table compactly (<see cref="SymLayout"/>); v2 files
    /// (16-byte hash buckets) are still read.
    /// </summary>
    public const int FormatVersion = 4;
    public const int MinReadableVersion = 2;

    /// <summary>
    /// v5 (S16b, opt-in with <see cref="Models.SearchOptions.BitpackPostings"/>): v4 plus
    /// <see cref="FlagBitpackedPostings"/>.
    /// Written only when asked for, so builds that read up to v4 refuse such a file with their version message instead
    /// of misreading its postings. Default writes stay v4.
    /// </summary>
    public const int BitpackVersion = 5;

    /// <summary>
    /// v6 (S18b, opt-in with <see cref="Models.SearchOptions.PositionTable"/>): v4 or v5 plus
    /// <see cref="FlagPositionTable"/>.
    /// Written only when asked for, so builds that read up to v5 refuse such a file with their version message.
    /// </summary>
    public const int PositionTableVersion = 6;

    /// <summary>
    /// v7 (S20, opt-in with <see cref="Models.SearchOptions.IndexMetadata"/>): any of v4-v6 plus <see
    /// cref="FlagMetaIndex"/> and the
    /// metadata column section named in header bytes 400..415 (see <see cref="MetaColumnsBuilder"/>). Written only when
    /// asked for.
    /// </summary>
    public const int MetaIndexVersion = 7;

    /// <summary>
    /// v8 (S22, opt-in with <see cref="Models.SearchOptions.BinaryVectors"/>): any of v4-v7 plus <see
    /// cref="FlagVectorBits"/> and the 1-bit
    /// vector code section named in header bytes 416..431 (<c>ceil(dim / 64) * 8</c> bytes per document: bit i is set
    /// when component i is positive).
    /// </summary>
    public const int VectorBitsVersion = 8;

    /// <summary>
    /// v9 (default since R11, <see cref="Models.SearchOptions.StoreSymSpellTable"/> false): any of v4-v8 plus <see
    /// cref="FlagNoSymTable"/>
    /// and <see cref="FlagLazySymTable"/>. The typo table is not stored; every reader builds the identical table on the
    /// first query that
    /// needs a typo correction. The bump makes builds that read up to v8 refuse such a file with their version message
    /// instead of
    /// answering without typo corrections.
    /// </summary>
    public const int LazySymVersion = 9;

    /// <summary>Newest version this build reads.</summary>
    public const int MaxReadableVersion = LazySymVersion;

    /// <summary>v6: blocks with fewer postings than this carry no position table (their positions are
    /// walked).</summary>
    public const int PositionTableMinDocs = 16;
    public const int HeaderBytes = 512;
    public const int SectionCount = 15;
    public const int BlockSize = 128;

    public const int FlagNormalize = 1 << 0;
    public const int FlagFields = 1 << 1;
    public const int FlagHasPositions = 1 << 2;
    public const int FlagGlossaryExpanded = 1 << 3;
    public const int FlagHasVectors = 1 << 4;

    /// <summary>v4: terms were produced with <see cref="Text.AnalyzerMode.Scripts"/> (CJK bigrams, Georgian
    /// stemmer).</summary>
    public const int FlagScripts = 1 << 5;

    /// <summary>v4: stems were produced with <see cref="Text.AnalyzerMode.FoldDiacritics"/>.</summary>
    public const int FlagFoldDiacritics = 1 << 6;

    /// <summary>v4: at least one stored document carries metadata fields (a trailer in its blob).</summary>
    public const int FlagHasMetadata = 1 << 7;

    /// <summary>How terms in this segment were analyzed; queries must use the same mode. v2/v3 files: always
    /// None.</summary>
    public Text.AnalyzerMode AnalyzerMode =>
        ((Flags & FlagScripts) != 0 ? Text.AnalyzerMode.Scripts : Text.AnalyzerMode.None) |
        ((Flags & FlagFoldDiacritics) != 0 ? Text.AnalyzerMode.FoldDiacritics : Text.AnalyzerMode.None);

    /// <summary>
    /// At least one stored document has <see cref="Models.SearchDocument.LexicalKeys"/>: every blob then ends with a
    /// metadata count (possibly 0) and the lexical keys string. Readers that predate it ignore the trailer.
    /// </summary>
    public const int FlagHasLexicalKeys = 1 << 8;

    /// <summary>The segment was written without its SymSpell table
    /// (<see cref="Models.SearchOptions.BuildSymSpellTable"/> false).</summary>
    public const int FlagNoSymTable = 1 << 9;

    /// <summary>Each stored body is a raw Deflate stream
    /// (<see cref="Models.SearchOptions.CompressStoredText"/>).</summary>
    public const int FlagCompressedBody = 1 << 10;

    /// <summary>
    /// v5: every full posting block (128 postings) stores its document-id deltas and the three term frequencies
    /// bit-packed (<see cref="BitPack"/>): count byte 128, four width bytes (delta, title, keys, body), the four
    /// packed groups, then the positions exactly as before. Shorter blocks keep the varint layout.
    /// </summary>
    public const int FlagBitpackedPostings = 1 << 11;

    public bool BitpackedPostings => (Flags & FlagBitpackedPostings) != 0;

    /// <summary>
    /// v6: every posting block of at least <see cref="PositionTableMinDocs"/> postings stores, between its
    /// doc/frequency part (varint or bitpacked) and its positions, a table of where groups of postings' positions
    /// end: one width byte <c>w</c> (0..32), one shift byte <c>s</c> (0..7), then for each group of <c>2^s</c>
    /// postings (the last may be shorter) the end offset of its last posting's positions as a <c>w</c>-bit value,
    /// packed LSB first one after another (entry <c>j</c> at bits <c>[j * w, j * w + w)</c>), padded to whole bytes.
    /// Offsets count from the first byte after the table; the last one equals the length of the positions, which
    /// run to the end of the block. The positions themselves are stored exactly as before, so a cursor jumps to a
    /// posting's group and walks at most <c>2^s - 1</c> postings' positions instead of all before it.
    /// </summary>
    public const int FlagPositionTable = 1 << 12;

    /// <summary>
    /// The shift v6 writers use (postings per table entry = 2^shift). S18b, 300k game, kcycles/query: shift 0, 1 and
    /// 2 cost TOP_10 854 / 841 / 854 and COUNT 427 / 422 / 435 (v5: 925 / 476) for +15.3% / +7.8% / +4.0% postings
    /// bytes.
    /// </summary>
    public const int DefaultPositionTableShift = 1;

    public bool PositionTable => (Flags & FlagPositionTable) != 0;

    /// <summary>v7: the file carries the metadata column section (<see cref="MetaColumns"/>).</summary>
    public const int FlagMetaIndex = 1 << 13;

    public bool HasMetaIndex => (Flags & FlagMetaIndex) != 0;

    /// <summary>v8: the file carries the 1-bit vector codes (<see cref="VectorBits"/>).</summary>
    public const int FlagVectorBits = 1 << 14;

    public bool HasVectorBits => (Flags & FlagVectorBits) != 0 && VectorDim > 0;

    /// <summary>v9: no typo table is stored (<see cref="FlagNoSymTable"/> is set too) and readers build it on first
    /// use.</summary>
    public const int FlagLazySymTable = 1 << 15;

    /// <summary>v9: the typo table is built by the reader on the first query that needs it.</summary>
    public bool LazySymTable => (Flags & FlagLazySymTable) != 0;

    /// <summary>Bytes of the 1-bit code of one vector of <paramref name="dim"/> dimensions.</summary>
    public static int VectorBitsStride(int dim) => ((dim + 63) >> 6) * 8;

    public bool NoSymTable => (Flags & FlagNoSymTable) != 0;

    public bool CompressedBody => (Flags & FlagCompressedBody) != 0;

    public bool HasMetadata => (Flags & FlagHasMetadata) != 0;

    public bool HasLexicalKeys => (Flags & FlagHasLexicalKeys) != 0;

    public uint MagicValue { get; init; }
    public int Version { get; init; }
    public int Flags { get; init; }
    public int DocCount { get; init; }
    public int TermCount { get; init; }
    public int VocabCount { get; init; }
    public int ExactKeyCount { get; init; }
    public int SymBucketCount { get; init; }

    /// <summary>v3 only: number of hash top bits indexed by the SymSpell bucket directory.</summary>
    public int SymDirBits { get; init; }

    public double AvgLenTitle { get; init; }
    public double AvgLenKeys { get; init; }
    public double AvgLenBody { get; init; }

    public double BuildTitleWeight { get; init; }
    public double BuildKeysWeight { get; init; }
    public double BuildBodyWeight { get; init; }
    public double BuildK1 { get; init; }
    public double BuildTitleB { get; init; }
    public double BuildKeysB { get; init; }
    public double BuildBodyB { get; init; }

    public SectionSlice[] Sections { get; init; }

    public int VectorDim { get; init; }
    public int VectorQuantType { get; init; }
    public SectionSlice VectorData { get; init; }
    public SectionSlice VectorModelId { get; init; }

    /// <summary>v7: the metadata column section (header bytes 400..415); empty without <see
    /// cref="FlagMetaIndex"/>.</summary>
    public SectionSlice MetaColumns { get; init; }

    /// <summary>v8: the 1-bit vector codes (header bytes 416..431); empty without <see
    /// cref="FlagVectorBits"/>.</summary>
    public SectionSlice VectorBits { get; init; }

    public SectionSlice Section(SegmentSection s) => Sections[(int)s];

    public bool Normalize => (Flags & FlagNormalize) != 0;
    public bool Fields => (Flags & FlagFields) != 0;
    public bool HasPositions => (Flags & FlagHasPositions) != 0;
    public bool HasVectors => (Flags & FlagHasVectors) != 0 && VectorDim > 0;

    public void WriteTo(Span<byte> dest)
    {
        dest[..HeaderBytes].Clear();
        BinaryPrimitives.WriteUInt32LittleEndian(dest[0..], MagicValue);
        BinaryPrimitives.WriteInt32LittleEndian(dest[4..], Version);
        BinaryPrimitives.WriteInt32LittleEndian(dest[8..], Flags);
        BinaryPrimitives.WriteInt32LittleEndian(dest[12..], DocCount);
        BinaryPrimitives.WriteInt32LittleEndian(dest[16..], TermCount);
        BinaryPrimitives.WriteInt32LittleEndian(dest[20..], VocabCount);
        BinaryPrimitives.WriteInt32LittleEndian(dest[24..], ExactKeyCount);
        BinaryPrimitives.WriteInt32LittleEndian(dest[28..], SymBucketCount);

        BinaryPrimitives.WriteDoubleLittleEndian(dest[32..], AvgLenTitle);
        BinaryPrimitives.WriteDoubleLittleEndian(dest[40..], AvgLenKeys);
        BinaryPrimitives.WriteDoubleLittleEndian(dest[48..], AvgLenBody);

        BinaryPrimitives.WriteDoubleLittleEndian(dest[56..], BuildTitleWeight);
        BinaryPrimitives.WriteDoubleLittleEndian(dest[64..], BuildKeysWeight);
        BinaryPrimitives.WriteDoubleLittleEndian(dest[72..], BuildBodyWeight);
        BinaryPrimitives.WriteDoubleLittleEndian(dest[80..], BuildK1);
        BinaryPrimitives.WriteDoubleLittleEndian(dest[88..], BuildTitleB);
        BinaryPrimitives.WriteDoubleLittleEndian(dest[96..], BuildKeysB);
        BinaryPrimitives.WriteDoubleLittleEndian(dest[104..], BuildBodyB);

        var pos = 112;
        for (var i = 0; i < SectionCount; i++)
        {
            BinaryPrimitives.WriteInt64LittleEndian(dest[pos..], Sections[i].Offset);
            BinaryPrimitives.WriteInt64LittleEndian(dest[(pos + 8)..], Sections[i].Length);
            pos += 16;
        }

        // Bytes 352..391: backward-compatible Phase 2 quantized vector header fields
        BinaryPrimitives.WriteInt32LittleEndian(dest[352..], VectorDim);
        BinaryPrimitives.WriteInt32LittleEndian(dest[356..], VectorQuantType);
        BinaryPrimitives.WriteInt64LittleEndian(dest[360..], VectorData.Offset);
        BinaryPrimitives.WriteInt64LittleEndian(dest[368..], VectorData.Length);
        BinaryPrimitives.WriteInt64LittleEndian(dest[376..], VectorModelId.Offset);
        BinaryPrimitives.WriteInt64LittleEndian(dest[384..], VectorModelId.Length);

        // Bytes 392..395: v3 SymSpell directory bits
        BinaryPrimitives.WriteInt32LittleEndian(dest[392..], SymDirBits);

        // Bytes 400..415: v7 metadata column section
        BinaryPrimitives.WriteInt64LittleEndian(dest[400..], MetaColumns.Offset);
        BinaryPrimitives.WriteInt64LittleEndian(dest[408..], MetaColumns.Length);

        // Bytes 416..431: v8 1-bit vector codes
        BinaryPrimitives.WriteInt64LittleEndian(dest[416..], VectorBits.Offset);
        BinaryPrimitives.WriteInt64LittleEndian(dest[424..], VectorBits.Length);
    }

    public static SegmentHeader ReadAndValidate(ReadOnlySpan<byte> fileSpan, long fileLength)
    {
        if (fileLength < HeaderBytes || fileSpan.Length < HeaderBytes)
        {
            throw new InvalidDataException("Segment file is shorter than the OML2 header.");
        }

        var magic = BinaryPrimitives.ReadUInt32LittleEndian(fileSpan[0..]);
        if (magic != Magic)
        {
            throw new InvalidDataException($"Invalid OML2 magic header (0x{magic:X8}).");
        }

        var version = BinaryPrimitives.ReadInt32LittleEndian(fileSpan[4..]);
        if (version < MinReadableVersion || version > MaxReadableVersion)
        {
            throw new InvalidDataException(
                $"Unsupported OML2 index version {version} (this build reads {MinReadableVersion} to " +
                    $"{MaxReadableVersion}). " +
                "Rebuild the index with this version: omlsearch index <folder> --out <file>.");
        }

        var flags = BinaryPrimitives.ReadInt32LittleEndian(fileSpan[8..]);
        if ((flags & FlagBitpackedPostings) != 0 && version < BitpackVersion)
        {
            throw new InvalidDataException(
                $"Corrupted OML2 header: bitpacked postings flag in a version {version} index.");
        }

        if ((flags & FlagPositionTable) != 0 && version < PositionTableVersion)
        {
            throw new InvalidDataException(
                $"Corrupted OML2 header: position table flag in a version {version} index.");
        }
        if ((flags & FlagMetaIndex) != 0 && version < MetaIndexVersion)
        {
            throw new InvalidDataException($"Corrupted OML2 header: metadata index flag in a version {version} index.");
        }

        if ((flags & FlagVectorBits) != 0 && version < VectorBitsVersion)
        {
            throw new InvalidDataException($"Corrupted OML2 header: vector bits flag in a version {version} index.");
        }

        if ((flags & FlagLazySymTable) != 0 && (version < LazySymVersion || (flags & FlagNoSymTable) == 0))
        {
            throw new InvalidDataException(
                $"Corrupted OML2 header: lazy typo table flag in a version {version} index or with a stored table.");
        }

        var docCount = BinaryPrimitives.ReadInt32LittleEndian(fileSpan[12..]);
        var termCount = BinaryPrimitives.ReadInt32LittleEndian(fileSpan[16..]);
        var vocabCount = BinaryPrimitives.ReadInt32LittleEndian(fileSpan[20..]);
        var exactCount = BinaryPrimitives.ReadInt32LittleEndian(fileSpan[24..]);
        var symCount = BinaryPrimitives.ReadInt32LittleEndian(fileSpan[28..]);

        if (docCount < 0 || termCount < 0 || vocabCount < 0 || exactCount < 0 || symCount < 0)
        {
            throw new InvalidDataException("Negative count in OML2 header.");
        }

        var avgT = BinaryPrimitives.ReadDoubleLittleEndian(fileSpan[32..]);
        var avgK = BinaryPrimitives.ReadDoubleLittleEndian(fileSpan[40..]);
        var avgB = BinaryPrimitives.ReadDoubleLittleEndian(fileSpan[48..]);

        var wT = BinaryPrimitives.ReadDoubleLittleEndian(fileSpan[56..]);
        var wK = BinaryPrimitives.ReadDoubleLittleEndian(fileSpan[64..]);
        var wB = BinaryPrimitives.ReadDoubleLittleEndian(fileSpan[72..]);
        var k1 = BinaryPrimitives.ReadDoubleLittleEndian(fileSpan[80..]);
        var bT = BinaryPrimitives.ReadDoubleLittleEndian(fileSpan[88..]);
        var bK = BinaryPrimitives.ReadDoubleLittleEndian(fileSpan[96..]);
        var bB = BinaryPrimitives.ReadDoubleLittleEndian(fileSpan[104..]);

        var sections = new SectionSlice[SectionCount];
        var pos = 112;
        for (var i = 0; i < SectionCount; i++)
        {
            var off = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[pos..]);
            var len = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[(pos + 8)..]);
            pos += 16;

            if (off < HeaderBytes && len > 0 || off < 0 || len < 0 || off > fileLength || len > fileLength - off)
            {
                throw new InvalidDataException($"Corrupted OML2 section bounds for section {i} ({off}, {len}).");
            }

            sections[i] = new SectionSlice(off, len);
        }

        // Exact structural table-length checks before any indexed access
        if (sections[(int)SegmentSection.DocMeta].Length != (long)docCount * 24)
            throw new InvalidDataException("Corrupted DocMeta section size.");
        if (sections[(int)SegmentSection.TermDictIndex].Length != (long)termCount * 8)
            throw new InvalidDataException("Corrupted TermDictIndex section size.");
        if (sections[(int)SegmentSection.TermMeta].Length != (long)termCount * 24)
            throw new InvalidDataException("Corrupted TermMeta section size.");
        if (sections[(int)SegmentSection.ExactIndex].Length != (long)exactCount * 16)
            throw new InvalidDataException("Corrupted ExactIndex section size.");
        if (sections[(int)SegmentSection.VocabIndex].Length != (long)vocabCount * 16)
            throw new InvalidDataException("Corrupted VocabIndex section size.");
        var symDirBits = 0;
        if (version >= 3)
        {
            symDirBits = BinaryPrimitives.ReadInt32LittleEndian(fileSpan[392..]);
            if (symDirBits < 0 || symDirBits > SymLayout.MaxDirBits)
                throw new InvalidDataException("Corrupted SymSpell directory bits.");
            if (sections[(int)SegmentSection.SymBuckets].Length != SymLayout.BucketsBytes(symCount, symDirBits))
                throw new InvalidDataException("Corrupted SymBuckets section size.");
            if (sections[(int)SegmentSection.SymPool].Length % 4 != 0)
                throw new InvalidDataException("Corrupted SymPool section size.");
        }
        else if (sections[(int)SegmentSection.SymBuckets].Length != (long)symCount * 16)
        {
            throw new InvalidDataException("Corrupted SymBuckets section size.");
        }

        var vectorDim = BinaryPrimitives.ReadInt32LittleEndian(fileSpan[352..]);
        var vectorQuantType = BinaryPrimitives.ReadInt32LittleEndian(fileSpan[356..]);
        var vecDataOff = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[360..]);
        var vecDataLen = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[368..]);
        var vecModelOff = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[376..]);
        var vecModelLen = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[384..]);

        if (vectorDim < 0)
            throw new InvalidDataException("Negative VectorDim in OML2 header.");
        if (vecDataLen > 0
            && (vecDataOff < HeaderBytes || vecDataOff > fileLength || vecDataLen > fileLength - vecDataOff))
            throw new InvalidDataException("Corrupted VectorData section bounds.");
        if (vecModelLen > 0
            && (vecModelOff < HeaderBytes || vecModelOff > fileLength || vecModelLen > fileLength - vecModelOff))
            throw new InvalidDataException("Corrupted VectorModelId section bounds.");
        if (vectorDim > 0 && vecDataLen != (long)docCount * (4 + vectorDim))
            throw new InvalidDataException("Corrupted VectorData size for DocCount and VectorDim.");

        var metaOff = 0L;
        var metaLen = 0L;
        if ((flags & FlagMetaIndex) != 0)
        {
            metaOff = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[400..]);
            metaLen = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[408..]);
            if (metaOff < HeaderBytes || metaOff > fileLength || metaLen < 0 || metaLen > fileLength - metaOff
                || metaLen > int.MaxValue)
                throw new InvalidDataException("Corrupted metadata column section bounds.");
        }

        var bitsOff = 0L;
        var bitsLen = 0L;
        if ((flags & FlagVectorBits) != 0)
        {
            bitsOff = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[416..]);
            bitsLen = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[424..]);
            if (vectorDim <= 0 || bitsOff < HeaderBytes || bitsOff > fileLength || bitsLen < 0
                || bitsLen > fileLength - bitsOff
                || bitsLen != (long)docCount * VectorBitsStride(vectorDim))
                throw new InvalidDataException("Corrupted vector bits section.");
        }

        return new SegmentHeader
        {
            MagicValue = magic,
            Version = version,
            Flags = flags,
            DocCount = docCount,
            TermCount = termCount,
            VocabCount = vocabCount,
            ExactKeyCount = exactCount,
            SymBucketCount = symCount,
            SymDirBits = symDirBits,
            AvgLenTitle = avgT,
            AvgLenKeys = avgK,
            AvgLenBody = avgB,
            BuildTitleWeight = wT,
            BuildKeysWeight = wK,
            BuildBodyWeight = wB,
            BuildK1 = k1,
            BuildTitleB = bT,
            BuildKeysB = bK,
            BuildBodyB = bB,
            Sections = sections,
            VectorDim = vectorDim,
            VectorQuantType = vectorQuantType,
            VectorData = new SectionSlice(vecDataOff, vecDataLen),
            VectorModelId = new SectionSlice(vecModelOff, vecModelLen),
            MetaColumns = new SectionSlice(metaOff, metaLen),
            VectorBits = new SectionSlice(bitsOff, bitsLen),
        };
    }
}
