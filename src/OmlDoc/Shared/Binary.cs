using OmlDoc.Package;

namespace OmlDoc.Shared;

/// Shared primitives for the legacy OLE2 binary formats (DOC, PPT):
/// checked little-endian integer readers and bounded compound-file stream
/// reading.
public static class Binary
{
    /// Little-endian u16 at off; null when out of bounds.
    public static ushort? GetU16(byte[] b, int off) =>
        off >= 0 && off <= b.Length - 2 ? BitConverter.ToUInt16(b, off) : null;

    /// Little-endian u32 at off; null when out of bounds.
    public static uint? GetU32(byte[] b, int off) =>
        off >= 0 && off <= b.Length - 4 ? BitConverter.ToUInt32(b, off) : null;

    /// The UTF-16LE code units of bytes; a trailing odd byte is dropped.
    public static IEnumerable<ushort> Utf16leUnits(byte[] bytes)
    {
        for (int i = 0; i + 2 <= bytes.Length; i += 2)
            yield return BitConverter.ToUInt16(bytes, i);
    }

    /// The diagnostic the Rust `cfb` crate gives when a container's FAT does
    /// not fit the file, so malformed-container errors read the same here.
    /// Null when the header is not one cfb would accept or the FAT is
    /// consistent, in which case the reader's own message is used.
    public static string? CfbFatError(byte[] b)
    {
        const uint maxRegular = 0xFFFFFFFA;
        const uint difatSector = 0xFFFFFFFC;
        const uint fatSector = 0xFFFFFFFD;
        const uint endOfChain = 0xFFFFFFFE;
        const uint freeSector = 0xFFFFFFFF;

        if (b.Length < 512) return null;
        if (!b.AsSpan(0, 8).SequenceEqual(new byte[] { 0xD0, 0xCF, 0x11, 0xE0, 0xA1, 0xB1, 0x1A, 0xE1 })) return null;
        if (GetU16(b, 28) != 0xFFFE) return null;
        ushort version = GetU16(b, 26) ?? 0;
        ushort sectorShift = GetU16(b, 30) ?? 0;
        int sectorLen;
        if (version == 3 && sectorShift == 9) sectorLen = 512;
        else if (version == 4 && sectorShift == 12) sectorLen = 4096;
        else return null;
        if (GetU16(b, 32) != 6 || GetU32(b, 56) != 4096) return null;
        if (b.Length < sectorLen) return null;
        long numSectors = (b.Length + sectorLen - 1) / sectorLen - 1;

        var difat = new List<uint>();
        for (int i = 0; i < 109; i++)
        {
            uint entry = GetU32(b, 76 + i * 4) ?? freeSector;
            if (entry == freeSector) break;
            if (entry > maxRegular) return $"Initial DIFAT array refers to invalid sector index 0x{entry:X8}";
            difat.Add(entry);
        }
        uint current = GetU32(b, 68) ?? endOfChain;
        if (current == freeSector) current = endOfChain;
        var seen = new HashSet<uint>();
        while (current != endOfChain && current != freeSector)
        {
            if (current > maxRegular) return $"DIFAT chain includes invalid sector index {current}";
            if (current >= numSectors)
                return $"DIFAT chain includes sector index {current}, but sector count is only {numSectors}";
            if (!seen.Add(current)) return $"DIFAT chain includes duplicate sector index {current}";
            long off = 512 + (long)current * sectorLen;
            if (off + sectorLen > b.Length) return null;
            for (int i = 0; i < sectorLen / 4 - 1; i++)
            {
                uint next = GetU32(b, (int)off + i * 4) ?? freeSector;
                if (next != freeSector && next > maxRegular) return $"DIFAT refers to invalid sector index {next}";
                difat.Add(next);
            }
            current = GetU32(b, (int)off + sectorLen - 4) ?? endOfChain;
        }
        uint numFatSectors = GetU32(b, 44) ?? 0;
        while (difat.Count > 109 && difat.Count > numFatSectors && difat[^1] == 0) difat.RemoveAt(difat.Count - 1);
        while (difat.Count > 0 && difat[^1] == freeSector) difat.RemoveAt(difat.Count - 1);

        var fat = new List<uint>();
        foreach (uint index in difat)
        {
            if (index >= numSectors) return $"DIFAT refers to sector {index}, but sector count is only {numSectors}";
            long off = 512 + (long)index * sectorLen;
            if (off + sectorLen > b.Length) return null;
            for (int i = 0; i < sectorLen / 4; i++) fat.Add(GetU32(b, (int)off + i * 4) ?? 0);
        }
        while (fat.Count > numSectors)
        {
            uint last = fat[^1];
            if (last == 0 || last == difatSector || last == fatSector || last == freeSector)
                fat.RemoveAt(fat.Count - 1);
            else break;
        }
        if (fat.Count > numSectors)
            return $"Malformed FAT (FAT has {fat.Count} entries, but file has only {numSectors} sectors)";
        return null;
    }

    /// Read a named stream from an OLE2 compound file. A missing stream is
    /// MissingPart; the read is hard-capped at MaxEntryBytes so a corrupt
    /// sector chain cannot expand without bound.
    public static byte[] ReadOleStream(OpenMcdf.Storage ole, string name)
    {
        Stream stream;
        try
        {
            stream = ole.OpenStream(name);
        }
        catch (Exception)
        {
            // OpenMcdf throws several types for an absent or damaged directory entry; all mean the part is missing.
            throw ConvertException.MissingPart(name);
        }
        using (stream)
        {
            var output = new MemoryStream();
            var buffer = new byte[81920];
            ulong read = 0;
            ulong capPlusOne = Limits.MaxEntryBytes + 1;
            try
            {
                while (read < capPlusOne)
                {
                    int want = (int)Math.Min((ulong)buffer.Length, capPlusOne - read);
                    int n = stream.Read(buffer, 0, want);
                    if (n == 0) break;
                    output.Write(buffer, 0, n);
                    read += (ulong)n;
                }
            }
            catch (Exception e)
            {
                throw ConvertException.MalformedPart(name, $"unreadable stream: {e.Message}");
            }
            if (read > Limits.MaxEntryBytes)
                throw ConvertException.ResourceLimit("max_entry_bytes", $"{name} stream exceeds the read cap");
            return output.ToArray();
        }
    }
}
