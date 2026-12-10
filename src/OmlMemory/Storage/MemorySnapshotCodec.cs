using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OmlMemory.Graph;
using OmlMemory.Models;

namespace OmlMemory.Storage;

internal sealed class SnapshotState
{
    public long WalLength { get; init; }
    public long WalMtimeTicks { get; init; }
    public long LastFrameOffset { get; init; } = -1;
    public byte[] PrevOfLastHash { get; init; } = new byte[16];
    public byte[] LastHash { get; init; } = new byte[16];
    public int NextSeq { get; init; }
    public int BadCount { get; init; }
    public int FirstBad { get; init; } = -1;
    public long TailBytes { get; init; }
    public List<(int Seq, string Reason)> Problems { get; init; } = [];
    public string[] KnownEntities { get; init; } = [];
    public Dictionary<int, (int By, string ByKind)> Replaced { get; init; } = [];
    public int[] TrapSeqs { get; init; } = [];
    public List<MemoryRecord> Records { get; init; } = [];
}

internal readonly record struct ScopeChunkInfo(long RelDataOffset, int ByteLength, int LiveCount);

internal sealed class SnapshotRecordIndex
{
    public required int[] Seqs { get; init; }
    public required long[] RelOffsets { get; init; }
    public required int[] BlobLengths { get; init; }
    public required bool IsDenseZeroBased { get; init; }

    public bool TryLookupSlot(int seq, out long relOffset, out int blobLength)
    {
        if (IsDenseZeroBased)
        {
            if ((uint)seq < (uint)Seqs.Length)
            {
                relOffset = RelOffsets[seq];
                blobLength = BlobLengths[seq];
                return true;
            }

            relOffset = 0;
            blobLength = 0;
            return false;
        }

        var idx = Array.BinarySearch(Seqs, seq);
        if (idx >= 0)
        {
            relOffset = RelOffsets[idx];
            blobLength = BlobLengths[idx];
            return true;
        }

        relOffset = 0;
        blobLength = 0;
        return false;
    }
}

internal sealed class SnapshotMetadata
{
    public long WalLength { get; init; }
    public long WalMtimeTicks { get; init; }
    public long LastFrameOffset { get; init; }
    public byte[] PrevOfLastHash { get; init; } = new byte[16];
    public byte[] LastHash { get; init; } = new byte[16];
    public int NextSeq { get; init; }
    public int BadCount { get; init; }
    public int FirstBad { get; init; }
    public long TailBytes { get; init; }
    public int RecordCount { get; init; }
    public int LiveCount { get; init; }
    public long DataOffset { get; init; }
    public long RecordIndexOffset { get; init; }
    public List<(int Seq, string Reason)> Problems { get; init; } = [];
    public string[] KnownEntities { get; init; } = [];
    public Dictionary<int, (int By, string ByKind)> Replaced { get; init; } = [];
    public int[] TrapSeqs { get; init; } = [];
    public Dictionary<string, ScopeChunkInfo> ScopeDirectory { get; init; } = new(StringComparer.OrdinalIgnoreCase);
}

/// <summary>
/// Seekable, scope-partitioned binary snapshot cache (<c>OMLSNAP3</c> in <c>memory.snap</c>).
/// <para>
/// <c>Open()</c> reads ONLY the header + compact scope directory (~50 entries, ZERO 50k loops,
/// ZERO <see cref="MemoryRecord"/> deserializations). Scoped Recall/Add reads ONE contiguous byte
/// range for that scope via a single <see cref="RandomAccess.Read(SafeFileHandle, Span{byte}, long)"/>,
/// and the random-access <c>RecordIndex</c> at the end of the file is loaded lazily only on <c>Show(seq)</c>,
/// <c>Retract(seq)</c>, or full-store operations.
/// </para>
/// </summary>
internal static class MemorySnapshotCodec
{
    private static readonly byte[] Magic = "OMLSNAP3"u8.ToArray();
    private const uint Version = 1;
    private const int HeaderSize = 112;
    private const int DataOffsetFieldPos = 96;
    private const int RecordIndexOffsetFieldPos = 104;

    public static bool TryOpenMetadata(string path, out SnapshotMetadata meta, out SafeFileHandle? handle)
    {
        meta = null!;
        handle = null;
        if (!File.Exists(path)) return false;

        SafeFileHandle? fsHandle = null;
        try
        {
            fsHandle = File.OpenHandle(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.RandomAccess);
            var fileLen = RandomAccess.GetLength(fsHandle);
            if (fileLen < HeaderSize)
            {
                fsHandle.Dispose();
                return false;
            }

            Span<byte> hdr = stackalloc byte[HeaderSize];
            ReadExactly(fsHandle, hdr, 0);
            if (!hdr[..8].SequenceEqual(Magic) || BinaryPrimitives.ReadUInt32LittleEndian(hdr.Slice(8, 4)) != Version)
            {
                fsHandle.Dispose();
                return false;
            }

            var walLen = BinaryPrimitives.ReadInt64LittleEndian(hdr.Slice(12, 8));
            var walMtimeTicks = BinaryPrimitives.ReadInt64LittleEndian(hdr.Slice(20, 8));
            var lastFrameOffset = BinaryPrimitives.ReadInt64LittleEndian(hdr.Slice(28, 8));
            var prevOfLastHash = hdr.Slice(36, 16).ToArray();
            var lastHash = hdr.Slice(52, 16).ToArray();
            var nextSeq = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(68, 4));
            var badCount = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(72, 4));
            var firstBad = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(76, 4));
            var tailBytes = BinaryPrimitives.ReadInt64LittleEndian(hdr.Slice(80, 8));
            var recordCount = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(88, 4));
            var liveCount = BinaryPrimitives.ReadInt32LittleEndian(hdr.Slice(92, 4));
            var dataOffset = BinaryPrimitives.ReadInt64LittleEndian(hdr.Slice(96, 8));
            var recordIndexOffset = BinaryPrimitives.ReadInt64LittleEndian(hdr.Slice(104, 8));

            if (recordCount < 0 || liveCount < 0 ||
                dataOffset < HeaderSize || recordIndexOffset < dataOffset || recordIndexOffset + 4 > fileLen)
            {
                fsHandle.Dispose();
                return false;
            }

            var metaLen = checked((int)(dataOffset - HeaderSize));
            var metaBuf = ArrayPool<byte>.Shared.Rent(metaLen);
            try
            {
                ReadExactly(fsHandle, metaBuf.AsSpan(0, metaLen), HeaderSize);

                using var ms = new MemoryStream(metaBuf, 0, metaLen, writable: false);
                using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

                var probCount = r.ReadInt32();
                if (probCount < 0 || probCount > 1_000_000) { fsHandle.Dispose(); return false; }
                var problems = new List<(int Seq, string Reason)>(probCount);
                for (var i = 0; i < probCount; i++)
                {
                    problems.Add((r.ReadInt32(), r.ReadString()));
                }

                var knownCount = r.ReadInt32();
                if (knownCount < 0 || knownCount > 10_000_000) { fsHandle.Dispose(); return false; }
                var knownEntities = new string[knownCount];
                for (var i = 0; i < knownCount; i++)
                {
                    knownEntities[i] = r.ReadString();
                }

                var repCount = r.ReadInt32();
                if (repCount < 0 || repCount > 10_000_000) { fsHandle.Dispose(); return false; }
                var replaced = new Dictionary<int, (int By, string ByKind)>(repCount);
                for (var i = 0; i < repCount; i++)
                {
                    replaced[r.ReadInt32()] = (r.ReadInt32(), r.ReadString());
                }

                var trapCount = r.ReadInt32();
                if (trapCount < 0 || trapCount > 10_000_000) { fsHandle.Dispose(); return false; }
                var trapSeqs = new int[trapCount];
                for (var i = 0; i < trapCount; i++)
                {
                    trapSeqs[i] = r.ReadInt32();
                }

                var scopeCount = r.ReadInt32();
                if (scopeCount < 0 || scopeCount > 1_000_000) { fsHandle.Dispose(); return false; }
                var scopeDirectory = new Dictionary<string, ScopeChunkInfo>(scopeCount, StringComparer.OrdinalIgnoreCase);
                var dataSpanLen = recordIndexOffset - dataOffset;
                for (var i = 0; i < scopeCount; i++)
                {
                    var scope = r.ReadString();
                    var relOff = r.ReadInt64();
                    var byteLen = r.ReadInt32();
                    var scLive = r.ReadInt32();
                    if (relOff < 0 || byteLen < 0 || scLive < 0 || relOff + byteLen > dataSpanLen)
                    {
                        fsHandle.Dispose();
                        return false;
                    }

                    scopeDirectory[scope] = new ScopeChunkInfo(relOff, byteLen, scLive);
                }

                if (ms.Position != metaLen)
                {
                    fsHandle.Dispose();
                    return false;
                }

                meta = new SnapshotMetadata
                {
                    WalLength = walLen,
                    WalMtimeTicks = walMtimeTicks,
                    LastFrameOffset = lastFrameOffset,
                    PrevOfLastHash = prevOfLastHash,
                    LastHash = lastHash,
                    NextSeq = nextSeq,
                    BadCount = badCount,
                    FirstBad = firstBad,
                    TailBytes = tailBytes,
                    RecordCount = recordCount,
                    LiveCount = liveCount,
                    DataOffset = dataOffset,
                    RecordIndexOffset = recordIndexOffset,
                    Problems = problems,
                    KnownEntities = knownEntities,
                    Replaced = replaced,
                    TrapSeqs = trapSeqs,
                    ScopeDirectory = scopeDirectory,
                };
                handle = fsHandle;
                return true;
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(metaBuf);
            }
        }
        catch
        {
            // Broad on purpose: any failure on a damaged or truncated snapshot means "no snapshot", and the caller rebuilds from the WAL.
            fsHandle?.Dispose();
            return false;
        }
    }

    public static void ReadScopeChunk(
        SafeFileHandle handle,
        SnapshotMetadata meta,
        ScopeChunkInfo chunk,
        Dictionary<int, MemoryRecord> recCache,
        Dictionary<int, string[]> entCache,
        IReadOnlyDictionary<int, (int By, string ByKind)> replaced,
        List<MemoryRecord> output,
        out int hydratedCount)
    {
        hydratedCount = 0;
        if (chunk.ByteLength <= 0) return;

        var buf = ArrayPool<byte>.Shared.Rent(chunk.ByteLength);
        try
        {
            var span = buf.AsSpan(0, chunk.ByteLength);
            ReadExactly(handle, span, meta.DataOffset + chunk.RelDataOffset);

            var pos = 0;
            while (pos < span.Length)
            {
                var (rec, extraEntities, blobLen) = DecodeRecordBlob(span[pos..]);
                pos += blobLen;

                if (rec.Kind == MemoryKinds.Retract || replaced.ContainsKey(rec.Seq))
                {
                    continue;
                }

                if (recCache.TryGetValue(rec.Seq, out var existing))
                {
                    output.Add(existing);
                    continue;
                }

                recCache[rec.Seq] = rec;
                entCache[rec.Seq] = extraEntities ?? rec.Entities;
                output.Add(rec);
                hydratedCount++;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public static SnapshotRecordIndex EnsureRecordIndexLoaded(SafeFileHandle handle, SnapshotMetadata meta, ref SnapshotRecordIndex? index)
    {
        if (index is not null) return index;

        var fileLen = RandomAccess.GetLength(handle);
        var idxLen = checked((int)(fileLen - meta.RecordIndexOffset));
        var buf = ArrayPool<byte>.Shared.Rent(idxLen);
        try
        {
            ReadExactly(handle, buf.AsSpan(0, idxLen), meta.RecordIndexOffset);
            var span = buf.AsSpan(0, idxLen);
            var count = BinaryPrimitives.ReadInt32LittleEndian(span[..4]);
            if (count < 0 || count > 10_000_000 || 4 + count * 16 > idxLen)
            {
                throw new InvalidDataException("Invalid snapshot record index.");
            }

            var seqs = new int[count];
            var relOffsets = new long[count];
            var blobLengths = new int[count];
            var dense = count > 0;
            var pos = 4;
            for (var i = 0; i < count; i++)
            {
                var seq = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos, 4));
                var relOff = BinaryPrimitives.ReadInt64LittleEndian(span.Slice(pos + 4, 8));
                var bLen = BinaryPrimitives.ReadInt32LittleEndian(span.Slice(pos + 12, 4));
                seqs[i] = seq;
                relOffsets[i] = relOff;
                blobLengths[i] = bLen;
                if (dense && seq != i) dense = false;
                pos += 16;
            }

            index = new SnapshotRecordIndex
            {
                Seqs = seqs,
                RelOffsets = relOffsets,
                BlobLengths = blobLengths,
                IsDenseZeroBased = dense,
            };
            return index;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    public static MemoryRecord ReadRecordAt(SafeFileHandle handle, long dataOffset, long relOffset, int blobLength)
    {
        if (blobLength <= 1024)
        {
            Span<byte> buf = stackalloc byte[blobLength];
            ReadExactly(handle, buf, dataOffset + relOffset);
            return DecodeRecordBlob(buf).Record;
        }

        var rented = ArrayPool<byte>.Shared.Rent(blobLength);
        try
        {
            var span = rented.AsSpan(0, blobLength);
            ReadExactly(handle, span, dataOffset + relOffset);
            return DecodeRecordBlob(span).Record;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(rented);
        }
    }

    public static List<MemoryRecord> ReadAllRecords(
        SafeFileHandle handle,
        SnapshotMetadata meta,
        ref SnapshotRecordIndex? index,
        IReadOnlyDictionary<int, MemoryRecord> alreadyLoaded,
        out int newlyHydrated)
    {
        var idx = EnsureRecordIndexLoaded(handle, meta, ref index);
        var count = idx.Seqs.Length;
        var result = new List<MemoryRecord>(count);
        newlyHydrated = 0;
        if (count == 0) return result;

        var dataLen = checked((int)(meta.RecordIndexOffset - meta.DataOffset));
        var allBytes = ArrayPool<byte>.Shared.Rent(dataLen);
        try
        {
            ReadExactly(handle, allBytes.AsSpan(0, dataLen), meta.DataOffset);
            for (var i = 0; i < count; i++)
            {
                var seq = idx.Seqs[i];
                if (alreadyLoaded.TryGetValue(seq, out var cached))
                {
                    result.Add(cached);
                    continue;
                }

                var span = allBytes.AsSpan(checked((int)idx.RelOffsets[i]), idx.BlobLengths[i]);
                result.Add(DecodeRecordBlob(span).Record);
                newlyHydrated++;
            }

            return result;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(allBytes);
        }
    }

    public static void WriteAtomic(string path, SnapshotState state)
    {
        var full = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var tmp = full + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var byScope = new Dictionary<string, List<MemoryRecord>>(StringComparer.OrdinalIgnoreCase);
            var nonLive = new List<MemoryRecord>();
            foreach (var r in state.Records)
            {
                if (r.Kind != MemoryKinds.Retract && !state.Replaced.ContainsKey(r.Seq))
                {
                    if (!byScope.TryGetValue(r.Scope, out var list))
                    {
                        byScope[r.Scope] = list = [];
                    }

                    list.Add(r);
                }
                else
                {
                    nonLive.Add(r);
                }
            }

            var recCount = state.Records.Count;
            var indexEntries = new List<(int Seq, long RelOffset, int BlobLength)>(recCount);
            var scopeDirEntries = new List<(string Scope, long RelOffset, int ByteLength, int LiveCount)>(byScope.Count);

            using var dataMs = new MemoryStream(Math.Max(256, recCount * 160));
            using var dataW = new BinaryWriter(dataMs, Encoding.UTF8, leaveOpen: true);

            var hash16 = new byte[16];

            void WriteBlob(MemoryRecord rec)
            {
                var relOffset = dataMs.Position;
                var payload = MemoryWalStore.EncodePayload(rec);
                dataW.Write(payload.Length);
                dataW.Write(payload);

                Array.Clear(hash16);
                if (!string.IsNullOrEmpty(rec.Hash) && rec.Hash.Length == 32)
                {
                    try { _ = Convert.FromHexString(rec.Hash.AsSpan(), hash16, out _, out _); }
                    catch (Exception e) when (e is FormatException or ArgumentException) { Array.Clear(hash16); }
                }

                dataW.Write(hash16);

                // Persist pre-extracted entity list when regex extraction finds entities not already in rec.Entities
                if (rec.Kind != MemoryKinds.Retract && !state.Replaced.ContainsKey(rec.Seq))
                {
                    var fullEnts = MemoryGraphIndex.ExtractEntities(rec);
                    if (fullEnts.Length == rec.Entities.Length && fullEnts.SequenceEqual(rec.Entities, StringComparer.Ordinal))
                    {
                        dataW.Write((byte)0);
                    }
                    else
                    {
                        dataW.Write((byte)1);
                        dataW.Write(fullEnts.Length);
                        foreach (var e in fullEnts) dataW.Write(e);
                    }
                }
                else
                {
                    dataW.Write((byte)0);
                }

                dataW.Flush();
                var blobLen = checked((int)(dataMs.Position - relOffset));
                indexEntries.Add((rec.Seq, relOffset, blobLen));
            }

            foreach (var (scope, list) in byScope.OrderBy(static kv => kv.Key, StringComparer.OrdinalIgnoreCase))
            {
                list.Sort(static (a, b) => a.Seq.CompareTo(b.Seq));
                var startOff = dataMs.Position;
                foreach (var rec in list)
                {
                    WriteBlob(rec);
                }

                var byteLen = checked((int)(dataMs.Position - startOff));
                scopeDirEntries.Add((scope, startOff, byteLen, list.Count));
            }

            nonLive.Sort(static (a, b) => a.Seq.CompareTo(b.Seq));
            foreach (var rec in nonLive)
            {
                WriteBlob(rec);
            }

            indexEntries.Sort(static (a, b) => a.Seq.CompareTo(b.Seq));

            var liveCount = scopeDirEntries.Sum(static s => s.LiveCount);

            using var metaMs = new MemoryStream(Math.Max(512, scopeDirEntries.Count * 40 + state.Replaced.Count * 20));
            using (var w = new BinaryWriter(metaMs, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(Magic);
                w.Write(Version);
                w.Write(state.WalLength);
                w.Write(state.WalMtimeTicks);
                w.Write(state.LastFrameOffset);
                w.Write(state.PrevOfLastHash.AsSpan(0, 16));
                w.Write(state.LastHash.AsSpan(0, 16));
                w.Write(state.NextSeq);
                w.Write(state.BadCount);
                w.Write(state.FirstBad);
                w.Write(state.TailBytes);
                w.Write(recCount);
                w.Write(liveCount);
                w.Write(0L); // DataOffset placeholder
                w.Write(0L); // RecordIndexOffset placeholder

                w.Write(state.Problems.Count);
                foreach (var (pSeq, pReason) in state.Problems)
                {
                    w.Write(pSeq);
                    w.Write(pReason);
                }

                w.Write(state.KnownEntities.Length);
                foreach (var ke in state.KnownEntities)
                {
                    w.Write(ke);
                }

                w.Write(state.Replaced.Count);
                foreach (var (seq, by) in state.Replaced)
                {
                    w.Write(seq);
                    w.Write(by.By);
                    w.Write(by.ByKind);
                }

                w.Write(state.TrapSeqs.Length);
                foreach (var ts in state.TrapSeqs)
                {
                    w.Write(ts);
                }

                w.Write(scopeDirEntries.Count);
                foreach (var (sc, relOff, bLen, scLive) in scopeDirEntries)
                {
                    w.Write(sc);
                    w.Write(relOff);
                    w.Write(bLen);
                    w.Write(scLive);
                }

                w.Flush();
            }

            var metaBytes = metaMs.GetBuffer();
            var metaLen = checked((int)metaMs.Length);
            var dataLen = checked((int)dataMs.Length);
            long dataOffset = metaLen;
            long recordIndexOffset = dataOffset + dataLen;
            BinaryPrimitives.WriteInt64LittleEndian(metaBytes.AsSpan(DataOffsetFieldPos, 8), dataOffset);
            BinaryPrimitives.WriteInt64LittleEndian(metaBytes.AsSpan(RecordIndexOffsetFieldPos, 8), recordIndexOffset);

            var idxBytesLen = 4 + indexEntries.Count * 16;
            var idxBytes = ArrayPool<byte>.Shared.Rent(idxBytesLen);
            try
            {
                BinaryPrimitives.WriteInt32LittleEndian(idxBytes.AsSpan(0, 4), indexEntries.Count);
                var p = 4;
                foreach (var (seq, relOff, bLen) in indexEntries)
                {
                    BinaryPrimitives.WriteInt32LittleEndian(idxBytes.AsSpan(p, 4), seq);
                    BinaryPrimitives.WriteInt64LittleEndian(idxBytes.AsSpan(p + 4, 8), relOff);
                    BinaryPrimitives.WriteInt32LittleEndian(idxBytes.AsSpan(p + 12, 4), bLen);
                    p += 16;
                }

                using var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None, bufferSize: 65536);
                fs.Write(metaBytes, 0, metaLen);
                fs.Write(dataMs.GetBuffer(), 0, dataLen);
                fs.Write(idxBytes, 0, idxBytesLen);
                fs.Flush(true);
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(idxBytes);
            }

            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            // Broad on purpose: the snapshot is an optional cache, a failed write must never fail the caller.
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    // Best effort: a leftover tmp file is overwritten by the next write.
                }
            }
        }
    }

    private static (MemoryRecord Record, string[]? ExtraEntities, int BlobLength) DecodeRecordBlob(ReadOnlySpan<byte> blob)
    {
        var payloadLen = BinaryPrimitives.ReadInt32LittleEndian(blob[..4]);
        if (payloadLen <= 0 || 4 + payloadLen + 17 > blob.Length)
        {
            throw new InvalidDataException("Invalid snapshot record payload length.");
        }

        var rec = MemoryWalStore.DecodePayload(blob.Slice(4, payloadLen));
        rec.Hash = Convert.ToHexString(blob.Slice(4 + payloadLen, 16)).ToLowerInvariant();
        var pos = 4 + payloadLen + 16;

        string[]? extraEntities = null;
        var hasExtra = blob[pos++];
        if (hasExtra != 0)
        {
            var entCount = BinaryPrimitives.ReadInt32LittleEndian(blob.Slice(pos, 4));
            pos += 4;
            if (entCount < 0 || entCount > 10_000) throw new InvalidDataException("Invalid entity count.");
            extraEntities = entCount == 0 ? [] : new string[entCount];
            for (var i = 0; i < entCount; i++)
            {
                var strLen = Read7BitInt(blob, ref pos);
                extraEntities[i] = strLen == 0 ? "" : Encoding.UTF8.GetString(blob.Slice(pos, strLen));
                pos += strLen;
            }
        }

        return (rec, extraEntities, pos);
    }

    private static int Read7BitInt(ReadOnlySpan<byte> span, ref int pos)
    {
        uint result = 0;
        for (var shift = 0; shift < 35; shift += 7)
        {
            var b = span[pos++];
            result |= (uint)(b & 0x7F) << shift;
            if ((b & 0x80) == 0) return checked((int)result);
        }

        throw new FormatException("Invalid 7-bit integer.");
    }

    private static void ReadExactly(SafeFileHandle handle, Span<byte> destination, long offset)
    {
        var total = 0;
        while (total < destination.Length)
        {
            var read = RandomAccess.Read(handle, destination[total..], offset + total);
            if (read <= 0)
            {
                throw new EndOfStreamException("Unexpected end of snapshot file.");
            }

            total += read;
        }
    }
}
