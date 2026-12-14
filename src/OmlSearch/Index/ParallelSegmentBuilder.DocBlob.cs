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
    private static void EncodeDocBlob(
        ArrayBufferWriter<byte> w,
        SearchDocument doc,
        bool hasLex)
    {
        WriteStr(w, doc.Id);
        WriteStr(w, doc.Kind);
        WriteStr(w, doc.Title);
        WriteStr(w, doc.Open);
        WriteStr(w, doc.Keys);
        WriteStr(w, doc.Body);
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
            pendingBody = () => DecodeStoredBody(stored);
            body = "";
        }
        else
        {
            body = ReadStr(blob, ref off);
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
    private static string DecodeStoredBody(byte[] stored)
    {
        try
        {
            var o = 0;
            return ReadStr(stored, ref o);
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
