using System.Globalization;
using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Rtf;

internal sealed partial class RtfParser
{
    private void SetPictFormat((string Media, string Extension)? format)
    {
        if (_state.Capture == Capture.Pict && _dest.Pict is { } pict) pict.Format = format;
    }

    /// Finalize a closed \pict destination: retain the payload as an asset and
    /// emit its inline reference. Unsupported formats degrade with a log.
    private void FinishPict()
    {
        if (_dest.Pict is not { } pict) return;
        _dest.Pict = null;
        if (pict.Format is not { } format)
        {
            Log.Debug("skipping picture in an unsupported format");
            return;
        }
        var bytes = pict.Payload();
        if (bytes.Length == 0) return;
        string part = $"pict/{_assets.Assets.Count}.{format.Extension}";
        var id = _assets.Add(format.Media, part, bytes);
        _inlines.Add(new Inline.Image("", new ImageSource.Asset(id)));
    }

    /// Table controls act outside suppressed groups and note bodies.
    private bool TableActive() => !_state.Suppress && _state.Note is null;

    private void PendingCellProp(Action<CellProp> apply)
    {
        if (TableActive()) apply(_table.PendingProp(Math.Max(_state.Itap, 1)));
    }

    private void PushChar(char c)
    {
        if (!AcceptsText()) return;
        if (_decoder.SkipChar()) return;
        FlushPending();
        PushText(c.ToString());
    }

    private void FlushPending()
    {
        Encoding? encoding = _state.Font is { } f && _prelude.Fonts.TryGetValue(f, out var enc)
            ? enc
            : null;
        if (_decoder.TakePending(encoding) is { } text) PushText(text);
    }

    private void PushText(string text)
    {
        text = Text.CleanText(text);
        if (text.Length == 0) return;
        switch (_state.Capture)
        {
            case Capture.ListText:
                if (_dest.ListText is not null) _dest.ListText += text;
                break;
            case Capture.FieldInstr:
                if (_dest.Fields.Count > 0) _dest.Fields[^1].Instr += text;
                break;
            case Capture.Bookmark:
                _dest.Bookmark += text;
                break;
            // Picture payload bytes are collected raw in the token loop.
            case Capture.Pict:
                break;
            case Capture.Math:
                _dest.Math?.PushText(text);
                break;
            case Capture.HeaderFooter:
                _dest.HeaderFooterSb?.Append(text);
                break;
            case Capture.InfoTitle:
                _dest.TitleSb.Append(text);
                break;
            case Capture.InfoAuthor:
                _dest.AuthorSb.Append(text);
                break;
            case Capture.InfoSubject:
                _dest.SubjectSb.Append(text);
                break;
            case Capture.None:
                if (_state.Hidden && !_options.IncludeHidden && _options.EmitHiddenNotice)
                {
                    // Hidden text is left out like hidden sheets and slides; one count per hidden run.
                    if (!_state.Suppress && !_inHiddenRun) _hiddenRuns++;
                    _inHiddenRun = true;
                    break;
                }
                _inHiddenRun = false;
                if (!_state.Suppress) _inlines.Add(new Inline.Text(text, _state.TextStyle));
                break;
        }
    }

    /// Flush the finished top-level table, if any, into the block stream.
    private void FlushTopTable()
    {
        if (_table.TakeTable(1) is { } block)
        {
            FlushRuns();
            _blocks.Add(block);
        }
    }

    private void EndParagraph()
    {
        var inlines = _inlines;
        _inlines = [];
        string? listtext = _dest.ListText;
        _dest.ListText = null;
        bool mathDisplay = _dest.MathDisplay;
        _dest.MathDisplay = false;

        if (_state.InTable)
        {
            _table.PushCellParagraph(Math.Max(_state.Itap, 1), _state.Block, inlines);
            return;
        }
        FlushTopTable();

        // A styled container absorbs its blank paragraphs: they are the blank
        // lines of a code block.
        if (_state.Block is { } style)
        {
            ListAssembler.FlushList(_blocks, _listRun);
            _styled.Push(style, inlines, _blocks);
            return;
        }
        if (Inline.AreEmpty(inlines))
        {
            FlushRuns();
            return;
        }
        // Numbering identity comes from the list tables; the captured label
        // text only seeds legacy Word-95 numbering. Numbered headings advance
        // the sequence and keep their number visible.
        var entry = ResolveListEntry(listtext);
        if (_state.Outline is { } level)
        {
            FlushRuns();
            Delta.RebaseEmphasis(inlines, _state.StyleBase);
            if (entry is { } heading && heading.Key.Marker.Ordered())
            {
                string text = (heading.Label ?? heading.Key.Marker.Label(heading.Number)) + " ";
                inlines.Insert(0, new Inline.Text(text, Style.Plain));
            }
            _blocks.Add(new Block.Heading(level, null, inlines));
            return;
        }
        if (entry is { } item)
        {
            _listRun.Add(new ListEntry
            {
                Level = item.Level,
                Key = item.Key,
                Number = item.Number,
                Label = item.Label,
                Blocks = [new Block.Paragraph(inlines)],
            });
            return;
        }
        FlushRuns();
        if (mathDisplay && MathUtil.MathLines(inlines) is { } lines)
        {
            foreach (string line in lines) _blocks.Add(new Block.Math(line));
        }
        else
        {
            _blocks.Add(new Block.Paragraph(inlines));
        }
    }

    /// A captured \listtext as a literal marker label: trimmed, non-empty.
    private static string? TrimmedLabel(string? listtext)
    {
        if (listtext is null) return null;
        string trimmed = listtext.Trim();
        return trimmed.Length > 0 ? trimmed : null;
    }

    private (ListKey Key, int Level, ulong Number, string? Label)? ResolveListEntry(string? listtext)
    {
        if (_state.Ls is { } ls)
        {
            int level = _state.Ilvl;
            if (_prelude.Lists.TryGetValue(ls, out var list))
            {
                var def = list.Levels[Math.Min(level, RtfTables.ListLevels - 1)];
                if (def.Marker is not { } marker) return null;
                ulong number = 0;
                string? label = null;
                if (marker.Ordered()) (number, label) = _counters.NextLabeled(ls, level, list.Levels);
                return (new ListKey(unchecked((ulong)(long)ls), marker), level, number, label);
            }
            // No table definition behind the \ls: the captured \listtext is
            // the only surviving evidence of the real marker.
            return (new ListKey(unchecked((ulong)(long)ls), MarkerKind.Bullet), level, 0,
                TrimmedLabel(listtext));
        }
        if (_state.LegacyList is { } legacy)
        {
            ulong number = 0;
            if (legacy.Ordered())
            {
                // Legacy \pn numbering: the label text carries the number,
                // clamped so a crafted label cannot overflow the counter.
                ulong? parsed = null;
                if (listtext is { } t)
                {
                    int end = 0;
                    while (end < t.Length && t[end] is >= '0' and <= '9') end++;
                    if (end > 0
                        && ulong.TryParse(t[..end], NumberStyles.None, CultureInfo.InvariantCulture, out ulong n))
                    {
                        parsed = Math.Min(n, (ulong)uint.MaxValue);
                    }
                }
                if (parsed is { } seeded)
                {
                    _counters.Seed(int.MaxValue, _state.Ilvl, seeded);
                    number = seeded;
                }
                else
                {
                    number = _counters.Next(int.MaxValue, _state.Ilvl, 1);
                }
            }
            return (new ListKey(ulong.MaxValue, legacy), _state.Ilvl, number, null);
        }
        // A bare \listtext with no list state still marks a list paragraph
        // (some producers omit \ls); its text is the literal marker.
        if (listtext is { } bare && bare.Trim().Length > 0)
        {
            return (new ListKey(ulong.MaxValue - 1, MarkerKind.Bullet), _state.Ilvl, 0,
                TrimmedLabel(listtext));
        }
        return null;
    }

    private void EndCell(int depth)
    {
        var inlines = _inlines;
        _inlines = [];
        _dest.ListText = null;
        _table.EndCell(depth, _state.Block, inlines);
    }

    private void EndRow(int depth)
    {
        if (_table.HasPendingCell(depth) || !Inline.AreEmpty(_inlines)) EndCell(depth);
        _table.EndRow(depth);
    }

    /// Close every open block run before something else is emitted.
    private void FlushRuns()
    {
        _styled.Flush(_blocks);
        ListAssembler.FlushList(_blocks, _listRun);
    }

    private Document Finish()
    {
        for (int depth = _table.Depth(); depth >= 1; depth--)
        {
            if (_table.HasPartialRow(depth)) EndRow(depth);
        }
        // Collapse any dangling nested tables outward, then flush.
        _table.CollapseNested();
        FlushTopTable();
        FlushRuns();
        var meta = Metadata.FromFields(
            _dest.TitleSb.Length > 0 ? _dest.TitleSb.ToString() : null,
            _dest.AuthorSb.Length > 0 ? _dest.AuthorSb.ToString() : null,
            _dest.SubjectSb.Length > 0 ? _dest.SubjectSb.ToString() : null,
            null,
            null);
        var hf = _options.IncludeHeadersAndFooters && _dest.HeaderFooterSections.Count > 0
            ? HeadersFooters.Deduplicate(_dest.HeaderFooterSections, _options)
            : [];
        var doc = new Document
        {
            Metadata = meta,
            Blocks = _blocks,
            HeadersAndFooters = hf,
            Notes = _dest.Notes,
            Assets = _assets.Assets,
        };
        if (_hiddenRuns > 0) doc.Notices.Add($"{_hiddenRuns} hidden text run(s) omitted; pass --hidden to include.");
        return doc;
    }
}
