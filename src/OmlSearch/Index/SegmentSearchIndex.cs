using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Text;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;

namespace OmlSearch.Index;

internal sealed class GlobalSearchStats(
    int totalDocs,
    double avgLenTitle,
    double avgLenKeys,
    double avgLenBody,
    Dictionary<string, int> globalDf)
{
    public int TotalDocs { get; } = totalDocs;
    public double AvgLenTitle { get; } = avgLenTitle;
    public double AvgLenKeys { get; } = avgLenKeys;
    public double AvgLenBody { get; } = avgLenBody;
    public Dictionary<string, int> GlobalDf { get; } = globalDf;

    /// <summary>
    /// Typo corrections chosen over all sources together (as one segment holding every document would choose them),
    /// by raw query token. Null when the query has no token to correct, or for a single segment.
    /// </summary>
    public Dictionary<string, string[]>? TypoPicks { get; set; }
}

/// <summary>
/// Phase 1 zero-copy memory-mapped search engine using OML2 binary segments,
/// delta-varint postings, Block-Max WAND early termination, positional phrases, and SymSpell fuzzy lookup.
/// </summary>
public sealed partial class SegmentSearchIndex : ISearchEngine
{
    private readonly MmapBuffer _buffer;
    private readonly SegmentHeader _header;
    private SearchOptions _options;
    private CompiledDomainPack _domain;
    private bool _disposed;

    private SegmentSearchIndex(MmapBuffer buffer, SegmentHeader header, SearchOptions options)
    {
        _buffer = buffer;
        _header = header;
        _options = options;
        _domain = new CompiledDomainPack(options.DomainPack);
    }

    /// <summary>Set when opened from a file; locates the optional SymSpell cache file.</summary>
    private string? _path;

    /// <summary>How this segment's terms were analyzed (from the header); queries and snippets must match it.</summary>
    private AnalyzerMode Mode => _header.AnalyzerMode;

    public int Count => _header.DocCount;
    public SearchOptions Options => _options;
    internal double AvgLenTitle => _header.AvgLenTitle;
    internal double AvgLenKeys => _header.AvgLenKeys;
    internal double AvgLenBody => _header.AvgLenBody;

    /// <summary>Tests: score every matching document on the filtered / required / multi-source paths (no top-list pruning).</summary>
    internal bool ForceExhaustiveScan { get; set; }

    private static long s_exactScanFallbacks;

    /// <summary>Benchmarks: how many pruned scans had to be redone exhaustively (process-wide).</summary>
    internal static long ExactScanFallbacks => Interlocked.Read(ref s_exactScanFallbacks);

    /// <summary>Tests and benchmarks: CountMatches walks every matching document (before S15a).</summary>
    internal static bool LegacyCountWalk { get; set; }

    /// <summary>Tests and benchmarks: candidate lists and the scan's heap start at their full size (before S17).</summary>
    internal static bool LegacyCapacity { get; set; }

    /// <summary>Tests and benchmarks: AdvanceTo reads the block header and steps through the block one id at a time (before S17).</summary>
    internal static bool LegacyAdvance { get; set; }

    /// <summary>Tests and benchmarks: passed position lists are skipped 16 bytes at a time with a per-position loop (before S17).</summary>
    internal static bool LegacySkipPositions { get; set; }

    /// <summary>Tests and benchmarks: v6 position tables are checked but not used; positions are walked as in v5.</summary>
    internal static bool LegacyPositionTable { get; set; }

    /// <summary>Semantic top-list key: cosine, then the smaller document id wins a tie (it is kept, the larger is evicted).</summary>
    private readonly record struct SemKey(float Cos, int DocId) : IComparable<SemKey>
    {
        public int CompareTo(SemKey other)
        {
            var cmp = Cos.CompareTo(other.Cos);
            return cmp != 0 ? cmp : other.DocId.CompareTo(DocId);
        }
    }

    /// <summary>Tests: the semantic scan of large segments with a priority queue per shard (the code before S11).</summary>
    internal static bool LegacySemanticScan { get; set; }

    private readonly record struct MinHeapKey(double Score, int DocId) : IComparable<MinHeapKey>
    {
        public int CompareTo(MinHeapKey other)
        {
            var cmp = Score.CompareTo(other.Score);
            // Larger DocId compares smaller so it sits at the min-heap root and is evicted first on score ties.
            return cmp != 0 ? cmp : other.DocId.CompareTo(DocId);
        }
    }

    /// <summary>Tests: the ranked hybrid scan of a store's source on one thread (before S11).</summary>
    internal static bool LegacyDenseScan { get; set; }

    private IdMemo? _idMemo;

    /// <summary>Segments with more documents than this never cache their decoded ids (about 45 bytes per document).</summary>
    internal const int MaxCachedIdDocs = 262_144;

    private string[]? _decodedIds;
    private int _unkeyedGates;
    private readonly object _decodedIdsLock = new();

    /// <summary>Bytes held by the decoded id cache (0 until the second search with an unkeyed id filter).</summary>
    internal long DecodedIdCacheBytes => Volatile.Read(ref _decodedIds) is { } a ? a.Sum(static s => 24L + 2 * s.Length) + 8L * a.Length : 0;

    /// <summary>Tests: never remember id filter answers (every document asks the filter, as before S11).</summary>
    internal static bool DisableIdMemo { get; set; }

    /// <summary>Tests: every pruning bound carries the full proximity bonus (before S13).</summary>
    internal static bool LegacyProximitySlack { get; set; }

    /// <summary>Tests: the pruned union scan walks WAND pivots as before S13 (no block-max MaxScore).</summary>
    internal static bool LegacyUnionScan { get; set; }

    /// <summary>Tests: decode posting blocks through bounds-checked spans only (before S13).</summary>
    internal static bool SafeDecode { get; set; }

    /// <summary>Tests and benchmarks: a cursor decodes and stores the positions of every document it passed in a block (before S15a).</summary>
    internal static bool StorePassedPositions { get; set; }

    /// <summary>How many postings ahead a cursor prefetches the document lengths that scoring reads (0 = off).</summary>
    internal static int PrefetchAhead = 6;

    /// <summary>Tests: a lexical one-segment search with one or two cursors keeps the plain WAND scan (before S13).</summary>
    internal static bool LegacyWandScan { get; set; }

    private SymTable? _lazySym;
    private readonly object _lazySymLock = new();

    /// <summary>Tests: build every excluded-document set up front as before S12 (no skipping).</summary>
    internal static bool EagerExclusion { get; set; }

    /// <summary>A looked-up term and its id (-1: not in this segment); entries are replaced whole, so readers need no lock.</summary>
    private sealed class TermIdEntry(string term, int id)
    {
        public readonly string Term = term;
        public readonly int Id = id;
    }

    /// <summary>
    /// The last terms looked up, by hash slot: one query asks for the same few terms 4 to 6 times per segment (statistics,
    /// expansion, cursors, proximity, required terms). Ids depend only on the file, so a hit returns what the search gives.
    /// </summary>
    private readonly TermIdEntry?[] _termIdMemo = new TermIdEntry?[TermIdMemoSize];

    private const int TermIdMemoSize = 64;

    /// <summary>Tests and benchmarks: every term lookup searches the dictionary (before S15a).</summary>
    internal static bool NoTermIdMemo { get; set; }

    /// <summary>Tests and benchmarks: hits carry their body decoded (before S15a).</summary>
    internal static bool EagerBodies { get; set; }

    /// <summary>A semantic scan started before the lexical scan: the query vector and the running shard scan (null when the vector is empty).</summary>
    private sealed record EarlySemantic(sbyte[]? QVec, float QScale, Task<SemanticTops>? Tops);

    /// <summary>The best <c>rawLimit</c> cosines of each shard, packed as <see cref="SemOrderKey"/>, plus every cosine by document.</summary>
    private sealed class SemanticTops(float[] cosAll, ulong[] tops, int count) : IDisposable
    {
        public float[] CosAll { get; } = cosAll;

        public ulong[] Tops { get; } = tops;

        public int Count { get; } = count;

        public void Dispose()
        {
            ArrayPool<float>.Shared.Return(CosAll);
            ArrayPool<ulong>.Shared.Return(Tops);
        }
    }

    private readonly record struct TermMetaEntry(
        int Df,
        float TermMaxScore,
        int BlockStartIndex,
        int BlockCount,
        long PostingsByteOffset);
}
