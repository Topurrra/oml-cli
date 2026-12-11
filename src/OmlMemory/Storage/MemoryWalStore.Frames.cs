using System.Buffers.Binary;
using System.Globalization;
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
        var payload = EncodePayload(record);
        var chainHash = ComputeChainHash(prevCopy, payload);
        record.Hash = ToHex(chainHash);

        var frame = BuildFrame(payload, chainHash);
        using var fs = new FileStream(WalPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
        var frameOffset = fs.Seek(0, SeekOrigin.End);
        fs.Write(frame);
        fs.Flush(flushToDisk);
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
            WalPath,
            FileMode.Open,
            FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete,
            bufferSize: 65536);
        var pos = fs.Seek(0, SeekOrigin.End);

        foreach (var r in records)
        {
            var payload = EncodePayload(r);
            var chainHash = ComputeChainHash(prevHash, payload);
            r.Hash = ToHex(chainHash);
            var frame = BuildFrame(payload, chainHash);
            lastFrameOffset = pos;
            prevOfLastHash = (byte[])prevHash.Clone();
            fs.Write(frame);
            pos += frame.Length;
            prevHash = chainHash;
        }

        fs.Flush(flushToDisk);
        return (lastFrameOffset, prevOfLastHash);
    }

    private static byte[] BuildFrame(byte[] payload, byte[] chainHash)
    {
        var frame = new byte[4 + payload.Length + HashBytes + 4];
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(0, 4), (uint)payload.Length);
        payload.CopyTo(frame, 4);
        chainHash.CopyTo(frame, 4 + payload.Length);
        BinaryPrimitives.WriteUInt32LittleEndian(frame.AsSpan(4 + payload.Length + HashBytes, 4), (uint)payload.Length);
        return frame;
    }

    private static byte[] ComputeChainHash(ReadOnlySpan<byte> prevHash, ReadOnlySpan<byte> payload)
    {
        using var inc = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        inc.AppendData(prevHash);
        inc.AppendData(payload);
        Span<byte> full = stackalloc byte[32];
        inc.GetHashAndReset(full);
        return full[..HashBytes].ToArray();
    }

    internal static byte[] EncodePayload(MemoryRecord r)
    {
        using var ms = new MemoryStream(256);
        using var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true);

        w.Write(r.Seq);
        w.Write(r.TimestampUtc);
        w.Write(r.Kind);
        w.Write(r.Confidence);
        w.Write(r.Supersedes);
        w.Write(r.Source);
        w.Write(r.Method);
        w.Write(r.Scope);
        w.Write((byte)r.ScopeTier);

        w.Write(r.Entities.Length);
        foreach (var e in r.Entities) w.Write(e);

        w.Write(r.Tags.Length);
        foreach (var t in r.Tags) w.Write(t);

        w.Write(r.ValidFrom.HasValue);
        if (r.ValidFrom.HasValue) w.Write(r.ValidFrom.Value.ToUniversalTime().Ticks);

        w.Write(r.ValidUntil.HasValue);
        if (r.ValidUntil.HasValue) w.Write(r.ValidUntil.Value.ToUniversalTime().Ticks);

        w.Write(r.Text);
        w.Write(r.Why);

        // Optional trailer (added after format version 1 shipped, no version bump needed): the explicit
        // stable id, written only when set. Frames without it are byte-identical to the old format, and
        // old readers stop after Why, so both directions stay compatible.
        if (r.StableId.Length > 0) w.Write(r.StableId);
        w.Flush();
        return ms.ToArray();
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
        Convert.ToHexString(bytes).ToLowerInvariant();
}
