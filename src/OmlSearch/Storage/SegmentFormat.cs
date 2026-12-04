using System.Buffers.Binary;
using System.IO.Compression;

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

internal readonly struct SegmentHeader
{
    public const uint Magic = 0x324C4D4F; // "OML2" little-endian
    public const int FormatVersion = 2;
    public const int HeaderBytes = 512;
    public const int SectionCount = 15;
    public const int BlockSize = 128;

    public const int FlagNormalize = 1 << 0;
    public const int FlagFields = 1 << 1;
    public const int FlagHasPositions = 1 << 2;
    public const int FlagGlossaryExpanded = 1 << 3;
    public const int FlagHasVectors = 1 << 4;

    public uint MagicValue { get; init; }
    public int Version { get; init; }
    public int Flags { get; init; }
    public int DocCount { get; init; }
    public int TermCount { get; init; }
    public int VocabCount { get; init; }
    public int ExactKeyCount { get; init; }
    public int SymBucketCount { get; init; }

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
        if (version != FormatVersion)
        {
            throw new InvalidDataException($"Unsupported OML2 version {version}.");
        }

        var flags = BinaryPrimitives.ReadInt32LittleEndian(fileSpan[8..]);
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
        if (sections[(int)SegmentSection.SymBuckets].Length != (long)symCount * 16)
            throw new InvalidDataException("Corrupted SymBuckets section size.");

        var vectorDim = BinaryPrimitives.ReadInt32LittleEndian(fileSpan[352..]);
        var vectorQuantType = BinaryPrimitives.ReadInt32LittleEndian(fileSpan[356..]);
        var vecDataOff = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[360..]);
        var vecDataLen = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[368..]);
        var vecModelOff = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[376..]);
        var vecModelLen = BinaryPrimitives.ReadInt64LittleEndian(fileSpan[384..]);

        if (vectorDim < 0)
            throw new InvalidDataException("Negative VectorDim in OML2 header.");
        if (vecDataLen > 0 && (vecDataOff < HeaderBytes || vecDataOff > fileLength || vecDataLen > fileLength - vecDataOff))
            throw new InvalidDataException("Corrupted VectorData section bounds.");
        if (vecModelLen > 0 && (vecModelOff < HeaderBytes || vecModelOff > fileLength || vecModelLen > fileLength - vecModelOff))
            throw new InvalidDataException("Corrupted VectorModelId section bounds.");
        if (vectorDim > 0 && vecDataLen != (long)docCount * (4 + vectorDim))
            throw new InvalidDataException("Corrupted VectorData size for DocCount and VectorDim.");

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
        };
    }
}
