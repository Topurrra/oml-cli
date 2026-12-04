using System.Text;
using OmlDoc.Model;
using OmlDoc.Package;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Ppt;

/// Legacy PowerPoint 97-2003 binary (.ppt / .pps / .pot): OLE2 container,
/// record stream. Slides resolve through the persist directory (default path);
/// text comes from TextHeaderAtom + TextCharsAtom/TextBytesAtom with
/// StyleTextPropAtom runs and TxMasterStyleAtom defaults applied.
internal static class PptParser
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
                throw ConvertException.Malformed($"not an OLE2 compound file: {Binary.CfbFatError(bytes) ?? e.Message}");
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

    private sealed class Extractor
    {
        private readonly List<(List<Block> Blocks, uint? Id, bool IsNotes)> _segments = [];
        private List<Block> _current = [];
        private bool _currentIsNotes;
        private readonly List<ListEntry> _listRun = [];
        private PendingShape? _pending;
        private List<(uint MasterId, Dictionary<ushort, List<MasterLevel>> Styles)> _masters = [];
        private int _activeMaster;
        private ulong _shapeCounter;
        private ulong _records;

        public bool Encrypted;
        public bool Recovering;

        public bool ParseSlides(byte[] data, byte[] currentUser)
        {
            if (LocateDocument(data, currentUser) is not { } layout) return false;
            _masters = CollectMasters(layout, data);
            WalkSlideList(data, layout.SlideListOff, layout.SlideListLen, layout.Persist, isNotes: false, containerType: 0x03EE);
            if (layout.HasNotesList)
                WalkSlideList(data, layout.NotesListOff, layout.NotesListLen, layout.Persist, isNotes: true, containerType: 0x03F0);
            return true;
        }

        private static DocLayout? LocateDocument(byte[] data, byte[] currentUser)
        {
            if (Binary.GetU32(currentUser, 16) is not { } firstEdit) return null;
            var persist = new Dictionary<uint, int>();
            uint? docPersist = null;
            int editOff = unchecked((int)firstEdit);
            if (firstEdit > int.MaxValue) return null;

            for (int step = 0; step < 100; step++)
            {
                if (editOff == 0) break;
                if (!TryReadRecordAt(data, editOff, data.Length, out var editRec) || editRec.RecType != 0x0FF5)
                    return null;
                if (docPersist is null && editRec.Length >= 20)
                {
                    docPersist = BitConverter.ToUInt32(data, editRec.Offset + 16);
                }
                if (editRec.Length < 16) return null;
                uint dirOffU = BitConverter.ToUInt32(data, editRec.Offset + 12);
                if (dirOffU <= int.MaxValue &&
                    TryReadRecordAt(data, (int)dirOffU, data.Length, out var dirRec) &&
                    dirRec.RecType == 0x1772)
                {
                    int pos = dirRec.Offset;
                    int dirEnd = dirRec.Offset + dirRec.Length;
                    while (pos + 4 <= dirEnd)
                    {
                        uint head = BitConverter.ToUInt32(data, pos);
                        uint id = head & 0xF_FFFFu;
                        uint count = head >> 20;
                        pos += 4;
                        for (uint k = 0; k < count; k++)
                        {
                            if (pos + 4 > dirEnd) return null;
                            uint offVal = BitConverter.ToUInt32(data, pos);
                            pos += 4;
                            if (offVal <= int.MaxValue)
                                persist.TryAdd(id + k, (int)offVal);
                        }
                    }
                }
                if (editRec.Length < 12) return null;
                uint prevU = BitConverter.ToUInt32(data, editRec.Offset + 8);
                if (prevU > int.MaxValue) return null;
                int prev = (int)prevU;
                if (prev == editOff) break;
                editOff = prev;
            }

            if (docPersist is not { } dpId || !persist.TryGetValue(dpId, out int docOff)) return null;
            if (!TryReadRecordAt(data, docOff, data.Length, out var docRec) || docRec.RecType != 0x03E8)
                return null;

            int slideOff = 0, slideLen = 0;
            bool hasSlide = false;
            int notesOff = 0, notesLen = 0;
            bool hasNotes = false;
            int masterOff = 0, masterLen = 0;
            bool hasMaster = false;

            int p = docRec.Offset;
            int end = docRec.Offset + docRec.Length;
            while (TryReadRecordAt(data, p, end, out var child))
            {
                p = child.Offset + child.Length;
                if (child.RecType == 0x0FF0)
                {
                    int inst = child.VerInst >> 4;
                    if (inst == 0 && !hasSlide)
                    {
                        hasSlide = true;
                        slideOff = child.Offset;
                        slideLen = child.Length;
                    }
                    else if (inst == 2 && !hasNotes)
                    {
                        hasNotes = true;
                        notesOff = child.Offset;
                        notesLen = child.Length;
                    }
                    else if (inst == 1 && !hasMaster)
                    {
                        hasMaster = true;
                        masterOff = child.Offset;
                        masterLen = child.Length;
                    }
                }
            }
            if (!hasSlide) return null;
            return new DocLayout(persist, slideOff, slideLen, notesOff, notesLen, hasNotes, masterOff, masterLen, hasMaster);
        }

        private static Dictionary<ushort, List<MasterLevel>> ParseMasterStyles(byte[] data, int off, int len)
        {
            var styles = new Dictionary<ushort, List<MasterLevel>>();
            int p = off;
            int end = off + len;
            while (TryReadRecordAt(data, p, end, out var child))
            {
                p = child.Offset + child.Length;
                if (child.RecType == 0x0FA3)
                {
                    ushort instance = (ushort)(child.VerInst >> 4);
                    if (!styles.ContainsKey(instance))
                        styles[instance] = StyleText.ParseMasterStyle(data, child.Offset, child.Length, instance);
                }
            }
            return styles;
        }

        private static List<(uint MasterId, Dictionary<ushort, List<MasterLevel>> Styles)> CollectMasters(
            DocLayout layout, byte[] data)
        {
            var output = new List<(uint, Dictionary<ushort, List<MasterLevel>>)>();
            if (layout.HasMasterList)
            {
                int p = layout.MasterListOff;
                int end = layout.MasterListOff + layout.MasterListLen;
                while (TryReadRecordAt(data, p, end, out var child))
                {
                    p = child.Offset + child.Length;
                    if (child.RecType != 0x03F3 || child.Length < 16) continue;
                    uint persistRef = BitConverter.ToUInt32(data, child.Offset);
                    uint masterId = BitConverter.ToUInt32(data, child.Offset + 12);
                    if (layout.Persist.TryGetValue(persistRef, out int mOff) &&
                        TryReadRecordAt(data, mOff, data.Length, out var masterRec) &&
                        masterRec.RecType == 0x03F8)
                    {
                        output.Add((masterId, ParseMasterStyles(data, masterRec.Offset, masterRec.Length)));
                    }
                }
            }

            if (output.Count == 0)
            {
                var offs = layout.Persist.Values.ToArray();
                Array.Sort(offs);
                foreach (int off in offs)
                {
                    if (TryReadRecordAt(data, off, data.Length, out var masterRec) &&
                        masterRec.RecType == 0x03F8)
                    {
                        output.Add((0u, ParseMasterStyles(data, masterRec.Offset, masterRec.Length)));
                    }
                }
            }
            return output;
        }

        private void WalkSlideList(
            byte[] data, int listOff, int listLen, Dictionary<uint, int> persist, bool isNotes, ushort containerType)
        {
            (uint PersistRef, uint SlideId)? pending = null;
            int p = listOff;
            int end = listOff + listLen;
            while (TryReadRecordAt(data, p, end, out var rec))
            {
                p = rec.Offset + rec.Length;
                if (rec.RecType == 0x03F3)
                {
                    uint? id = FinishSlide(pending, persist, data, containerType, isNotes);
                    pending = null;
                    EndSegment(id);
                    _currentIsNotes = isNotes;
                    if (rec.Length >= 4)
                    {
                        uint pRef = BitConverter.ToUInt32(data, rec.Offset);
                        uint sId = rec.Length >= 16 ? BitConverter.ToUInt32(data, rec.Offset + 12) : 0u;
                        pending = (pRef, sId);
                    }
                    if (!isNotes) SelectMaster(pending?.PersistRef, persist, data);
                }
                else
                {
                    ProcessRecord(data, rec);
                }
            }
            uint? lastId = FinishSlide(pending, persist, data, containerType, isNotes);
            EndSegment(lastId);
        }

        private uint? FinishSlide(
            (uint PersistRef, uint SlideId)? pending,
            Dictionary<uint, int> persist,
            byte[] data,
            ushort containerType,
            bool isNotes)
        {
            if (pending is not { } pair) return null;
            uint? id = isNotes ? null : (pair.SlideId != 0 ? pair.SlideId : null);
            if (persist.TryGetValue(pair.PersistRef, out int off) &&
                TryReadRecordAt(data, off, data.Length, out var rec) &&
                rec.RecType == containerType)
            {
                if (isNotes)
                {
                    int p = rec.Offset;
                    int end = rec.Offset + rec.Length;
                    while (TryReadRecordAt(data, p, end, out var child))
                    {
                        p = child.Offset + child.Length;
                        if (child.RecType == 0x03F1)
                        {
                            if (child.Length >= 4)
                            {
                                uint v = BitConverter.ToUInt32(data, child.Offset);
                                if (v != 0) id = v;
                            }
                            break;
                        }
                    }
                }
                Walk(data, rec.Offset, rec.Length);
            }
            return id;
        }

        private void SelectMaster(uint? slidePersistRef, Dictionary<uint, int> persist, byte[] data)
        {
            _activeMaster = 0;
            if (slidePersistRef is not { } id ||
                !persist.TryGetValue(id, out int off) ||
                !TryReadRecordAt(data, off, data.Length, out var slideRec) ||
                slideRec.RecType != 0x03EE)
            {
                return;
            }
            int p = slideRec.Offset;
            int end = slideRec.Offset + slideRec.Length;
            while (TryReadRecordAt(data, p, end, out var child))
            {
                p = child.Offset + child.Length;
                if (child.RecType == 0x03EF)
                {
                    if (child.Length >= 16)
                    {
                        uint mid = BitConverter.ToUInt32(data, child.Offset + 12);
                        for (int i = 0; i < _masters.Count; i++)
                        {
                            if (_masters[i].MasterId == mid)
                            {
                                _activeMaster = i;
                                return;
                            }
                        }
                    }
                    return;
                }
            }
        }

        public void Walk(byte[] data, int rootOff, int rootLen)
        {
            var stack = new List<(int Pos, int End)>(16) { (rootOff, rootOff + rootLen) };
            while (stack.Count > 0)
            {
                var (pos, end) = stack[^1];
                if (!TryReadRecordAt(data, pos, end, out var rec))
                {
                    stack.RemoveAt(stack.Count - 1);
                    continue;
                }
                stack[^1] = (rec.Offset + rec.Length, end);
                ChargeRecord();

                if ((rec.VerInst & 0xF) != 0xF)
                {
                    Atom(data, rec);
                    continue;
                }

                if (rec.RecType == 0x2F14)
                {
                    Encrypted = true;
                }
                else if (rec.RecType == 0x03F0 && Recovering)
                {
                    bool master = false;
                    int p = rec.Offset;
                    int recEnd = rec.Offset + rec.Length;
                    while (TryReadRecordAt(data, p, recEnd, out var child))
                    {
                        p = child.Offset + child.Length;
                        if (child.RecType == 0x03F1)
                        {
                            if (child.Length >= 4 && (BitConverter.ToUInt32(data, child.Offset) & 0x8000_0000u) != 0)
                                master = true;
                            break;
                        }
                    }
                    if (!master)
                    {
                        EndSegment(null);
                        _currentIsNotes = true;
                        Walk(data, rec.Offset, rec.Length);
                        EndSegment(null);
                        _currentIsNotes = false;
                    }
                }
                else if (rec.RecType is 0x03F0 or 0x03F8 or 0x0FC9)
                {
                    // Notes, master, and handout containers are walked via their own lists.
                }
                else if (rec.RecType == 0x0FF0 && (rec.VerInst >> 4) != 0)
                {
                    // Only instance 0 of SlideListWithText holds slide text here.
                }
                else
                {
                    if (stack.Count >= Limits.MaxRecordDepth)
                    {
                        throw ConvertException.ResourceLimit(
                            "max_record_depth", $"record nesting exceeds {Limits.MaxRecordDepth}");
                    }
                    stack.Add((rec.Offset, rec.Offset + rec.Length));
                }
            }
        }

        private void ProcessRecord(byte[] data, RecordSlice rec)
        {
            ChargeRecord();
            if ((rec.VerInst & 0xF) == 0xF)
            {
                if (rec.RecType == 0x2F14)
                {
                    Encrypted = true;
                }
                else if (rec.RecType is 0x03F0 or 0x03F8 or 0x0FC9)
                {
                }
                else if (rec.RecType == 0x0FF0 && (rec.VerInst >> 4) != 0)
                {
                }
                else
                {
                    Walk(data, rec.Offset, rec.Length);
                }
            }
            else
            {
                Atom(data, rec);
            }
        }

        private void ChargeRecord()
        {
            _records++;
            if (_records > Limits.MaxRecords)
            {
                throw ConvertException.ResourceLimit(
                    "max_records", $"record stream exceeds {Limits.MaxRecords} records");
            }
        }

        private void Atom(byte[] data, RecordSlice rec)
        {
            switch (rec.RecType)
            {
                case 0x0F9F: // TextHeaderAtom
                    FlushShape();
                    _pending = new PendingShape
                    {
                        TxType = rec.Length > 0 ? data[rec.Offset] : (byte)1,
                    };
                    break;
                case 0x0FA0: // TextCharsAtom (UTF-16LE)
                {
                    int evenLen = rec.Length & ~1;
                    if (evenLen > 0)
                        PushText(Utf16Le.GetString(data.AsSpan(rec.Offset, evenLen)));
                    break;
                }
                case 0x0FA8: // TextBytesAtom (low byte of UTF-16 code unit / Latin-1)
                    if (rec.Length > 0)
                        PushText(Encoding.Latin1.GetString(data.AsSpan(rec.Offset, rec.Length)));
                    break;
                case 0x0FA1: // StyleTextPropAtom
                    if (_pending is not null)
                        _pending.Styles = StyleText.ParseStyleText(data, rec.Offset, rec.Length, _pending.Text.Length);
                    break;
                case 0x0FD3: // ExHyperlinkAtom
                    Log.Debug("ppt hyperlink records present; targets are not resolved");
                    break;
            }
        }

        private void PushText(string text)
        {
            _pending ??= new PendingShape { TxType = 1 };
            _pending.Text.Append(text);
        }

        private void FlushShape()
        {
            var shape = _pending;
            _pending = null;
            if (shape is null || shape.Text.Length == 0) return;

            _shapeCounter++;
            ulong shapeId = _shapeCounter;
            bool isTitle = shape.TxType is 0 or 6;
            var styles = shape.Styles ?? new StyleRuns();

            List<MasterLevel>? masterLevels = null;
            if ((uint)_activeMaster < (uint)_masters.Count)
                _masters[_activeMaster].Styles.TryGetValue(shape.TxType, out masterLevels);

            MasterLevel LevelDefault(ushort depth) =>
                masterLevels is not null && depth < masterLevels.Count
                    ? masterLevels[depth]
                    : default;

            int charIdx = 0;
            CharProps? charRun = charIdx < styles.Chars.Count ? styles.Chars[charIdx++] : null;
            int charLeft = charRun?.Count ?? int.MaxValue;

            int paraIdx = 0;
            ParaProps? paraRun = paraIdx < styles.Paragraphs.Count ? styles.Paragraphs[paraIdx++] : null;
            int paraLeft = paraRun?.Count ?? int.MaxValue;

            var paragraphs = new List<(List<Inline> Inlines, ushort Depth, bool? Bullet)>();
            var inlines = new List<Inline>();
            var runText = new StringBuilder();
            var runStyle = Style.Plain;

            string shapeStr = shape.Text.ToString();
            foreach (var rune in shapeStr.EnumerateRunes())
            {
                ushort pDepth = paraRun?.Depth ?? 0;
                bool? pBullet = paraRun?.Bullet;
                var d = LevelDefault(pDepth);
                var style = new Style(
                    Bold: (charRun?.Bold ?? d.Bold) ?? false,
                    Italic: (charRun?.Italic ?? d.Italic) ?? false,
                    Strike: false,
                    Code: false);

                int scalar = rune.Value;
                if (scalar == '\r')
                {
                    if (runText.Length > 0)
                    {
                        string cleaned = Text.CleanText(runText.ToString());
                        runText.Clear();
                        if (cleaned.Length > 0) inlines.Add(new Inline.Text(cleaned, runStyle));
                    }
                    paragraphs.Add((inlines, pDepth, pBullet));
                    inlines = [];
                }
                else if (scalar == 0x0B)
                {
                    if (runText.Length > 0)
                    {
                        string cleaned = Text.CleanText(runText.ToString());
                        runText.Clear();
                        if (cleaned.Length > 0) inlines.Add(new Inline.Text(cleaned, runStyle));
                    }
                    inlines.Add(new Inline.LineBreak());
                }
                else
                {
                    if (style != runStyle && runText.Length > 0)
                    {
                        string cleaned = Text.CleanText(runText.ToString());
                        runText.Clear();
                        if (cleaned.Length > 0) inlines.Add(new Inline.Text(cleaned, runStyle));
                    }
                    runStyle = style;
                    runText.Append(rune.ToString());
                }

                int width = rune.Utf16SequenceLength;
                charLeft = Math.Max(0, charLeft - width);
                if (charLeft == 0)
                {
                    charRun = charIdx < styles.Chars.Count ? styles.Chars[charIdx++] : null;
                    charLeft = charRun?.Count ?? int.MaxValue;
                }
                paraLeft = Math.Max(0, paraLeft - width);
                if (paraLeft == 0)
                {
                    paraRun = paraIdx < styles.Paragraphs.Count ? styles.Paragraphs[paraIdx++] : null;
                    paraLeft = paraRun?.Count ?? int.MaxValue;
                }
            }

            if (runText.Length > 0)
            {
                string cleaned = Text.CleanText(runText.ToString());
                if (cleaned.Length > 0) inlines.Add(new Inline.Text(cleaned, runStyle));
            }
            if (inlines.Count > 0)
            {
                paragraphs.Add((inlines, paraRun?.Depth ?? 0, paraRun?.Bullet));
            }

            foreach (var (pInlines, depth, bulletOpt) in paragraphs)
            {
                if (Inline.AreEmpty(pInlines))
                {
                    ListAssembler.FlushList(_current, _listRun);
                    continue;
                }
                if (isTitle)
                {
                    ListAssembler.FlushList(_current, _listRun);
                    var d = LevelDefault(depth);
                    var baseStyle = new StyleDelta(Bold: d.Bold, Italic: d.Italic).Resolve();
                    Delta.RebaseEmphasis(pInlines, baseStyle);
                    string anchor = Inline.ToPlainText(pInlines);
                    _current.Add(new Block.Heading(2, anchor, pInlines));
                    continue;
                }
                bool isBullet = (bulletOpt ?? LevelDefault(depth).Bullet) ?? false;
                if (isBullet)
                {
                    _listRun.Add(new ListEntry
                    {
                        Level = depth,
                        Key = new ListKey(shapeId, MarkerKind.Bullet),
                        Number = 0,
                        Label = null,
                        Blocks = [new Block.Paragraph(pInlines)],
                    });
                }
                else
                {
                    ListAssembler.FlushList(_current, _listRun);
                    _current.Add(new Block.Paragraph(pInlines));
                }
            }
        }

        public void EndSegment(uint? id)
        {
            FlushShape();
            ListAssembler.FlushList(_current, _listRun);
            if (_current.Count > 0)
            {
                _segments.Add((_current, id, _currentIsNotes));
                _current = [];
            }
        }

        public List<Block> IntoBlocks()
        {
            EndSegment(null);
            var slides = new List<(uint? Id, List<Block> Blocks)>();
            var notes = new List<(uint? Id, List<Block> Blocks)>();
            foreach (var (blocks, id, isNotes) in _segments)
            {
                if (isNotes) notes.Add((id, blocks));
                else slides.Add((id, blocks));
            }

            var used = new bool[notes.Count];
            var output = new List<Block>();
            foreach (var (sid, blocks) in slides)
            {
                output.AddRange(blocks);
                if (sid is not { } s) continue;
                for (int i = 0; i < notes.Count; i++)
                {
                    if (!used[i] && notes[i].Id == s)
                    {
                        used[i] = true;
                        output.Add(new Block.BlockQuote(notes[i].Blocks));
                    }
                }
            }
            for (int i = 0; i < notes.Count; i++)
            {
                if (!used[i] && notes[i].Blocks.Count > 0)
                    output.Add(new Block.BlockQuote(notes[i].Blocks));
            }
            return output;
        }
    }
}
