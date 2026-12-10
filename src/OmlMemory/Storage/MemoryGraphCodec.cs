using System.Text;

namespace OmlMemory.Storage;

internal sealed class GraphSnapshotState
{
    public long WalLength { get; init; }
    public long WalMtimeTicks { get; init; }
    public byte[] LastHash { get; init; } = new byte[16];
    public int NextSeq { get; init; }
    public List<(int Seq, string[] Entities)> Records { get; init; } = [];
}

/// <summary>
/// Atomic binary persistence cache (<c>memory.graph</c>) for the extracted entity co-occurrence graph,
/// keyed by WAL fingerprint (<see cref="WalLength"/>, <see cref="WalMtimeTicks"/>, <see cref="LastHash"/>).
/// </summary>
internal static class MemoryGraphCodec
{
    private static readonly byte[] Magic = "OMLGRPH1"u8.ToArray();
    private const uint Version = 1;

    public static bool TryRead(string path, out GraphSnapshotState state)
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
            if (r.ReadUInt32() != Version) return false;

            var walLen = r.ReadInt64();
            var walMtimeTicks = r.ReadInt64();
            var lastHash = r.ReadBytes(16);
            if (lastHash.Length != 16) return false;
            var nextSeq = r.ReadInt32();

            var entCount = r.ReadInt32();
            if (entCount < 0 || entCount > 10_000_000) return false;
            var entityTable = new string[entCount];
            for (var i = 0; i < entCount; i++)
            {
                entityTable[i] = r.ReadString();
            }

            var recCount = r.ReadInt32();
            if (recCount < 0 || recCount > 10_000_000) return false;
            var records = new List<(int Seq, string[] Entities)>(recCount);
            for (var i = 0; i < recCount; i++)
            {
                var seq = r.ReadInt32();
                var n = r.ReadInt32();
                if (n < 0 || n > 100_000) return false;
                var ents = new string[n];
                for (var j = 0; j < n; j++)
                {
                    var idx = r.ReadInt32();
                    if ((uint)idx >= (uint)entCount) return false;
                    ents[j] = entityTable[idx];
                }

                records.Add((seq, ents));
            }

            if (ms.Position != data.Length) return false;

            state = new GraphSnapshotState
            {
                WalLength = walLen,
                WalMtimeTicks = walMtimeTicks,
                LastHash = lastHash,
                NextSeq = nextSeq,
                Records = records,
            };
            return true;
        }
        catch
        {
            // Broad on purpose: any failure on a damaged or truncated cache file means "no snapshot", and the caller rebuilds from the WAL.
            return false;
        }
    }

    public static void WriteAtomic(string path, GraphSnapshotState state)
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
            var entityToId = new Dictionary<string, int>(StringComparer.Ordinal);
            var entityList = new List<string>();
            foreach (var (_, ents) in state.Records)
            {
                foreach (var e in ents)
                {
                    if (!entityToId.ContainsKey(e))
                    {
                        entityToId[e] = entityList.Count;
                        entityList.Add(e);
                    }
                }
            }

            using (var ms = new MemoryStream(Math.Max(256, state.Records.Count * 24 + entityList.Count * 24)))
            using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
            {
                w.Write(Magic);
                w.Write(Version);
                w.Write(state.WalLength);
                w.Write(state.WalMtimeTicks);
                w.Write(state.LastHash.AsSpan(0, 16));
                w.Write(state.NextSeq);

                w.Write(entityList.Count);
                foreach (var e in entityList) w.Write(e);

                w.Write(state.Records.Count);
                foreach (var (seq, ents) in state.Records)
                {
                    w.Write(seq);
                    w.Write(ents.Length);
                    foreach (var e in ents)
                    {
                        w.Write(entityToId[e]);
                    }
                }

                w.Flush();
                File.WriteAllBytes(tmp, ms.GetBuffer().AsSpan(0, (int)ms.Length).ToArray());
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
