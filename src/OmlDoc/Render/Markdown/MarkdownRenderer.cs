using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Render.Markdown;

/// Immutable render context threaded through every render function.
internal sealed class Ctx
{
    public Dictionary<string, int> Nums { get; }
    public AnchorMap Anchors { get; }

    public Ctx(Dictionary<string, int> nums, AnchorMap anchors)
    {
        Nums = nums;
        Anchors = anchors;
    }
}

/// GitHub-Flavored Markdown serializer for the document model.
/// Port of render/markdown/mod.rs.
public static class MarkdownRenderer
{
    /// Escape a source-derived composite marker label for literal use.
    internal static string EscapeMarkerLabel(string label, InlineContext ctx)
    {
        var cleaned = new StringBuilder(label.Length);
        foreach (char c in label) cleaned.Append(char.IsControl(c) ? ' ' : c);
        var opts = new EscapeOpts
        {
            AtLineStart = ctx == InlineContext.Block,
            TrailingActive = true,
        };
        return Escaper.EscapeText(cleaned.ToString(), ctx, opts);
    }

    public static string Render(Document doc)
    {
        var rc = new Ctx(NumberNotes(doc), Anchors.ResolveAnchors(doc));
        var parts = new List<string>();
        foreach (var b in doc.Blocks)
        {
            if (RenderBlock(b, rc) is { } s) parts.Add(s);
        }
        var renderedDefs = new HashSet<int>();
        var ordered = doc.Notes
            .Where(n => rc.Nums.ContainsKey(n.Id))
            .Select(n => (Note: n, Num: rc.Nums[n.Id]))
            .OrderBy(x => x.Num)
            .ToList();
        foreach (var (note, num) in ordered)
        {
            string body = RenderBlocks(note.Blocks, rc);
            if (body.Length == 0) continue;
            if (!renderedDefs.Add(num))
            {
                Log.Debug($"duplicate note id \"{note.Id}\" dropped from output");
                continue;
            }
            var lines = Str.Lines(body).ToList();
            string first = lines.Count > 0 ? lines[0] : "";
            var s = new StringBuilder($"[^{num}]: {first}");
            for (int i = 1; i < lines.Count; i++)
            {
                s.Append('\n');
                if (lines[i].Length != 0) s.Append("    ").Append(lines[i]);
            }
            parts.Add(s.ToString());
        }
        string output = string.Join("\n\n", parts);
        return output.Length == 0 ? output : output + "\n";
    }

    /// Number notes in first-reference order; unreferenced notes follow at the
    /// end. The first note wins a duplicated id.
    private static Dictionary<string, int> NumberNotes(Document doc)
    {
        var valid = new Dictionary<string, Note>();
        foreach (var note in doc.Notes)
        {
            if (!note.Blocks.All(BlockIsBlank) && !valid.ContainsKey(note.Id))
            {
                valid[note.Id] = note;
            }
        }
        var order = new List<string>();
        var seen = new HashSet<string>();
        CollectNoteRefs(doc.Blocks, valid, order, seen);
        foreach (var note in doc.Notes)
        {
            if (valid.ContainsKey(note.Id) && seen.Add(note.Id)) order.Add(note.Id);
        }
        var nums = new Dictionary<string, int>();
        for (int i = 0; i < order.Count; i++) nums[order[i]] = i + 1;
        return nums;
    }

    private static bool BlockIsBlank(Block block) =>
        block is Block.Paragraph p && Inline.AreEmpty(p.Inlines);

    private static void CollectNoteRefs(IReadOnlyList<Block> blocks, Dictionary<string, Note> valid, List<string> order, HashSet<string> seen)
    {
        void WalkInlines(IReadOnlyList<Inline> inlines)
        {
            foreach (var inline in inlines)
            {
                switch (inline)
                {
                    case Inline.NoteRef n:
                        if (valid.TryGetValue(n.Id, out var note) && seen.Add(n.Id))
                        {
                            order.Add(n.Id);
                            CollectNoteRefs(note.Blocks, valid, order, seen);
                        }
                        break;
                    case Inline.Link l:
                        WalkInlines(l.Content);
                        break;
                }
            }
        }
        foreach (var block in blocks)
        {
            switch (block)
            {
                case Block.Paragraph p: WalkInlines(p.Inlines); break;
                case Block.Heading h: WalkInlines(h.Content); break;
                case Block.ListBlock lb:
                    foreach (var item in lb.List.Items) CollectNoteRefs(item.Blocks, valid, order, seen);
                    break;
                case Block.TableBlock tb:
                    foreach (var row in tb.Table.Grid)
                    {
                        foreach (var slot in row)
                        {
                            if (slot is CellSlot.Origin o) CollectNoteRefs(o.Cell.Blocks, valid, order, seen);
                        }
                    }
                    break;
                case Block.BlockQuote bq:
                    CollectNoteRefs(bq.Blocks, valid, order, seen);
                    break;
            }
        }
    }

    private static string RenderBlocks(IReadOnlyList<Block> blocks, Ctx rc)
    {
        var parts = new List<string>();
        foreach (var b in blocks)
        {
            if (RenderBlock(b, rc) is { } s) parts.Add(s);
        }
        return string.Join("\n\n", parts);
    }

    private static string? RenderBlock(Block block, Ctx rc)
    {
        switch (block)
        {
            case Block.Heading h:
            {
                string text = InlineRenderer.RenderInlines(h.Content, InlineContext.Heading, rc).Trim();
                if (text.Length == 0) return null;
                int level = Math.Clamp((int)h.Level, 1, 6);
                return $"{new string('#', level)} {text}";
            }
            case Block.Paragraph p:
            {
                string text = InlineRenderer.RenderInlines(p.Inlines, InlineContext.Block, rc);
                string trimmed = TrimParagraph(text);
                return trimmed.Length == 0 ? null : trimmed;
            }
            case Block.ListBlock lb:
                return RenderList(lb.List, rc);
            case Block.TableBlock tb when tb.Table.Kind == TableKind.Layout && tb.Table.IsSingleCell():
            {
                var cell = ((CellSlot.Origin)tb.Table.Grid[0][0]).Cell;
                string inner = RenderBlocks(cell.Blocks, rc);
                return inner.Length == 0 ? null : inner;
            }
            case Block.TableBlock tb:
                return TableRenderer.RenderTable(tb.Table, rc);
            case Block.BlockQuote bq:
            {
                string inner = RenderBlocks(bq.Blocks, rc);
                if (inner.Length == 0) return null;
                return string.Join("\n", Str.Lines(inner).Select(l => l.Length == 0 ? ">" : $"> {l}"));
            }
            case Block.CodeBlock cb:
            {
                string fence = Escaper.BacktickFence(cb.Text, 3);
                string lang = cb.Lang ?? "";
                string body = cb.Text.TrimEnd('\n');
                return $"{fence}{lang}\n{body}\n{fence}";
            }
            case Block.Rule:
                return "---";
            case Block.Math m:
            {
                string tex = m.Tex.Trim();
                if (tex.Length == 0) return null;
                var source = new StringBuilder(tex.Length);
                int backslashes = 0;
                foreach (char c in tex)
                {
                    if (c == '$' && backslashes % 2 == 0) source.Append('\\');
                    source.Append(c);
                    backslashes = c == '\\' ? backslashes + 1 : 0;
                }
                return $"$$\n{source}\n$$";
            }
            default:
                return null;
        }
    }

    private static string? RenderList(List list, Ctx rc)
    {
        if (list.Items.Count == 0) return null;
        var renderedItems = new List<string>();
        bool loose = false;
        for (int i = 0; i < list.Items.Count; i++)
        {
            var item = list.Items[i];
            ulong n = list.Start > ulong.MaxValue - (ulong)i ? ulong.MaxValue : list.Start + (ulong)i;
            string marker = item.MarkerLabel is { } label
                ? $"- {EscapeMarkerLabel(label, InlineContext.Block)} "
                : list.Marker switch
                {
                    MarkerKind.Bullet => "- ",
                    MarkerKind.Decimal => $"{n}. ",
                    _ => $"- {list.Marker.Label(n)} ",
                };
            string body = RenderBlocks(item.Blocks, rc);
            if (item.Blocks.Count > 1) loose = true;
            string indent = new(' ', marker.EnumerateRunes().Count());
            var lines = Str.Lines(body).ToList();
            string first = lines.Count > 0 ? lines[0] : "";
            var s = new StringBuilder(marker).Append(first);
            for (int j = 1; j < lines.Count; j++)
            {
                s.Append('\n');
                if (lines[j].Length == 0) loose = true;
                else s.Append(indent).Append(lines[j]);
            }
            renderedItems.Add(s.ToString());
        }
        return string.Join(loose ? "\n\n" : "\n", renderedItems);
    }

    /// Trim paragraph lines, keeping hard-break backslashes intact.
    private static string TrimParagraph(string text)
    {
        var lines = Str.Lines(text).Select(l =>
        {
            string t = l.TrimStart();
            if (!EndsWithHardBreak(t)) t = t.TrimEnd();
            return t.TrimEnd('\\').Trim().Length == 0 ? "" : t;
        }).ToList();
        int start = lines.FindIndex(l => l.Length != 0);
        int end = lines.FindLastIndex(l => l.Length != 0);
        if (start < 0 || end < 0) return "";
        string output = string.Join("\n", lines.GetRange(start, end - start + 1));
        if (EndsWithHardBreak(output))
        {
            output = output[..^1];
            output = output[..output.TrimEnd().Length];
        }
        return output;
    }

    private static bool EndsWithHardBreak(string line)
    {
        int count = 0;
        for (int i = line.Length - 1; i >= 0 && line[i] == '\\'; i--) count++;
        return count % 2 == 1;
    }
}
