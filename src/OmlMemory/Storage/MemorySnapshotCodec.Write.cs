using System.Buffers;
using System.Buffers.Binary;
using System.Text;
using Microsoft.Win32.SafeHandles;
using OmlMemory.Graph;
using OmlMemory.Models;

namespace OmlMemory.Storage;

internal static partial class MemorySnapshotCodec
{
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
}
