using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Semantic;
using OmlSearch.Storage;
namespace OmlSearch.Index;

public static partial class ParallelSegmentBuilder
{
    /// <summary>
    /// Compressed-body form (segment flag <see cref="SegmentHeader.FlagCompressedBody"/>): the usual length-prefixed
    /// field, whose bytes are empty for an empty body, else a tag (0 raw UTF-8, 1 Deflate), then for Deflate the raw
    /// UTF-8 length as a varint and the raw Deflate stream. A body that does not shrink is stored raw.
    /// </summary>
    private static void WriteBodyCompressed(ArrayBufferWriter<byte> w, string body)
    {
        if (string.IsNullOrEmpty(body))
        {
            Varint.WriteUInt32(w, 0);
            return;
        }

        var raw = Encoding.UTF8.GetBytes(body);
        if (raw.Length >= MinCompressedBodyBytes)
        {
            var frame = BodyCodec.Compress(raw);
            var lenPrefix = new ArrayBufferWriter<byte>(8);
            Varint.WriteUInt32(lenPrefix, (uint)raw.Length);
            var total = 1 + lenPrefix.WrittenCount + frame.Length;
            if (total < 1 + raw.Length)
            {
                Varint.WriteUInt32(w, (uint)total);
                var span = w.GetSpan(total);
                span[0] = BodyCompressedTag;
                lenPrefix.WrittenSpan.CopyTo(span[1..]);
                frame.AsSpan().CopyTo(span[(1 + lenPrefix.WrittenCount)..]);
                w.Advance(total);
                return;
            }
        }

        Varint.WriteUInt32(w, (uint)(1 + raw.Length));
        var s = w.GetSpan(1 + raw.Length);
        s[0] = BodyRaw;
        raw.CopyTo(s[1..]);
        w.Advance(1 + raw.Length);
    }

    private static string ReadBodyCompressed(ReadOnlySpan<byte> blob, ref int off)
    {
        var len = (int)Varint.ReadUInt32(blob, ref off);
        if (len == 0) return "";
        var field = blob.Slice(off, len);
        off += len;
        if (field[0] == BodyRaw) return Encoding.UTF8.GetString(field[1..]);
        var p = 1;
        var rawLen = (int)Varint.ReadUInt32(field, ref p);
        // Deflate expands at most 1032:1, so a longer stated length can only come from a damaged blob; checked before
        // the buffer is rented, so a damaged length cannot ask for gigabytes.
        if (rawLen < 0 || rawLen > (long)(field.Length - p) * MaxDeflateRatio + 64)
        {
            throw new InvalidDataException("Corrupt compressed document body.");
        }

        var rented = ArrayPool<byte>.Shared.Rent(rawLen);
        try
        {
            if (!BodyCodec.TryDecompress(field[p..], rented, rawLen))
            {
                throw new InvalidDataException("Corrupt compressed document body.");
            }

            return Encoding.UTF8.GetString(rented, 0, rawLen);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    private static void EncodeDocBlob(
        ArrayBufferWriter<byte> w,
        SearchDocument doc,
        bool hasLex,
        bool compressBody = false)
    {
        WriteStr(w, doc.Id);
        WriteStr(w, doc.Kind);
        WriteStr(w, doc.Title);
        WriteStr(w, doc.Open);
        WriteStr(w, doc.Keys);
        if (compressBody) WriteBodyCompressed(w, doc.Body);
        else WriteStr(w, doc.Body);
        WriteStr(w, doc.Shown);
        WriteStr(w, doc.Parent ?? "");
        w.GetSpan(1)[0] = doc.TitleIsName ? (byte)1 : (byte)0;
        w.Advance(1);

        Varint.WriteUInt32(w, (uint)doc.Names.Length);
        foreach (var n in doc.Names) WriteStr(w, n);

        Varint.WriteUInt32(w, (uint)doc.Tags.Length);
        foreach (var t in doc.Tags) WriteStr(w, t);

        var ticksSpan = w.GetSpan(8);
        BinaryPrimitives.WriteInt64LittleEndian(ticksSpan, doc.TimestampUtc?.UtcTicks ?? -1L);
        w.Advance(8);

        // Optional trailer with lexical keys: a metadata pair count (always 0, kept so the bytes of an index do not
        // change), then the string.
        if (hasLex)
        {
            Varint.WriteUInt32(w, 0);
            WriteStr(w, doc.LexicalKeys);
        }
    }

    /// <summary>Upper bound of the Deflate expansion ratio (a 258-byte match per bit pair of the longest
    /// code).</summary>
    private const int MaxDeflateRatio = 1032;

    /// <summary>
    /// Reads an item count of a document blob and checks it against the bytes left: each item takes at least
    /// <paramref name="minBytesEach"/> bytes, so a larger count is a damaged blob (and would size an array from it).
    /// </summary>
    private static int ReadCount(ReadOnlySpan<byte> blob, ref int off, int minBytesEach)
    {
        var n = Varint.ReadUInt32(blob, ref off);
        if (n > (uint)Math.Max(0, blob.Length - off) / (uint)minBytesEach)
        {
            throw new InvalidDataException("Corrupted document blob: an item count exceeds the stored bytes.");
        }

        return (int)n;
    }

    private static int PeekLength(ReadOnlySpan<byte> blob, int off) => (int)Varint.ReadUInt32(blob, ref off);

    private static void SkipStr(ReadOnlySpan<byte> blob, ref int off)
    {
        var len = (int)Varint.ReadUInt32(blob, ref off);
        off += len;
    }

    private static void WriteStr(ArrayBufferWriter<byte> w, string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            Varint.WriteUInt32(w, 0);
            return;
        }

        var maxBytes = Encoding.UTF8.GetMaxByteCount(value.Length);
        var tmp = maxBytes <= 512 ? stackalloc byte[512] : new byte[maxBytes];
        var len = Encoding.UTF8.GetBytes(value, tmp);
        Varint.WriteUInt32(w, (uint)len);
        tmp[..len].CopyTo(w.GetSpan(len));
        w.Advance(len);
    }

    /// <summary>
    /// Bodies of at least this many stored bytes are decoded on first read when the caller asks for it.
    /// </summary>
    internal const int LazyBodyMinBytes = 256;

    internal static SearchDocument DecodeDocBlob(
        ReadOnlySpan<byte> blob,
        bool hasLex = false,
        bool compressedBody = false,
        bool skipBody = false,
        bool lazyBody = false)
    {
        var off = 0;
        var id = ReadStr(blob, ref off);
        var kind = ReadStr(blob, ref off);
        var title = ReadStr(blob, ref off);
        var open = ReadStr(blob, ref off);
        var keys = ReadStr(blob, ref off);
        string body;
        Func<string>? pendingBody = null;
        if (skipBody)
        {
            // Metadata-only readers (kind, tag filters, facets): never inflate a body they do not read.
            SkipStr(blob, ref off);
            body = "";
        }
        else if (lazyBody && PeekLength(blob, off) >= LazyBodyMinBytes)
        {
            // Search hits: keep a copy of the stored bytes (no tie to the index) and decode them when Body is read.
            var start = off;
            SkipStr(blob, ref off);
            var stored = blob[start..off].ToArray();
            pendingBody = compressedBody
                ? () => DecodeStoredBody(stored, compressed: true)
                : () => DecodeStoredBody(stored, compressed: false);
            body = "";
        }
        else
        {
            body = compressedBody ? ReadBodyCompressed(blob, ref off) : ReadStr(blob, ref off);
        }
        var shown = ReadStr(blob, ref off);
        var parent = ReadStr(blob, ref off);
        var titleIsName = blob[off++] != 0;

        var nameCount = ReadCount(blob, ref off, 1);
        var names = nameCount == 0 ? [] : new string[nameCount];
        for (var i = 0; i < nameCount; i++) names[i] = ReadStr(blob, ref off);

        var tagCount = ReadCount(blob, ref off, 1);
        var tags = tagCount == 0 ? [] : new string[tagCount];
        for (var i = 0; i < tagCount; i++) tags[i] = ReadStr(blob, ref off);

        var ticks = BinaryPrimitives.ReadInt64LittleEndian(blob[off..]);
        DateTimeOffset? ts = ticks < 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);
        var lexKeys = "";
        if (hasLex)
        {
            var moff = off + 8;
            var count = ReadCount(blob, ref moff, 2);
            for (var i = 0; i < count * 2; i++) SkipStr(blob, ref moff); // metadata pairs, none written any more
            lexKeys = ReadStr(blob, ref moff);
        }

        return new SearchDocument
        {
            Id = id,
            Kind = kind,
            Title = title,
            Open = open,
            Keys = keys,
            LexicalKeys = lexKeys,
            Body = body,
            PendingBody = pendingBody,
            Shown = shown,
            Parent = parent.Length == 0 ? null : parent,
            TitleIsName = titleIsName,
            Names = names,
            Tags = tags,
            TimestampUtc = ts,
        };
    }

    /// <summary>A body kept for decoding on first read: runs outside any index call, so it reports damage
    /// itself.</summary>
    private static string DecodeStoredBody(byte[] stored, bool compressed)
    {
        try
        {
            var o = 0;
            return compressed ? ReadBodyCompressed(stored, ref o) : ReadStr(stored, ref o);
        }
        catch (Exception ex) when (SegmentCorruption.IsDecodeFailure(ex))
        {
            throw SegmentCorruption.Translate(ex);
        }
    }

    private static string ReadStr(ReadOnlySpan<byte> blob, ref int off)
    {
        var len = (int)Varint.ReadUInt32(blob, ref off);
        if (len == 0) return "";
        var s = Encoding.UTF8.GetString(blob.Slice(off, len));
        off += len;
        return s;
    }
}
