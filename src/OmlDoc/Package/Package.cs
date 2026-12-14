using System.Buffers;
using System.IO.Compression;
using OmlDoc.Package.Xml;

namespace OmlDoc.Package;

/// A ZIP-backed document package with fixed decompression budgets and a
/// per-part cache. Non-fatal read failures degrade through the optional_*
/// helpers; resource-limit errors always propagate.
public sealed class Package : IDisposable
{
    private readonly ZipArchive _zip;
    private readonly Dictionary<string, ZipArchiveEntry> _entries;
    private readonly Dictionary<string, byte[]> _cache = [];

    internal ulong TotalRead;

    private Package(ZipArchive zip)
    {
        _zip = zip;
        _entries = new Dictionary<string, ZipArchiveEntry>(StringComparer.Ordinal);
        foreach (var entry in zip.Entries)
            _entries.TryAdd(entry.FullName, entry);
    }

    public static Package Open(byte[] bytes)
    {
        if (!HasEndOfCentralDirectory(bytes))
            throw ConvertException.Malformed("not a readable zip archive: invalid Zip archive: Could not find EOCD");
        ZipArchive zip;
        int count;
        try
        {
            zip = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
            count = zip.Entries.Count;
        }
        catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException)
        {
            throw ConvertException.Malformed($"not a readable zip archive: {e.Message}");
        }
        if (count > Limits.MaxEntryCount)
        {
            zip.Dispose();
            throw ConvertException.ResourceLimit("max_entry_count", $"archive contains {count} entries");
        }
        return new Package(zip);
    }

    /// The EOCD signature must sit within the last 22 + 65535 bytes: the
    /// fixed record plus its maximum-length comment.
    private static bool HasEndOfCentralDirectory(byte[] bytes)
    {
        int lowest = Math.Max(0, bytes.Length - 22 - 65535);
        for (int i = bytes.Length - 22; i >= lowest; i--)
        {
            if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x05 && bytes[i + 3] == 0x06)
                return true;
        }
        return false;
    }

    /// Read a part, charging the decompression budget once per distinct name.
    public byte[]? Part(string name)
    {
        name = name.TrimStart('/');
        if (_cache.TryGetValue(name, out var cached)) return cached;
        if (!_entries.TryGetValue(name, out var entry)) return null;

        ulong declared = (ulong)entry.Length;
        if (declared > Limits.MaxEntryBytes)
            throw ConvertException.ResourceLimit("max_entry_bytes", $"{name} declares {declared} decompressed bytes");

        ulong remainingTotal = Limits.MaxTotalBytes > TotalRead ? Limits.MaxTotalBytes - TotalRead : 0;
        ulong cap = Math.Min(Limits.MaxEntryBytes, remainingTotal);

        Stream stream;
        try
        {
            stream = entry.Open();
        }
        catch (Exception e) when (e is InvalidDataException or IOException or NotSupportedException)
        {
            throw ConvertException.MalformedPart(name, $"unreadable archive entry: {e.Message}");
        }

        byte[] bytes;
        ulong read;
        try
        {
            (bytes, read) = ReadCapped(stream, cap + 1, declared);
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            throw ConvertException.MalformedPart(name, $"corrupt archive entry: {e.Message}");
        }
        finally
        {
            stream.Dispose();
        }

        if (read > cap)
        {
            throw remainingTotal < Limits.MaxEntryBytes
                ? ConvertException.ResourceLimit(
                    "max_total_bytes", $"{name} exceeds the archive's remaining decompression budget")
                : ConvertException.ResourceLimit("max_entry_bytes", $"{name} exceeds the decompression cap");
        }

        TotalRead += read;
        _cache[name] = bytes;
        return bytes;
    }

    internal void ReleasePart(string name) => _cache.Remove(name.TrimStart('/'));

    /// Every entry name present in the archive (deduplicated, archive order; callers sort).
    public IReadOnlyCollection<string> EntryNames => _entries.Keys;

    private static (byte[] Bytes, ulong Read) ReadCapped(Stream stream, ulong capPlusOne, ulong declared)
    {
        int initCap = (int)Math.Min(declared, Math.Min(capPlusOne, 16UL * 1024 * 1024));
        var output = new MemoryStream(initCap);
        int bufSize = (int)Math.Clamp(declared > 0 ? declared : 4096, 4096, 65536);
        byte[] buffer = ArrayPool<byte>.Shared.Rent(bufSize);
        ulong read = 0;
        try
        {
            while (read < capPlusOne)
            {
                int want = (int)Math.Min((ulong)bufSize, capPlusOne - read);
                int n = stream.Read(buffer, 0, want);
                if (n == 0) break;
                output.Write(buffer, 0, n);
                read += (ulong)n;
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        byte[] result = output.TryGetBuffer(out var seg) && seg.Offset == 0 && seg.Count == seg.Array!.Length
            ? seg.Array
            : output.ToArray();
        return (result, read);
    }

    public bool HasPart(string name) => _entries.ContainsKey(name.TrimStart('/'));

    public byte[] RequiredPart(string name) => Part(name) ?? throw ConvertException.MissingPart(name);

    public byte[]? OptionalPart(string name)
    {
        try
        {
            return Part(name);
        }
        catch (ConvertException e) when (!e.IsFatal)
        {
            Log.Warn($"skipping unreadable part {name}: {e.Message}");
            return null;
        }
    }

    public XmlElement? OptionalXmlPart(string name)
    {
        var bytes = OptionalPart(name);
        if (bytes is null) return null;
        try
        {
            return XmlParser.ParseXml(bytes);
        }
        catch (ConvertException e) when (!e.IsFatal)
        {
            Log.Warn($"skipping corrupt part {name}: {e.Message}");
            return null;
        }
    }

    public XmlElement RequiredXmlPart(string name) => XmlParser.ParseXml(RequiredPart(name));

    /// Open an OOXML document; a file that is no zip but an OLE container (encrypted or legacy binary Office) is
    /// named as such instead of as a corrupt archive.
    internal static Package OpenDocument(byte[] bytes)
    {
        try
        {
            return Open(bytes);
        }
        catch (ConvertException e)
        {
            throw ProbeOle(bytes) ?? e;
        }
    }

    /// Distinguish an OLE compound document (legacy binary Office) from a
    /// corrupt ZIP, and detect encrypted OOXML-in-OLE wrappers.
    public static ConvertException? ProbeOle(byte[] bytes)
    {
        ReadOnlySpan<byte> magic = [0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1];
        if (!bytes.AsSpan().StartsWith(magic)) return null;
        try
        {
            using var cfb = OpenMcdf.RootStorage.Open(new MemoryStream(bytes, writable: false));
            if (cfb.TryGetEntryInfo("EncryptionInfo", out _) ||
                cfb.TryGetEntryInfo("EncryptedPackage", out _))
                return ConvertException.Encrypted();
        }
        catch (Exception) { } // not a readable CFB: diagnose as a legacy format
        return ConvertException.Malformed(
            "OLE compound document where an OOXML package was expected (legacy binary format?)");
    }

    public void Dispose() => _zip.Dispose();
}
