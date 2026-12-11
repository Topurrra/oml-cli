using System.Text;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Ppt;

/// Legacy PowerPoint 97-2003 binary (.ppt / .pps / .pot): OLE2 container,
/// record stream. Slides resolve through the persist directory (default path);
/// text comes from TextHeaderAtom + TextCharsAtom/TextBytesAtom with
/// StyleTextPropAtom runs and TxMasterStyleAtom defaults applied.
internal static partial class PptParser
{
    private static readonly UnicodeEncoding Utf16Le =
        new(bigEndian: false, byteOrderMark: false, throwOnInvalidBytes: false);

    private readonly record struct RecordSlice(ushort VerInst, ushort RecType, int Offset, int Length);

    public static Document Parse(byte[] bytes)
    {
        OpenMcdf.RootStorage ole;
        try
        {
            ole = OpenMcdf.RootStorage.Open(new MemoryStream(bytes, writable: false));
        }
        catch (Exception e)
        {
            throw ConvertException.Malformed($"not an OLE2 compound file: {Binary.CfbFatError(bytes) ?? e.Message}");
        }

        using (ole)
        {
            // Force lazy OpenMcdf directory traversal up front so FAT/directory corruption maps cleanly.
            try
            {
                foreach (var _ in ole.EnumerateEntries()) { }
            }
            catch (Exception e)
            {
                throw ConvertException.Malformed(
                    $"not an OLE2 compound file: {Binary.CfbFatError(bytes) ?? e.Message}");
            }

            byte[] data = Binary.ReadOleStream(ole, "PowerPoint Document");
            byte[] currentUser;
            try
            {
                currentUser = Binary.ReadOleStream(ole, "Current User");
            }
            catch (ConvertException e) when (e.Code == "missingPart")
            {
                currentUser = [];
            }

            if (Binary.GetU32(currentUser, 12) == 0xF3D1_C4DFu)
                throw ConvertException.Encrypted();

            var ex = new Extractor();
            if (!ex.ParseSlides(data, currentUser))
            {
                // Labelled recovery path: persist directory unusable; walk raw stream order.
                Log.Warn("ppt persist directory unusable; recovering text in raw stream order");
                ex = new Extractor { Recovering = true };
                ex.Walk(data, 0, data.Length);
                ex.EndSegment(null);
            }

            if (ex.Encrypted) throw ConvertException.Encrypted();

            var assets = CollectPictures(ole);
            return new Document { Blocks = ex.IntoBlocks(), Notes = [], Assets = assets };
        }
    }

    private static bool TryReadRecordAt(byte[] data, int off, int end, out RecordSlice rec)
    {
        if (off < 0 || off > end - 8 || end > data.Length)
        {
            rec = default;
            return false;
        }
        ushort verInst = BitConverter.ToUInt16(data, off);
        ushort recType = BitConverter.ToUInt16(data, off + 2);
        uint len = BitConverter.ToUInt32(data, off + 4);
        if (len > (uint)(end - off - 8))
        {
            rec = default;
            return false;
        }
        rec = new RecordSlice(verInst, recType, off + 8, (int)len);
        return true;
    }

    private static List<Asset> CollectPictures(OpenMcdf.RootStorage ole)
    {
        byte[] pictures;
        try
        {
            pictures = Binary.ReadOleStream(ole, "Pictures");
        }
        catch (ConvertException e) when (e.Code == "missingPart")
        {
            return [];
        }

        var sink = new AssetSink();
        int pos = 0;
        uint index = 0;
        while (TryReadRecordAt(pictures, pos, pictures.Length, out var rec))
        {
            pos = rec.Offset + rec.Length;
            index++;
            if (index > 100_000) break;

            int cap = (int)Limits.MaxEntryBytes;
            byte[] body = pictures[rec.Offset..(rec.Offset + rec.Length)];
            OfficeArt.Blip? blip = rec.RecType == 0xF007
                ? OfficeArt.FbseBlip(body, cap)
                : OfficeArt.DecodeBlip(rec.VerInst, rec.RecType, body, cap);

            if (blip is { } found)
            {
                sink.Add(found.MediaType, $"pictures/{index}.{found.Extension}", found.Bytes);
            }
            else
            {
                Log.Debug($"skipping unsupported Pictures record 0x{rec.RecType:X4}");
            }
        }
        return sink.Assets;
    }

    private sealed class PendingShape
    {
        public byte TxType;
        public readonly StringBuilder Text = new();
        public StyleRuns? Styles;
    }

    private readonly record struct DocLayout(
        Dictionary<uint, int> Persist,
        int SlideListOff, int SlideListLen,
        int NotesListOff, int NotesListLen, bool HasNotesList,
        int MasterListOff, int MasterListLen, bool HasMasterList);
}
