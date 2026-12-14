using System.Buffers;
using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using OmlMemory.Models;
namespace OmlMemory.Storage;

public sealed partial class MemoryWalStore
{
    public byte[] Append(MemoryRecord record, ReadOnlySpan<byte> prevHash, bool flushToDisk = false)
    {
        var (chainHash, _, _) = AppendTracked(record, prevHash, flushToDisk);
        return chainHash;
    }

    internal (byte[] ChainHash, long FrameOffset, byte[] PrevHash) AppendTracked(
        MemoryRecord record,
        ReadOnlySpan<byte> prevHash,
        bool flushToDisk = false)
    {
        if (prevHash.Length != HashBytes)
        {
            throw new ArgumentException($"Previous hash must be {HashBytes} bytes.", nameof(prevHash));
        }

        var prevCopy = prevHash.ToArray();
        Span<byte> chain16 = stackalloc byte[HashBytes];
        var rented = BuildFramePooled(record, prevCopy, out var frameLen, chain16);
        var chainHash = chain16.ToArray();
        long frameOffset;
        try
        {
            // One handle, no FileStream buffer: RandomAccess.Write writes the whole frame into the OS cache (what
            // FileStream.Write + Flush(false) left behind), and FlushToDisk is the old Flush(true).
            using var h = File.OpenHandle(
                WalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete);
            CheckHeaderBeforeAppend(h);
            frameOffset = RandomAccess.GetLength(h);
            RandomAccess.Write(h, rented.AsSpan(0, frameLen), frameOffset);
            if (flushToDisk)
            {
                RandomAccess.FlushToDisk(h);
            }
        }
        finally
        {
            ReturnFrame(rented, frameLen);
        }

        return (chainHash, frameOffset, prevCopy);
    }

    public void AppendBatch(IReadOnlyList<MemoryRecord> records, ref byte[] prevHash, bool flushToDisk = true)
    {
        _ = AppendBatchTracked(records, ref prevHash, flushToDisk);
    }

    internal (long LastFrameOffset, byte[] PrevOfLastHash) AppendBatchTracked(
        IReadOnlyList<MemoryRecord> records,
        ref byte[] prevHash,
        bool flushToDisk = true)
    {
        long lastFrameOffset = -1;
        var prevOfLastHash = new byte[HashBytes];
        if (records.Count == 0) return (lastFrameOffset, prevOfLastHash);
        if (prevHash.Length != HashBytes)
        {
            throw new ArgumentException($"Previous hash must be {HashBytes} bytes.", nameof(prevHash));
        }

        using var fs = new FileStream(
            WalPath, FileMode.Open, FileAccess.ReadWrite, FileShare.ReadWrite | FileShare.Delete, bufferSize: 65536);
        CheckHeaderBeforeAppend(fs);
        var pos = fs.Seek(0, SeekOrigin.End);

        Span<byte> chain16 = stackalloc byte[HashBytes];
        foreach (var r in records)
        {
            var rented = BuildFramePooled(r, prevHash, out var frameLen, chain16);
            try
            {
                lastFrameOffset = pos;
                prevOfLastHash = (byte[])prevHash.Clone();
                fs.Write(rented.AsSpan(0, frameLen));
                pos += frameLen;
            }
            finally
            {
                ReturnFrame(rented, frameLen);
            }

            prevHash = chain16.ToArray();
        }

        fs.Flush(flushToDisk);
        return (lastFrameOffset, prevOfLastHash);
    }

    /// <summary>
    /// A scan stops at a header it cannot read (damaged magic, another format version) and returns no records, so a
    /// frame
    /// appended to such a log would be written and never read back: the append is refused and nothing is written.
    /// </summary>
    private void CheckHeaderBeforeAppend(FileStream fs)
    {
        Span<byte> hdr = stackalloc byte[HeaderBytes];
        fs.Seek(0, SeekOrigin.Begin);
        var n = fs.ReadAtLeast(hdr, HeaderBytes, throwOnEndOfStream: false);
        RejectBadHeader(n, hdr);
    }

    private void CheckHeaderBeforeAppend(Microsoft.Win32.SafeHandles.SafeFileHandle handle)
    {
        Span<byte> hdr = stackalloc byte[HeaderBytes];
        var n = 0;
        while (n < HeaderBytes)
        {
            var k = RandomAccess.Read(handle, hdr[n..], n);
            if (k <= 0)
            {
                break;
            }

            n += k;
        }

        RejectBadHeader(n, hdr);
    }

    private void RejectBadHeader(int n, ReadOnlySpan<byte> hdr)
    {
        if (n < HeaderBytes || !hdr[..8].SequenceEqual(Magic)
            || BinaryPrimitives.ReadUInt32LittleEndian(hdr[8..]) != FormatVersion)
        {
            throw new MemoryException(
                $"The memory log header is damaged or written by another format version ({WalPath}). Nothing was " +
                    "written: records added to it could not be read back.",
                1,
                "Run 'omlmemory doctor' to see the problem; restore memory.wal from a backup, or move it aside to " +
                    "start a new log.");
        }
    }

    /// <summary>
    /// Builds one frame (<c>[len][payload][hash][trailer len]</c>) for <paramref name="r"/> chained on
    /// <paramref name="prevHash"/> into a buffer rented from <see cref="ArrayPool{T}.Shared"/>; the caller writes it
    /// and returns it with <see cref="ReturnFrame"/>. Sets <see cref="MemoryRecord.Hash"/> and fills
    /// <paramref name="chainHash16"/> (exactly 16 bytes). Same bytes as the old encode/hash/BuildFrame trio.
    /// </summary>
    private static byte[] BuildFramePooled(
        MemoryRecord r, ReadOnlySpan<byte> prevHash, out int frameLen, Span<byte> chainHash16)
    {
        var payloadLen = PayloadByteSize(r);
        frameLen = 4 + payloadLen + HashBytes + 4;
        var rented = ArrayPool<byte>.Shared.Rent(frameLen);
        var frame = rented.AsSpan(0, frameLen);
        BinaryPrimitives.WriteUInt32LittleEndian(frame, (uint)payloadLen);
        WritePayloadInto(r, frame.Slice(4, payloadLen));
        Span<byte> full = stackalloc byte[32];
        ChainHashInto(prevHash, frame.Slice(4, payloadLen), full);
        full[..HashBytes].CopyTo(chainHash16);
        full[..HashBytes].CopyTo(frame.Slice(4 + payloadLen, HashBytes));
        BinaryPrimitives.WriteUInt32LittleEndian(frame.Slice(4 + payloadLen + HashBytes, 4), (uint)payloadLen);
        r.Hash = ToHex(full[..HashBytes]);
        return rented;
    }

    /// <summary>Clears the used part of a rented frame (record text must not linger in the shared pool) and returns
    /// it.</summary>
    private static void ReturnFrame(byte[] rented, int frameLen)
    {
        rented.AsSpan(0, frameLen).Clear();
        ArrayPool<byte>.Shared.Return(rented);
    }

    // One reusable hasher per thread: AppendData/GetHashAndReset pairs never throw between the calls, so the state is
    // always reset before reuse. Same SHA-256 chain hash as the one-shot over prev||payload.
    [ThreadStatic]
    private static IncrementalHash? t_chainHasher;

    private static void ChainHashInto(ReadOnlySpan<byte> prevHash, ReadOnlySpan<byte> payload, Span<byte> hash32)
    {
        var inc = t_chainHasher ??= IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        inc.AppendData(prevHash);
        inc.AppendData(payload);
        inc.GetHashAndReset(hash32);
    }

    private static byte[] ComputeChainHash(ReadOnlySpan<byte> prevHash, ReadOnlySpan<byte> payload)
    {
        Span<byte> full = stackalloc byte[32];
        ChainHashInto(prevHash, payload, full);
        return full[..HashBytes].ToArray();
    }

    internal static byte[] EncodePayload(MemoryRecord r)
    {
        var buf = new byte[PayloadByteSize(r)];
        WritePayloadInto(r, buf);
        return buf;
    }

    // Span payload codec: byte-for-byte the BinaryWriter format it replaces (7-bit-prefixed UTF-8 strings, LE
    // integers, one boolean byte), written in one pass into a caller/pool buffer with zero heap allocations.

    private static int SevenBitSize(uint value) =>
        value < 0x80 ? 1 : value < 0x4000 ? 2 : value < 0x200000 ? 3 : value < 0x10000000 ? 4 : 5;

    private static int StrSize(string s)
    {
        var n = (uint)Encoding.UTF8.GetByteCount(s);
        return SevenBitSize(n) + (int)n;
    }

    internal static int PayloadByteSize(MemoryRecord r)
    {
        var size = 4 + StrSize(r.TimestampUtc) + StrSize(r.Kind) + 4 + 4 +
                   StrSize(r.Source) + StrSize(r.Method) + StrSize(r.Scope) + 1;
        size += 4;
        foreach (var e in r.Entities) size += StrSize(e);
        size += 4;
        foreach (var t in r.Tags) size += StrSize(t);
        size += 1 + (r.ValidFrom.HasValue ? 8 : 0);
        size += 1 + (r.ValidUntil.HasValue ? 8 : 0);
        size += StrSize(r.Text) + StrSize(r.Why);

        // Optional trailer (added after format version 1 shipped, no version bump needed): the explicit stable id,
        // then the consolidation evidence (source seqs) and the as-of seq, written only when any of them is set.
        // Frames without a trailer are byte-identical to the old format, and old readers stop after the last field
        // they know, so both directions stay compatible.
        if (r.StableId.Length > 0 || r.Evidence.Length > 0 || r.AsOfSeq >= 0)
        {
            size += StrSize(r.StableId) + 4 + 4 * r.Evidence.Length + 4;
        }

        return size;
    }

    internal static void WritePayloadInto(MemoryRecord r, Span<byte> buf)
    {
        var pos = 0;
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(pos, 4), r.Seq); pos += 4;
        pos = WriteStr(r.TimestampUtc, buf, pos);
        pos = WriteStr(r.Kind, buf, pos);
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(pos, 4), r.Confidence); pos += 4;
        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(pos, 4), r.Supersedes); pos += 4;
        pos = WriteStr(r.Source, buf, pos);
        pos = WriteStr(r.Method, buf, pos);
        pos = WriteStr(r.Scope, buf, pos);
        buf[pos++] = (byte)r.ScopeTier;

        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(pos, 4), r.Entities.Length); pos += 4;
        foreach (var e in r.Entities) pos = WriteStr(e, buf, pos);

        BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(pos, 4), r.Tags.Length); pos += 4;
        foreach (var t in r.Tags) pos = WriteStr(t, buf, pos);

        buf[pos++] = (byte)(r.ValidFrom.HasValue ? 1 : 0);
        if (r.ValidFrom.HasValue)
        {
            BinaryPrimitives.WriteInt64LittleEndian(buf.Slice(pos, 8), r.ValidFrom.Value.ToUniversalTime().Ticks);
            pos += 8;
        }

        buf[pos++] = (byte)(r.ValidUntil.HasValue ? 1 : 0);
        if (r.ValidUntil.HasValue)
        {
            BinaryPrimitives.WriteInt64LittleEndian(buf.Slice(pos, 8), r.ValidUntil.Value.ToUniversalTime().Ticks);
            pos += 8;
        }

        pos = WriteStr(r.Text, buf, pos);
        pos = WriteStr(r.Why, buf, pos);

        if (r.StableId.Length > 0 || r.Evidence.Length > 0 || r.AsOfSeq >= 0)
        {
            pos = WriteStr(r.StableId, buf, pos);
            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(pos, 4), r.Evidence.Length); pos += 4;
            foreach (var ev in r.Evidence)
            {
                BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(pos, 4), ev);
                pos += 4;
            }

            BinaryPrimitives.WriteInt32LittleEndian(buf.Slice(pos, 4), r.AsOfSeq); pos += 4;
        }

        if (pos != buf.Length)
        {
            throw new InvalidOperationException("Payload size computation disagreed with the writer.");
        }
    }

    private static int WriteStr(string s, Span<byte> buf, int pos)
    {
        var n = Encoding.UTF8.GetByteCount(s);
        var v = (uint)n;
        while (v >= 0x80)
        {
            buf[pos++] = (byte)(v | 0x80);
            v >>= 7;
        }

        buf[pos++] = (byte)v;
        pos += Encoding.UTF8.GetBytes(s, buf.Slice(pos, n));
        return pos;
    }

    internal static MemoryRecord DecodePayload(ReadOnlySpan<byte> payload)
    {
        var r = new SpanBinaryReader(payload);

        var seq = r.ReadInt32();
        var ts = r.ReadString();
        var kind = r.ReadString();
        var conf = r.ReadInt32();
        var sup = r.ReadInt32();
        var src = r.ReadString();
        var method = r.ReadString();
        var scope = r.ReadString();
        var tier = (MemoryScopeTier)r.ReadByte();

        var entCount = r.ReadInt32();
        if (entCount < 0 || entCount > 10_000) throw new InvalidDataException("Invalid entities count.");
        var entities = entCount == 0 ? [] : new string[entCount];
        for (var i = 0; i < entCount; i++) entities[i] = r.ReadString();

        var tagCount = r.ReadInt32();
        if (tagCount < 0 || tagCount > 10_000) throw new InvalidDataException("Invalid tags count.");
        var tags = tagCount == 0 ? [] : new string[tagCount];
        for (var i = 0; i < tagCount; i++) tags[i] = r.ReadString();

        DateTime? validFrom = r.ReadBoolean() ? new DateTime(r.ReadInt64(), DateTimeKind.Utc) : null;
        DateTime? validUntil = r.ReadBoolean() ? new DateTime(r.ReadInt64(), DateTimeKind.Utc) : null;

        var text = r.ReadString();
        var why = r.ReadString();
        var stableId = r.AtEnd ? "" : r.ReadString();
        var evidence = Array.Empty<int>();
        var asOfSeq = -1;
        if (!r.AtEnd)
        {
            var evCount = r.ReadInt32();
            if (evCount < 0 || evCount > 10_000) throw new InvalidDataException("Invalid evidence count.");
            evidence = evCount == 0 ? [] : new int[evCount];
            for (var i = 0; i < evCount; i++) evidence[i] = r.ReadInt32();
            asOfSeq = r.AtEnd ? -1 : r.ReadInt32();
        }

        return new MemoryRecord
        {
            Seq = seq,
            TimestampUtc = ts,
            Kind = kind,
            Confidence = conf,
            Supersedes = sup,
            Source = src,
            Method = method,
            Scope = scope,
            ScopeTier = tier,
            Entities = entities,
            Tags = tags,
            ValidFrom = validFrom,
            ValidUntil = validUntil,
            Text = text,
            Why = why,
            StableId = stableId,
            Evidence = evidence,
            AsOfSeq = asOfSeq,
        };
    }

    private ref struct SpanBinaryReader(ReadOnlySpan<byte> data)
    {
        private ReadOnlySpan<byte> _data = data;
        private int _pos = 0;

        public readonly bool AtEnd => _pos >= _data.Length;

        public int ReadInt32()
        {
            if (_pos + 4 > _data.Length) throw new EndOfStreamException();
            var val = BinaryPrimitives.ReadInt32LittleEndian(_data.Slice(_pos, 4));
            _pos += 4;
            return val;
        }

        public long ReadInt64()
        {
            if (_pos + 8 > _data.Length) throw new EndOfStreamException();
            var val = BinaryPrimitives.ReadInt64LittleEndian(_data.Slice(_pos, 8));
            _pos += 8;
            return val;
        }

        public byte ReadByte()
        {
            if (_pos >= _data.Length) throw new EndOfStreamException();
            return _data[_pos++];
        }

        public bool ReadBoolean() => ReadByte() != 0;

        public string ReadString()
        {
            var len = Read7BitEncodedInt();
            if (len < 0 || _pos + len > _data.Length) throw new EndOfStreamException();
            if (len == 0) return "";
            var s = Encoding.UTF8.GetString(_data.Slice(_pos, len));
            _pos += len;
            return s;
        }

        private int Read7BitEncodedInt()
        {
            uint result = 0;
            byte b;
            for (var shift = 0; shift < 35; shift += 7)
            {
                b = ReadByte();
                result |= (uint)(b & 0x7F) << shift;
                if ((b & 0x80) == 0) return checked((int)result);
            }

            throw new FormatException("Invalid 7-bit encoded integer.");
        }
    }

    private static string ToHex(ReadOnlySpan<byte> bytes) =>
        Convert.ToHexStringLower(bytes);
}
