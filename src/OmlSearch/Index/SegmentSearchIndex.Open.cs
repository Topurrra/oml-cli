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

public sealed partial class SegmentSearchIndex
{

    public static SegmentSearchIndex Build(
        IReadOnlyList<SearchDocument> docs,
        SearchOptions? options = null,
        int? maxDegreeOfParallelism = null)
    {
        options ??= new SearchOptions();
        var bytes = ParallelSegmentBuilder.BuildBytes(docs, options, null, maxDegreeOfParallelism);
        return FromBytes(bytes, options);
    }

    public static SegmentSearchIndex FromBytes(
        byte[] bytes,
        SearchOptions? options = null,
        string? expectedSignatureKey = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        var buf = MmapBuffer.FromBytes(bytes);
        return OpenBuffer(buf, options, expectedSignatureKey);
    }

    public static SegmentSearchIndex OpenFile(
        string path,
        SearchOptions? options = null,
        string? expectedSignatureKey = null)
    {
        var buf = MmapBuffer.OpenFile(path);
        var index = OpenBuffer(buf, options, expectedSignatureKey);
        index._path = Path.GetFullPath(path);
        return index;
    }

    /// <summary>
    /// True when typo candidates can be found: the index stores its SymSpell table, or
    /// <see cref="SearchOptions.LazySymSpell"/> builds it on first use. False for an index written without the
    /// table and opened without lazy building (corrections are then off; everything else is unchanged).
    /// </summary>
    public bool TypoToleranceAvailable => !_header.NoSymTable || BuildsSymTableOnUse;

    /// <summary>The typo table is not stored and is built on first use: a v9 index, or an older one opened with <see
    /// cref="SearchOptions.LazySymSpell"/>.</summary>
    private bool BuildsSymTableOnUse => _header.NoSymTable && (_header.LazySymTable || _options.LazySymSpell);

    /// <summary>Tests: true once this segment's typo table was built or loaded on first use.</summary>
    internal bool LazySymTableReady => Volatile.Read(ref _lazySym) is not null;

    /// <summary>Tests: the typo table built on first use is read from its mapped cache file, not held in the managed
    /// heap.</summary>
    internal bool LazySymTableMapped => Volatile.Read(ref _lazySym)?.Mapped is not null;

    /// <summary>Tests and benchmarks: how the typo table of the last first use was obtained (built, or loaded from the
    /// cache file).</summary>
    internal bool LazySymLoadedFromCache { get; private set; }

    private static SegmentSearchIndex OpenBuffer(
        MmapBuffer buf,
        SearchOptions? options,
        string? expectedSignatureKey)
    {
        try
        {
            var header = SegmentHeader.ReadAndValidate(buf.Span, buf.Length);
            if (expectedSignatureKey is not null)
            {
                var sigSlice = header.Section(SegmentSection.Signature);
                var sigBytes = buf.Slice(sigSlice.Offset, (int)sigSlice.Length);
                var sig = sigBytes.Length == 0 ? "" : Encoding.UTF8.GetString(sigBytes);
                if (!string.Equals(sig, expectedSignatureKey, StringComparison.Ordinal))
                {
                    buf.Dispose();
                    throw new InvalidDataException("Segment signature mismatch.");
                }
            }

            return new SegmentSearchIndex(buf, header, options ?? new SearchOptions());
        }
        catch (Exception ex) when (SegmentCorruption.IsDecodeFailure(ex))
        {
            buf.Dispose();
            throw SegmentCorruption.Translate(ex);
        }
        catch
        {
            buf.Dispose();
            throw;
        }
    }

    /// <summary>
    /// Benchmarks: decodes every posting block of every term with at least <paramref name="minDf"/> documents once
    /// (doc ids; with <paramref name="withTf"/> the frequencies too; positions never). Returns blocks decoded and a
    /// checksum of the last ids, so the work cannot be dropped.
    /// </summary>
    internal (long Blocks, long Checksum) DecodeAllBlocksForBench(int minDf, bool withTf)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        var span = _buffer.Span;
        long blocks = 0, sum = 0;
        for (var tid = 0; tid < _header.TermCount; tid++)
        {
            var meta = ReadTermMeta(span, tid);
            if (meta.Df < minDf) continue;
            using var c = new TermCursor(span, _header, tid, 1.0, 1.0, meta);
            var (b, s) = c.DecodeEveryBlock(withTf);
            blocks += b;
            sum += s;
        }

        return (blocks, sum);
    }

    public SegmentSearchIndex WithQueryOptions(SearchOptions options)
    {
        _options = options ?? throw new ArgumentNullException(nameof(options));
        _domain = new CompiledDomainPack(_options.DomainPack);
        return this;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _buffer.Dispose();
        DisposeLazySym();
    }
}
