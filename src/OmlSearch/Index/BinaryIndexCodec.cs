using System.Text;
using OmlSearch.Models;

namespace OmlSearch.Index;

/// <summary>
/// Safe binary codec for persisting and loading <see cref="BaselineSearchIndex"/> files with bounds verification.
/// </summary>
public static class BinaryIndexCodec
{
    private const uint Magic = 0x534C4D4F; // "OMLS" little-endian
    private const int FormatVersion = 1;

    public static void Save(string path, BaselineSearchIndex index, string? signatureKey = null)
    {
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(index);

        var fullPath = Path.GetFullPath(path);
        var dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }

        var temp = fullPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var w = new BinaryWriter(new BufferedStream(File.Create(temp), 1 << 20), Encoding.UTF8))
            {
                w.Write(Magic);
                w.Write(FormatVersion);
                w.Write(signatureKey ?? "");
                w.Write(index.Docs.Count);

                for (var d = 0; d < index.Docs.Count; d++)
                {
                    var doc = index.Docs[d];
                    w.Write(doc.Id);
                    w.Write(doc.Kind);
                    w.Write(doc.Title);
                    w.Write(doc.Open);
                    w.Write(doc.Keys);
                    w.Write(doc.Body);
                    w.Write(doc.Shown);
                    w.Write(doc.Parent ?? "");
                    w.Write(doc.TitleIsName);

                    w.Write(doc.Names.Length);
                    foreach (var n in doc.Names) w.Write(n);

                    w.Write(doc.Tags.Length);
                    foreach (var tag in doc.Tags) w.Write(tag);

                    w.Write(doc.TimestampUtc?.UtcTicks ?? -1L);

                    for (var f = 0; f < 3; f++)
                    {
                        w.Write(index.Lengths[d][f]);
                        w.Write(index.Tf[d][f].Count);
                        foreach (var (t, c) in index.Tf[d][f])
                        {
                            w.Write(t);
                            w.Write(c);
                        }
                    }
                }

                w.Write(index.Words.Count);
                foreach (var (k, v) in index.Words)
                {
                    w.Write(k);
                    w.Write(v);
                }

                w.Write(index.WordCounts.Count);
                foreach (var (k, v) in index.WordCounts)
                {
                    w.Write(k);
                    w.Write(v);
                }
            }

            File.Move(temp, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temp))
            {
                try { File.Delete(temp); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* best-effort temp cleanup; the original error is rethrown */ }
            }
        }
    }

    public static BaselineSearchIndex? Load(string path, SearchOptions? options = null, string? expectedSignatureKey = null)
    {
        try
        {
            return LoadCore(path, options, expectedSignatureKey);
        }
        catch (EndOfStreamException ex)
        {
            throw new InvalidDataException("Truncated OMLS index file.", ex);
        }
        catch (FormatException ex)
        {
            throw new InvalidDataException("Corrupted OMLS index encoding.", ex);
        }
        catch (IOException ex)
        {
            throw new InvalidDataException("OMLS index I/O error.", ex);
        }
    }

    private static BaselineSearchIndex? LoadCore(string path, SearchOptions? options, string? expectedSignatureKey)
    {
        ArgumentNullException.ThrowIfNull(path);
        if (!File.Exists(path))
        {
            return null;
        }

        using var stream = File.OpenRead(path);
        using var r = new BinaryReader(new BufferedStream(stream, 1 << 20), Encoding.UTF8);

        int ReadBoundedCount()
        {
            var n = r.ReadInt32();
            if (n < 0 || n > stream.Length)
            {
                throw new InvalidDataException($"Corrupted index count: {n}");
            }

            return n;
        }

        string ReadStr()
        {
            var len = r.Read7BitEncodedInt();
            if (len < 0 || len > stream.Length - r.BaseStream.Position)
            {
                throw new InvalidDataException($"Corrupted index string length: {len}");
            }

            var bytes = r.ReadBytes(len);
            if (bytes.Length != len)
            {
                throw new InvalidDataException("Truncated index string.");
            }

            return Encoding.UTF8.GetString(bytes);
        }

        if (stream.Length < 12)
        {
            throw new InvalidDataException("Index file is truncated.");
        }

        var magic = r.ReadUInt32();
        if (magic != Magic)
        {
            throw new InvalidDataException("Invalid index magic header.");
        }

        var version = r.ReadInt32();
        if (version != FormatVersion)
        {
            throw new InvalidDataException($"Unsupported index version: {version}");
        }

        var key = ReadStr();
        if (expectedSignatureKey is not null && !string.Equals(key, expectedSignatureKey, StringComparison.Ordinal))
        {
            return null;
        }

        var count = ReadBoundedCount();
        var docs = new List<SearchDocument>(count);
        var tf = new Dictionary<string, int>[count][];
        var length = new int[count][];

        for (var d = 0; d < count; d++)
        {
            var id = ReadStr();
            var kind = ReadStr();
            var title = ReadStr();
            var open = ReadStr();
            var keys = ReadStr();
            var body = ReadStr();
            var shown = ReadStr();
            var parent = ReadStr();
            var titleIsName = r.ReadBoolean();

            var nameCount = ReadBoundedCount();
            var names = new string[nameCount];
            for (var n = 0; n < nameCount; n++) names[n] = ReadStr();

            var tagCount = ReadBoundedCount();
            var tags = new string[tagCount];
            for (var n = 0; n < tagCount; n++) tags[n] = ReadStr();

            var ticks = r.ReadInt64();
            DateTimeOffset? ts = ticks < 0 ? null : new DateTimeOffset(ticks, TimeSpan.Zero);

            docs.Add(new SearchDocument
            {
                Id = id,
                Kind = kind,
                Title = title,
                Open = open,
                Keys = keys,
                Body = body,
                Shown = shown,
                Parent = parent.Length == 0 ? null : parent,
                TitleIsName = titleIsName,
                Names = names,
                Tags = tags,
                TimestampUtc = ts,
            });

            tf[d] = new Dictionary<string, int>[3];
            length[d] = new int[3];
            for (var f = 0; f < 3; f++)
            {
                length[d][f] = r.ReadInt32();
                var terms = ReadBoundedCount();
                var counts = new Dictionary<string, int>(terms, StringComparer.Ordinal);
                for (var t = 0; t < terms; t++)
                {
                    counts[ReadStr()] = r.ReadInt32();
                }

                tf[d][f] = counts;
            }
        }

        var wordCount = ReadBoundedCount();
        var words = new Dictionary<string, string>(wordCount, StringComparer.Ordinal);
        for (var i = 0; i < wordCount; i++)
        {
            words[ReadStr()] = ReadStr();
        }

        var wcCount = ReadBoundedCount();
        var wordCounts = new Dictionary<string, int>(wcCount, StringComparer.Ordinal);
        for (var i = 0; i < wcCount; i++)
        {
            wordCounts[ReadStr()] = r.ReadInt32();
        }

        return new BaselineSearchIndex(docs, tf, length, words, wordCounts, options);
    }
}
