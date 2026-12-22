using System.Security.Cryptography;
using System.Text;
using OmlMemory.Models;
using OmlSearch.Index;
using OmlSearch.Models;

namespace OmlMemory.Engine;

/// <summary>
/// Scoped recall with an embedder searches an index built over exactly the records the scope (and kind) sees, so its
/// BM25 statistics are the scope's own. Building one costs a re-embedding and a full build of every record, so the
/// built segment bytes are kept in files, one per distinct record list, and opened memory-mapped: a repeat recall
/// (also one made by a later process) opens the file instead of building. A file holds the bytes the in-memory build
/// would have produced for the same documents, so every search over it answers bit for bit as before.
/// </summary>
/// <remarks>
/// A file is named by a fingerprint of everything that decides its bytes: the records in order (seq, chained record
/// hash, kind, scope), the search options and the embedder's model, and the exact OmlSearch and OmlMemory
/// builds. The fingerprint is also stored in the segment as its signature and checked on open, so a file that does
/// not belong to its name is never used. Files are derived data: any problem reading or writing one falls back to the
/// in-memory build, and the folder is trimmed to a byte budget, least recently used first.
/// </remarks>
internal sealed class ScopedSegmentCache(string directory, long maxBytes)
{
    private const string Extension = ".seg";
    private const string TempExtension = ".tmp";

    // Bump when the way documents are made from records or the file layout changes.
    private const int Layout = 1;

    private int _diskHits;
    private int _writes;
    private int _writeFailures;

    public string Folder { get; } = directory;

    public long MaxBytes { get; } = maxBytes;

    /// <summary>Segments opened from a file instead of being built.</summary>
    public int DiskHits => Volatile.Read(ref _diskHits);

    /// <summary>Segments written to a file.</summary>
    public int Writes => Volatile.Read(ref _writes);

    /// <summary>
    /// The fingerprint of a record list as a scoped index sees it, or null when it cannot be told apart safely (a record
    /// without a chained hash, or a domain pack whose settings are not part of the options' text).
    /// </summary>
    public static string? Fingerprint(List<MemoryRecord> records, SearchOptions options)
    {
        if (options.Embedder is null || options.DomainPack.Concepts.Count > 0)
        {
            return null;
        }

        using var sha = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var head = Encoding.UTF8.GetBytes(
            $"oml-scoped-segment|{Layout}|{typeof(SegmentSearchIndex).Module.ModuleVersionId}|{typeof(ScopedSegmentCache).Module.ModuleVersionId}|" +
            $"{options.Embedder.ModelId}|{options.Embedder.Dimensions}|{options}|{records.Count}|");
        sha.AppendData(head);

        var buffer = new byte[1 << 16];
        var used = 0;
        foreach (var r in records)
        {
            if (r.Hash.Length == 0)
            {
                return null;
            }

            // Worst case per record: 4 + 3 separators + hash + kind + scope, in UTF-8.
            var need = 16 + ((r.Hash.Length + r.Kind.Length + r.Scope.Length) * 3);
            if (used + need > buffer.Length)
            {
                sha.AppendData(buffer.AsSpan(0, used));
                used = 0;
                if (need > buffer.Length)
                {
                    buffer = new byte[need];
                }
            }

            var span = buffer.AsSpan(used);
            System.Buffers.Binary.BinaryPrimitives.WriteInt32LittleEndian(span, r.Seq);
            var n = 4;
            n += Encoding.UTF8.GetBytes(r.Hash, span[n..]);
            span[n++] = 0;
            n += Encoding.UTF8.GetBytes(r.Kind, span[n..]);
            span[n++] = 0;
            n += Encoding.UTF8.GetBytes(r.Scope, span[n..]);
            span[n++] = 0;
            used += n;
        }

        sha.AppendData(buffer.AsSpan(0, used));
        return Convert.ToHexString(sha.GetHashAndReset().AsSpan(0, 16));
    }

    /// <summary>
    /// The group a file belongs to: the scope and kind it was built for. Only the newest <see cref="VersionsPerGroup"/>
    /// files of a group are kept, so the versions an add leaves behind do not pile up until the byte budget is reached.
    /// </summary>
    public static string GroupOf(string scope, string? kind) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(scope + "\0" + (kind ?? "\u0001"))).AsSpan(0, 6));

    private const int VersionsPerGroup = 2;

    private string PathOf(string group, string key) => Path.Combine(Folder, group + "-" + key + Extension);

    /// <summary>The segment kept for <paramref name="key"/>, opened memory-mapped, or null when there is none (or it cannot be used).</summary>
    public SegmentSearchIndex? TryOpen(string group, string key, SearchOptions options)
    {
        var path = PathOf(group, key);
        try
        {
            if (!File.Exists(path))
            {
                return null;
            }

            var index = SegmentSearchIndex.OpenFile(path, options, key);
            Interlocked.Increment(ref _diskHits);
            try
            {
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // the stamp only orders eviction
            }

            return index;
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException or ArgumentException)
        {
            // A damaged, foreign or locked file: drop it if we can and build as if it was never there.
            TryDelete(path);
            return null;
        }
    }

    private readonly List<Task> _pending = [];

    /// <summary>
    /// Builds the segment of <paramref name="docs"/> (signed with <paramref name="key"/>) in memory and returns it; a worker
    /// keeps its bytes in a file under <paramref name="key"/> for later recalls, so the recall itself never waits on the disk.
    /// </summary>
    public SegmentSearchIndex Build(string group, string key, IReadOnlyList<SearchDocument> docs, SearchOptions options)
    {
        var bytes = ParallelSegmentBuilder.BuildBytes(docs, options, key);
        if (bytes.LongLength <= MaxBytes && Volatile.Read(ref _writeFailures) < 3)
        {
            var task = Task.Run(() => Write(group, key, bytes));
            lock (_pending)
            {
                _pending.RemoveAll(static t => t.IsCompleted);
                _pending.Add(task);
            }
        }

        return SegmentSearchIndex.FromBytes(bytes, options, key);
    }

    /// <summary>Waits for the files being written (tests, and before the engine closes so a short-lived process keeps what it built).</summary>
    public void Drain()
    {
        Task[] tasks;
        lock (_pending)
        {
            tasks = [.. _pending];
            _pending.Clear();
        }

        foreach (var t in tasks)
        {
            try
            {
                t.Wait();
            }
            catch (AggregateException)
            {
                // a failed write is only a missing cache file
            }
        }
    }

    private void Write(string group, string key, byte[] bytes)
    {
        var path = PathOf(group, key);
        string? temp = null;
        try
        {
            if (File.Exists(path))
            {
                return;
            }

            Directory.CreateDirectory(Folder);
            temp = path + "." + Guid.NewGuid().ToString("N") + TempExtension;
            File.WriteAllBytes(temp, bytes);
            try
            {
                File.Move(temp, path);
                Interlocked.Increment(ref _writes);
            }
            catch (IOException) when (File.Exists(path))
            {
                // another recall (or process) kept the same file first; its bytes are the same
                TryDelete(temp);
            }

            temp = null;
            Trim(path, group + "-");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Interlocked.Increment(ref _writeFailures);
            if (temp is not null)
            {
                TryDelete(temp);
            }
        }
    }

    /// <summary>
    /// Deletes the group's files beyond its newest <see cref="VersionsPerGroup"/>, then the least recently used files until
    /// the folder is within its byte budget (never <paramref name="keepPath"/>). Files another process holds open stay.
    /// </summary>
    private void Trim(string keepPath, string groupPrefix)
    {
        try
        {
            var files = new DirectoryInfo(Folder).GetFiles();
            long total = 0;
            var stale = DateTime.UtcNow.AddMinutes(-10);
            var kept = new List<FileInfo>(files.Length);
            var sameGroup = new List<FileInfo>(4);
            foreach (var f in files)
            {
                if (f.Name.EndsWith(Extension, StringComparison.Ordinal) && f.Name.StartsWith(groupPrefix, StringComparison.Ordinal))
                {
                    sameGroup.Add(f);
                }
            }

            if (sameGroup.Count > VersionsPerGroup)
            {
                sameGroup.Sort(static (a, b) => b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc));
                for (var i = VersionsPerGroup; i < sameGroup.Count; i++)
                {
                    if (!string.Equals(sameGroup[i].FullName, keepPath, StringComparison.OrdinalIgnoreCase))
                    {
                        TryDelete(sameGroup[i].FullName);
                    }
                }

                files = new DirectoryInfo(Folder).GetFiles();
            }

            foreach (var f in files)
            {
                if (f.Name.EndsWith(TempExtension, StringComparison.Ordinal))
                {
                    if (f.LastWriteTimeUtc < stale)
                    {
                        TryDelete(f.FullName);
                    }

                    continue;
                }

                if (f.Name.EndsWith(Extension, StringComparison.Ordinal))
                {
                    total += f.Length;
                    kept.Add(f);
                }
            }

            if (total <= MaxBytes)
            {
                return;
            }

            kept.Sort(static (a, b) => a.LastWriteTimeUtc.CompareTo(b.LastWriteTimeUtc));
            foreach (var f in kept)
            {
                if (total <= MaxBytes)
                {
                    break;
                }

                if (string.Equals(f.FullName, keepPath, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (TryDelete(f.FullName))
                {
                    total -= f.Length;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // trimming is best effort
        }
    }

    private static bool TryDelete(string path)
    {
        try
        {
            File.Delete(path);
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}
