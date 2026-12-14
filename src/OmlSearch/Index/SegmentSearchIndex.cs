using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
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
        _meta = header.HasMetaIndex ? MetaColumns.Open(buffer.Span, header.MetaColumns, header.DocCount) : null;
    }

    /// <summary>The v7 metadata columns, or null for an index written without them.</summary>
    private readonly MetaColumns? _meta;

    /// <summary>True when this segment stores the metadata column index (format v7).</summary>
    internal bool HasMetaIndex => _meta is not null;

    /// <summary>Set when opened from a file; locates the optional SymSpell cache file.</summary>
    private string? _path;

    /// <summary>How this segment's terms were analyzed (from the header); queries and snippets must match it.</summary>
    private AnalyzerMode Mode => _header.AnalyzerMode;

    public int Count => _header.DocCount;
    public SearchOptions Options => _options;
    internal double AvgLenTitle => _header.AvgLenTitle;
    internal double AvgLenKeys => _header.AvgLenKeys;
    internal double AvgLenBody => _header.AvgLenBody;

    /// <summary>Tests: score every matching document on the filtered / required / multi-source paths
    /// (no top-list pruning).</summary>
    internal bool ForceExhaustiveScan { get; set; }

    [ThreadStatic]
    private static long t_daatWandScans;

    /// <summary>Tests and benchmarks: how many Block-Max WAND scans the calling thread ran (a single-segment search
    /// runs on its caller).</summary>
    internal static long DaatWandScans => t_daatWandScans;

    private static long s_exactScanFallbacks;

    /// <summary>Benchmarks: how many pruned scans had to be redone exhaustively (process-wide).</summary>
    internal static long ExactScanFallbacks => Interlocked.Read(ref s_exactScanFallbacks);

    /// <summary>Semantic top-list key: cosine, then the smaller document id wins a tie (it is kept, the larger is
    /// evicted).</summary>
    private readonly record struct SemKey(float Cos, int DocId) : IComparable<SemKey>
    {
        public int CompareTo(SemKey other)
        {
            var cmp = Cos.CompareTo(other.Cos);
            return cmp != 0 ? cmp : other.DocId.CompareTo(DocId);
        }
    }

    private readonly record struct MinHeapKey(double Score, int DocId) : IComparable<MinHeapKey>
    {
        public int CompareTo(MinHeapKey other)
        {
            var cmp = Score.CompareTo(other.Score);
            // Larger DocId compares smaller so it sits at the min-heap root and is evicted first on score ties.
            return cmp != 0 ? cmp : other.DocId.CompareTo(DocId);
        }
    }

    private IdMemo? _idMemo;

    /// <summary>Segments with more documents than this never cache their decoded ids (about 45 bytes per
    /// document).</summary>
    internal const int MaxCachedIdDocs = 262_144;

    private string[]? _decodedIds;
    private int _unkeyedGates;
    private readonly object _decodedIdsLock = new();

    /// <summary>Bytes held by the decoded id cache (0 until the second search with an unkeyed id filter).</summary>
    internal long DecodedIdCacheBytes =>
        Volatile.Read(ref _decodedIds) is { } a ? a.Sum(static s => 24L + 2 * s.Length) + 8L * a.Length : 0;

    /// <summary>How many postings ahead a cursor prefetches the document lengths that scoring reads
    /// (0 = off).</summary>
    internal static int PrefetchAhead = 6;

    private SymTable? _lazySym;
    private readonly object _lazySymLock = new();

    /// <summary>
    /// The last word of the query when <see cref="SearchOptions.PrefixLastToken"/> treats it as being typed (lower
    /// case), else null: the query
    /// must not end in white space, and the word is plain letters or digits (two at least), starts the query or follows
    /// white space, and is
    /// the last free word (so not an operator, a phrase, a field scope or a wildcard).
    /// </summary>
    private string? LastPrefixToken(ParsedQuery parsed)
    {
        if (!_options.PrefixLastToken)
        {
            return null;
        }

        var raw = parsed.Raw;
        if (raw.Length == 0 || char.IsWhiteSpace(raw[^1]) || parsed.FreeTerms.Count == 0)
        {
            return null;
        }

        var last = parsed.FreeTerms[^1];
        if (last.Length < 2 || !raw.EndsWith(last, StringComparison.Ordinal))
        {
            return null;
        }

        var before = raw.Length - last.Length;
        if (before > 0 && !char.IsWhiteSpace(raw[before - 1]))
        {
            return null;
        }

        foreach (var c in last)
        {
            if (!char.IsLetterOrDigit(c))
            {
                return null;
            }
        }

        return last.ToLowerInvariant();
    }

    /// <summary>A looked-up term and its id (-1: not in this segment); entries are replaced whole, so readers need no
    /// lock.</summary>
    private sealed class TermIdEntry(string term, int id)
    {
        public readonly string Term = term;
        public readonly int Id = id;
    }

    /// <summary>
    /// The last terms looked up, by hash slot: one query asks for the same few terms 4 to 6 times per segment
    /// (statistics, expansion, cursors, proximity, required terms). Ids depend only on the file, so a hit returns what
    /// the search gives.
    /// </summary>
    private readonly TermIdEntry?[] _termIdMemo = new TermIdEntry?[TermIdMemoSize];

    private const int TermIdMemoSize = 64;

    /// <summary>A semantic scan started before the lexical scan: the query vector and the running shard scan
    /// (null when the vector is empty).</summary>
    private sealed record EarlySemantic(sbyte[]? QVec, float QScale, Task<SemanticTops>? Tops);

    /// <summary>The best <c>rawLimit</c> cosines of each shard, packed as <see cref="SemOrderKey"/>, plus every cosine
    /// by document.</summary>
    private sealed class SemanticTops(float[] cosAll, ulong[] tops, int count, ulong cutoffKey = 0) : IDisposable
    {
        /// <summary>The largest of the shards' smallest kept keys among shards that dropped some (0: none did).
        /// Anything not kept has a smaller key.</summary>
        public ulong CutoffKey { get; } = cutoffKey;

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
