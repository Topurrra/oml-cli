using System.Buffers.Binary;
using System.Text;
using OmlMemory.Models;

namespace OmlMemory.Storage;

internal sealed class SnapshotState
{
    public long WalLength { get; init; }
    public byte[] LastHash { get; init; } = new byte[16];
    public int NextSeq { get; init; }
    public int BadCount { get; init; }
    public int FirstBad { get; init; } = -1;
    public long TailBytes { get; init; }
    public List<(int Seq, string Reason)> Problems { get; init; } = [];
    public List<MemoryRecord> Records { get; init; } = [];
}

/// <summary>
/// Atomic binary snapshot cache (<c>memory.snap</c>) so <c>OmlMemoryEngine.Open</c> can
/// hydrate in-memory state in a single sequential read without re-hashing every WAL frame.
/// </summary>
internal static class MemorySnapshotCodec
{
    private static readonly byte[] Magic = "OMLSNAP1"u8.ToArray();
    private const uint Version = 1;

    public static bool TryRead(string path, out SnapshotState state)
    {
        state = null!;
        if (!File.Exists(path)) return false;

        try
        {
            var data = File.ReadAllBytes(path);
            if (data.Length < 48 || !data.AsSpan(0, 8).SequenceEqual(Magic))
                return false;

            using var ms = new MemoryStream(data, writable: false);
            using var r = new BinaryReader(ms, Encoding.UTF8, leaveOpen: true);

            _ = r.ReadBytes(8);
            var ver = r.ReadUInt32();
            if (ver != Version) return false;

            var walLen = r.ReadInt64();
            var lastHash = r.ReadBytes(16);
            if (lastHash.Length != 16) return false;

            var nextSeq = r.ReadInt32();
            var badCount = r.ReadInt32();
            var firstBad = r.ReadInt32();
            var tailBytes = r.ReadInt64();

            var probCount = r.ReadInt32();
            if (probCount < 0 || probCount > 1_000_000) return false;
            var problems = new List<(int Seq, string Reason)>(probCount);
            for (var i = 0; i < probCount; i++)
            {
                var pSeq = r.ReadInt32();
                var pReason = r.ReadString();
                problems.Add((pSeq, pReason));
            }

            var recCount = r.ReadInt32();
            if (recCount < 0 || recCount > 10_000_000) return false;
            var records = new List<MemoryRecord>(recCount);
            for (var i = 0; i < recCount; i++)
            {
                var payloadLen = r.ReadInt32();
                if (payloadLen <= 0 || payloadLen > 16 * 1024 * 1024) return false;
                var payload = r.ReadBytes(payloadLen);
                if (payload.Length != payloadLen) return false;

                var rec = MemoryWalStore.DecodePayload(payload);
                rec.Hash = r.ReadString();
                records.Add(rec);
            }

            if (ms.Position != data.Length)
                return false;

            state = new SnapshotState
            {
                WalLength = walLen,
                LastHash = lastHash,
                NextSeq = nextSeq,
                BadCount = badCount,
                FirstBad = firstBad,
                TailBytes = tailBytes,
                Problems = problems,
                Records = records,
            };
            return true;
        }
        catch
        {
            return false;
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
            using (var ms = new MemoryStream(Math.Max(256, state.Records.Count * 192)))
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(Magic);
                w.Write(Version);
                w.Write(state.WalLength);
                w.Write(state.LastHash.AsSpan(0, 16));
                w.Write(state.NextSeq);
                w.Write(state.BadCount);
                w.Write(state.FirstBad);
                w.Write(state.TailBytes);

                w.Write(state.Problems.Count);
                foreach (var (pSeq, pReason) in state.Problems)
                {
                    w.Write(pSeq);
                    w.Write(pReason);
                }

                w.Write(state.Records.Count);
                foreach (var rec in state.Records)
                {
                    var payload = MemoryWalStore.EncodePayload(rec);
                    w.Write(payload.Length);
                    w.Write(payload);
                    w.Write(rec.Hash);
                }

                w.Flush();
                File.WriteAllBytes(tmp, ms.GetBuffer().AsSpan(0, (int)ms.Length).ToArray());
            }

            File.Move(tmp, full, overwrite: true);
        }
        catch
        {
            if (File.Exists(tmp))
            {
                try { File.Delete(tmp); } catch { /* ignore */ }
            }
        }
    }
}
