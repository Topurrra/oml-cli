using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Semantic;
using OmlSearch.Storage;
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
        return OpenBuffer(buf, options, expectedSignatureKey);
    }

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
    }
}
