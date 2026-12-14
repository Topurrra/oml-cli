using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using OmlMemory.Models;
namespace OmlMemory.Storage;

public sealed partial class MemoryWalStore
{
    /// <summary>
    /// Prepares the memory folder (no WAL is created) so the lock file can be taken before a WAL exists.
    /// </summary>
    internal static MemoryWalStore Prepare(string folder)
    {
        var store = new MemoryWalStore(folder);
        Directory.CreateDirectory(store.MemoryDir);
        return store;
    }

    /// <summary>
    /// Writes a complete hash-chained WAL for <paramref name="records"/> to a temp file in the same folder,
    /// flushes it to disk and moves it into place atomically, holding the WAL lock. Either no memory.wal
    /// or a complete one exists afterwards; a second concurrent import fails with a clear error.
    /// </summary>
    internal static void InstallAtomically(string folder, IReadOnlyList<MemoryRecord> records, bool overwrite)
    {
        var store = Prepare(folder);
        store.WithLock(() =>
        {
            if (File.Exists(store.WalPath) && !overwrite)
            {
                throw new MemoryException(
                    $"WAL store already exists at '{store.WalPath}'.",
                    1,
                    "Another import may have just finished. Open it as it is, or pass overwriteExistingWal: true to " +
                        "replace it.");
            }

            var temp = store.WalPath + ".import-" + Guid.NewGuid().ToString("N")[..12] + ".tmp";
            try
            {
                using (var fs = new FileStream(
                    temp,
                    FileMode.CreateNew,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 65536))
                {
                    var hdr = new byte[HeaderBytes];
                    Magic.CopyTo(hdr, 0);
                    BinaryPrimitives.WriteUInt32LittleEndian(hdr.AsSpan(8), FormatVersion);
                    fs.Write(hdr);
                    var prev = new byte[HashBytes];
                    Span<byte> chain16 = stackalloc byte[HashBytes];
                    foreach (var r in records)
                    {
                        var rented = BuildFramePooled(r, prev, out var frameLen, chain16);
                        try
                        {
                            fs.Write(rented.AsSpan(0, frameLen));
                        }
                        finally
                        {
                            ReturnFrame(rented, frameLen);
                        }

                        prev = chain16.ToArray();
                    }

                    fs.Flush(true);
                }

                if (overwrite)
                {
                    // Stale caches go first: a crash after this point leaves the old WAL with no cache, which is
                    // rebuilt.
                    if (File.Exists(store.SnapshotPath)) File.Delete(store.SnapshotPath);
                    if (File.Exists(store.GraphPath)) File.Delete(store.GraphPath);
                    if (File.Exists(store.SealPath)) File.Delete(store.SealPath);
                    var searchDir = Path.Combine(store.MemoryDir, "search");
                    if (Directory.Exists(searchDir)) Directory.Delete(searchDir, recursive: true);
                }

                try
                {
                    File.Move(temp, store.WalPath, overwrite);
                }
                catch (IOException) when (!overwrite && File.Exists(store.WalPath))
                {
                    throw new MemoryException(
                        $"WAL store already exists at '{store.WalPath}'.",
                        1,
                        "Another import may have just finished. Open it as it is, or pass overwriteExistingWal: true " +
                            "to replace it.");
                }
            }
            finally
            {
                BestEffort.DeleteFile(temp);
            }

            return 0;
        });
    }

    /// <summary>
    /// Turns a legacy scan into WAL records for every place 0..total-1: readable records keep their number,
    /// every unreadable one (also trailing ones) becomes a non-live tombstone that says why.
    /// </summary>
    internal static List<MemoryRecord> LegacyToWalRecords(
        List<MemoryRecord> records,
        List<LegacyMemoryStore.Problem> problems,
        int total)
    {
        var bySeq = new Dictionary<int, MemoryRecord>(records.Count);
        foreach (var r in records) bySeq[r.Seq] = r;
        var reasons = new Dictionary<int, string>();
        foreach (var p in problems) reasons.TryAdd(p.Id, p.What);

        var fallbackTs = records.Count > 0 ? records[0].TimestampUtc : LegacyLogFormat.NowIso();
        var lastTs = fallbackTs;
        var result = new List<MemoryRecord>(total);
        for (var i = 0; i < total; i++)
        {
            if (bySeq.TryGetValue(i, out var rec))
            {
                result.Add(rec);
                lastTs = rec.TimestampUtc;
                continue;
            }

            var what = reasons.TryGetValue(i, out var w) ? w.Replace('\r', ' ').Replace('\n', ' ') : "unreadable";
            result.Add(new MemoryRecord
            {
                Seq = i,
                TimestampUtc = lastTs,
                Kind = MemoryKinds.Retract,
                Confidence = 0,
                Supersedes = -1,
                Source = "import",
                Method = LegacyTombstoneMethod,
                Text = $"Legacy record #{i} omitted (failed integrity check)",
                Why = $"legacy record {i} failed its integrity check: {what}",
            });
        }

        return result;
    }

    /// <summary>Method value of a placeholder written for an unreadable legacy record.</summary>
    internal const string LegacyTombstoneMethod = "legacy-corrupt";
}
