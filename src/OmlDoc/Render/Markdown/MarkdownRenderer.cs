using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Render.Markdown;

/// Immutable render context threaded through every render function.
internal sealed class Ctx
{
    public Dictionary<string, int> Nums { get; }
    public AnchorMap Anchors { get; }
    public ConvertOptions Options { get; }
    public IReadOnlyList<Asset> Assets { get; }

    private static readonly Asset[] NoAssets = [];

    public Ctx(
        Dictionary<string, int> nums, AnchorMap anchors, ConvertOptions? options = null,
        IReadOnlyList<Asset>? assets = null)
    {
        Nums = nums;
        Anchors = anchors;
        Options = options ?? ConvertOptions.Default;
        Assets = assets ?? NoAssets;
    }
}

/// GitHub-Flavored Markdown serializer for the document model.
/// Port of render/markdown/mod.rs.
public static class MarkdownRenderer
{
    private static readonly Dictionary<string, int> EmptyNotes = new();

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

    public static string Render(Document doc) => Render(doc, null);

    public static string Render(Document doc, ConvertOptions? options) => RenderCore(doc, options, null);

    /// Render and also report where each piece (front matter, top-level body block, headers/footers
    /// section, note, notice) sits in the returned Markdown. Joining the pieces' text with a blank line
    /// and adding a final newline reproduces the Markdown exactly. Sequential; same bytes as Render.
    public static RenderMap RenderMapped(Document doc, ConvertOptions? options)
    {
        var pieces = new List<RenderPiece>();
        string md = RenderCore(doc, options, pieces);
        return new RenderMap(md, pieces);
    }

    private static string RenderCore(Document doc, ConvertOptions? options, List<RenderPiece>? pieces)
    {
        var opts = options ?? ConvertOptions.Default;
        var rc = DocumentCtx(doc, opts);
        var outSb = new StringBuilder(EstimateCapacity(doc));
        bool any = false;

        if (opts.IncludeFrontMatter && doc.Metadata is { IsEmpty: false } meta)
        {
            AppendFrontMatter(outSb, meta);
            any = true;
            pieces?.Add(new RenderPiece("frontMatter", null, 0, outSb.Length));
        }

        if (doc.Blocks.Count > 0)
        {
            var bodySb = new StringBuilder(EstimateCapacity(doc));
            var spans = pieces is null ? null : new List<(int Index, int Start, int End)>();
            if (AppendBlocks(doc.Blocks, rc, bodySb, spans) && bodySb.Length > 0)
            {
                if (any) outSb.Append("\n\n");
                int baseOffset = outSb.Length;
                outSb.Append(bodySb);
                any = true;
                if (spans is not null)
                    foreach (var (idx, s, e) in spans)
                        pieces!.Add(new RenderPiece("block", doc.Blocks[idx], baseOffset + s, baseOffset + e));
            }
        }

        foreach (var (kind, text) in TailPieces(doc, rc))
        {
            if (any) outSb.Append("\n\n");
            any = true;
            int start = outSb.Length;
            outSb.Append(text);
            pieces?.Add(new RenderPiece(kind, null, start, outSb.Length));
        }

        if (outSb.Length == 0) return "";
        outSb.Append('\n');
        return outSb.ToString();
    }

    /// The pieces after the body: the headers and footers section, notes, then notices.
    internal static IEnumerable<(string Kind, string Text)> TailPieces(Document doc, Ctx rc)
    {
        var opts = rc.Options;
        if (opts.IncludeHeadersAndFooters && doc.HeadersAndFooters.Count > 0)
        {
            var hfSb = new StringBuilder();
            if (AppendBlocks(doc.HeadersAndFooters, rc, hfSb) && hfSb.Length > 0)
                yield return ("headersFooters", "## Headers and footers\n\n" + hfSb);
        }

        if (doc.Notes.Count > 0)
        {
            var renderedDefs = new HashSet<int>();
            var ordered = new List<(Note Note, int Num)>(doc.Notes.Count);
            foreach (var n in doc.Notes)
            {
                if (n.Kind == NoteKind.Comment && !opts.IncludeComments) continue;
                if (rc.Nums.TryGetValue(n.Id, out int num)) ordered.Add((n, num));
            }
            ordered.Sort(static (a, b) => a.Num.CompareTo(b.Num));

            foreach (var (note, num) in ordered)
            {
                string body = RenderBlocks(note.Blocks, rc);
                if (body.Length == 0) continue;
                if (!renderedDefs.Add(num))
                {
                    Log.Debug($"duplicate note id \"{note.Id}\" dropped from output");
                    continue;
                }
                var sb = new StringBuilder();
                var lines = Str.Lines(body).ToList();
                string first = lines.Count > 0 ? lines[0] : "";
                sb.Append("[^").Append(num).Append("]: ").Append(first);
                for (int i = 1; i < lines.Count; i++)
                {
                    sb.Append('\n');
                    if (lines[i].Length != 0) sb.Append("    ").Append(lines[i]);
                }
                yield return ("note", sb.ToString());
            }
        }

        if ((opts.EmitHiddenNotice || opts.EmitDeletedChangeNotice) && doc.Notices.Count > 0)
        {
            foreach (var notice in doc.Notices)
            {
                if (string.IsNullOrWhiteSpace(notice)) continue;
                yield return ("notice", "*" + notice.Trim() + "*");
            }
        }
    }

    /// Context for the whole document: note numbers and link anchors resolved over all of it.
    internal static Ctx DocumentCtx(Document doc, ConvertOptions opts) =>
        new(NumberNotes(doc, opts), Anchors.ResolveAnchors(doc), opts, doc.Assets);

    /// Context for a block that renders alone (see Anchors.RendersAlone), before the rest is known.
    internal static Ctx StandaloneCtx(ConvertOptions opts) => new(EmptyNotes, AnchorMap.Empty, opts);

    /// One top-level block's Markdown piece, or null when it renders to nothing.
    internal static string? RenderBlock(Block block, Ctx rc)
    {
        var sb = new StringBuilder();
        return AppendBlock(block, rc, sb) && sb.Length > 0 ? sb.ToString() : null;
    }

    internal static void AppendFrontMatter(StringBuilder sb, DocumentMetadata meta)
    {
        sb.Append("---\n");
        AppendYamlField(sb, "title", meta.Title);
        AppendYamlField(sb, "author", meta.Author);
        AppendYamlField(sb, "subject", meta.Subject);
        AppendYamlField(sb, "created", meta.Created);
        AppendYamlField(sb, "modified", meta.Modified);
        sb.Append("---");
    }

    private static void AppendYamlField(StringBuilder sb, string key, string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return;
        string cleaned = Text.CleanText(value).Trim();
        if (cleaned.Length == 0) return;
        sb.Append(key).Append(": ");
        sb.Append('"');
        foreach (char c in cleaned)
        {
            switch (c)
            {
                case '\\': sb.Append("\\\\"); break;
                case '"': sb.Append("\\\""); break;
                case '\r': break;
                case '\n': sb.Append(' '); break;
                default: sb.Append(c); break;
            }
        }
        sb.Append("\"\n");
    }

    private static int EstimateCapacity(Document doc)
    {
        int est = doc.Blocks.Count * 64;
        foreach (var b in doc.Blocks)
        {
            if (b is Block.TableBlock tb)
            {
                int cols = tb.Table.Grid.Count > 0 ? Math.Max(1, tb.Table.Grid[0].Count) : 1;
                est += tb.Table.Grid.Count * cols * 12;
            }
        }
        return Math.Clamp(est, 64, 32 * 1024 * 1024);
    }

    /// Number notes in first-reference order; unreferenced notes follow at the
    /// end. The first note wins a duplicated id.
    private static Dictionary<string, int> NumberNotes(Document doc, ConvertOptions opts)
    {
        if (doc.Notes.Count == 0) return EmptyNotes;
        var valid = new Dictionary<string, Note>();
        foreach (var note in doc.Notes)
        {
            if (note.Kind == NoteKind.Comment && !opts.IncludeComments) continue;
            if (!note.Blocks.All(BlockIsBlank) && !valid.ContainsKey(note.Id))
            {
                valid[note.Id] = note;
            }
        }
        if (valid.Count == 0) return EmptyNotes;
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

    private static void CollectNoteRefs(
        IReadOnlyList<Block> blocks, Dictionary<string, Note> valid, List<string> order, HashSet<string> seen)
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

    internal static string RenderBlocks(IReadOnlyList<Block> blocks, Ctx rc)
    {
        if (blocks.Count == 0) return "";
        var sb = new StringBuilder();
        AppendBlocks(blocks, rc, sb);
        return sb.ToString();
    }

    private static bool AppendBlocks(
        IReadOnlyList<Block> blocks, Ctx rc, StringBuilder outSb, List<(int Index, int Start, int End)>? spans = null)
    {
        if (spans is null && blocks.Count >= 512 && ParallelContext.Depth == 0)
        {
            return AppendBlocksParallel(blocks, rc, outSb);
        }
        return AppendBlocksRange(blocks, 0, blocks.Count, rc, outSb, spans);
    }

    private static bool AppendBlocksParallel(IReadOnlyList<Block> blocks, Ctx rc, StringBuilder outSb)
    {
        int chunkCount = Math.Clamp(blocks.Count / 256, 2, Math.Min(Environment.ProcessorCount, 16));
        int chunkSize = (blocks.Count + chunkCount - 1) / chunkCount;
        var chunks = new StringBuilder[chunkCount];

        Parallel.For(0, chunkCount, new ParallelOptions { CancellationToken = rc.Options.Cancel }, c =>
        {
            ParallelContext.Depth++;
            try
            {
                int start = c * chunkSize;
                int end = Math.Min(start + chunkSize, blocks.Count);
                if (start < end)
                {
                    var sb = new StringBuilder((end - start) * 64);
                    if (AppendBlocksRange(blocks, start, end, rc, sb) && sb.Length > 0)
                        chunks[c] = sb;
                }
            }
            finally
            {
                ParallelContext.Depth--;
            }
        });

        bool any = false;
        for (int c = 0; c < chunkCount; c++)
        {
            var chunk = chunks[c];
            if (chunk is null || chunk.Length == 0) continue;
            if (any) outSb.Append(blocks[c * chunkSize] is Block.TableBlock { ContinuesPrevious: true } ? "\n" : "\n\n");
            any = true;
            outSb.Append(chunk);
        }
        return any;
    }

    private static bool AppendBlocksRange(
        IReadOnlyList<Block> blocks, int start, int end, Ctx rc, StringBuilder outSb,
        List<(int Index, int Start, int End)>? spans = null)
    {
        bool any = false;
        for (int i = start; i < end; i++)
        {
            rc.Options.Cancel.ThrowIfCancellationRequested();
            int saveLen = outSb.Length;
            if (any) outSb.Append(blocks[i] is Block.TableBlock { ContinuesPrevious: true } ? "\n" : "\n\n");
            int contentStart = outSb.Length;
            if (AppendBlock(blocks[i], rc, outSb) && outSb.Length > contentStart)
            {
                any = true;
                spans?.Add((i, contentStart, outSb.Length));
            }
            else
            {
                outSb.Length = saveLen;
            }
        }
        return any;
    }

    [ThreadStatic]
    private static StringBuilder? t_paraSb;

    private static bool AppendBlock(Block block, Ctx rc, StringBuilder outSb)
    {
        switch (block)
        {
            case Block.Heading h:
            {
                int level = Math.Clamp((int)h.Level, 1, 6);
                if (h.Content.Count == 1 && h.Content[0] is Inline.Text ht && ht.Style == Style.Plain)
                {
                    ReadOnlySpan<char> hs = ht.Value.AsSpan();
                    if (!hs.IsEmpty && !char.IsWhiteSpace(hs[0]) && !char.IsWhiteSpace(hs[^1]))
                    {
                        outSb.Append('#', level).Append(' ');
                        Escaper.AppendEscapedText(hs, InlineContext.Heading, default, outSb);
                        return true;
                    }
                }
                string text = InlineRenderer.RenderInlines(h.Content, InlineContext.Heading, rc).Trim();
                if (text.Length == 0) return false;
                outSb.Append('#', level).Append(' ').Append(text);
                return true;
            }
            case Block.Paragraph p:
            {
                if (p.Inlines.Count == 0) return false;
                if (p.Inlines.Count == 1 && p.Inlines[0] is Inline.Text pt && pt.Style == Style.Plain)
                {
                    ReadOnlySpan<char> ps = pt.Value.AsSpan();
                    if (ps.IsEmpty) return false;
                    if (ps.IndexOfAny('\r', '\n') < 0 && !char.IsWhiteSpace(ps[0]) && !char.IsWhiteSpace(ps[^1])
                        && ps[^1] != '\\')
                    {
                        Escaper.AppendEscapedText(
                            ps, InlineContext.Block, new EscapeOpts { AtLineStart = true }, outSb);
                        return true;
                    }
                }
                var sb = t_paraSb ??= new StringBuilder(256);
                sb.Clear();
                InlineRenderer.AppendInlines(p.Inlines, InlineContext.Block, rc, sb);
                if (sb.Length == 0) return false;
                string text = sb.ToString();
                if (sb.Capacity > 65536) sb.Capacity = 256;
                sb.Clear();
                string trimmed = TrimParagraph(text);
                if (trimmed.Length == 0) return false;
                outSb.Append(trimmed);
                return true;
            }
            case Block.ListBlock lb:
                return AppendList(lb.List, rc, outSb);
            case Block.TableBlock tb when tb.Table.Kind == TableKind.Layout && tb.Table.IsSingleCell():
            {
                var cell = ((CellSlot.Origin)tb.Table.Grid[0][0]).Cell;
                return AppendBlocks(cell.Blocks, rc, outSb);
            }
            case Block.TableBlock tb:
                return TableRenderer.AppendTable(tb.Table, rc, outSb, tb.ContinuesPrevious);
            case Block.BlockQuote bq:
            {
                string inner = RenderBlocks(bq.Blocks, rc);
                if (inner.Length == 0) return false;
                bool first = true;
                foreach (var l in Str.Lines(inner))
                {
                    if (!first) outSb.Append('\n');
                    first = false;
                    if (l.Length == 0) outSb.Append('>');
                    else outSb.Append("> ").Append(l);
                }
                return true;
            }
            case Block.CodeBlock cb:
            {
                string fence = Escaper.BacktickFence(cb.Text, 3);
                string lang = cb.Lang ?? "";
                ReadOnlySpan<char> body = cb.Text.AsSpan().TrimEnd('\n');
                outSb.Append(fence).Append(lang).Append('\n').Append(body).Append('\n').Append(fence);
                return true;
            }
            case Block.Rule:
                outSb.Append("---");
                return true;
            case Block.Math m:
            {
                ReadOnlySpan<char> tex = m.Tex.AsSpan().Trim();
                if (tex.IsEmpty) return false;
                outSb.Append("$$\n");
                int backslashes = 0;
                foreach (char c in tex)
                {
                    if (c == '$' && backslashes % 2 == 0) outSb.Append('\\');
                    outSb.Append(c);
                    backslashes = c == '\\' ? backslashes + 1 : 0;
                }
                outSb.Append("\n$$");
                return true;
            }
            default:
                return false;
        }
    }

    /// A decimal item whose label is only its own number ("3", "3)"): Markdown's "3." says the same.
    private static bool IsPlainDecimalLabel(List list, ulong n, string label, Ctx rc)
    {
        if (!rc.Options.OrderedDecimalLists || list.Marker != MarkerKind.Decimal) return false;
        string own = n.ToString(System.Globalization.CultureInfo.InvariantCulture);
        return label == own
            || (label.Length == own.Length + 1 && label.StartsWith(own, StringComparison.Ordinal) && label[^1] == ')');
    }

    private static bool AppendList(List list, Ctx rc, StringBuilder outSb)
    {
        if (list.Items.Count == 0) return false;
        var renderedItems = new List<string>(list.Items.Count);
        bool loose = false;
        var sb = new StringBuilder();
        for (int i = 0; i < list.Items.Count; i++)
        {
            var item = list.Items[i];
            ulong n = list.Start > ulong.MaxValue - (ulong)i ? ulong.MaxValue : list.Start + (ulong)i;
            string marker = item.MarkerLabel is { } label && !IsPlainDecimalLabel(list, n, label, rc)
                ? $"- {EscapeMarkerLabel(label, InlineContext.Block)} "
                : list.Marker switch
                {
                    MarkerKind.Bullet => "- ",
                    MarkerKind.Decimal => $"{n}. ",
                    _ => $"- {list.Marker.Label(n)} ",
                };
            string body = RenderBlocks(item.Blocks, rc);
            if (item.Blocks.Count > 1) loose = true;
            int indentLen = marker.EnumerateRunes().Count();
            sb.Clear();
            sb.Append(marker);
            bool firstLine = true;
            foreach (var line in Str.Lines(body))
            {
                if (firstLine)
                {
                    sb.Append(line);
                    firstLine = false;
                }
                else
                {
                    sb.Append('\n');
                    if (line.Length == 0) loose = true;
                    else sb.Append(' ', indentLen).Append(line);
                }
            }
            renderedItems.Add(sb.ToString());
        }
        string sep = loose ? "\n\n" : "\n";
        for (int i = 0; i < renderedItems.Count; i++)
        {
            if (i > 0) outSb.Append(sep);
            outSb.Append(renderedItems[i]);
        }
        return true;
    }

    /// Trim paragraph lines, keeping hard-break backslashes intact.
    private static string TrimParagraph(string text)
    {
        if (text.AsSpan().IndexOfAny('\r', '\n') < 0)
        {
            ReadOnlySpan<char> s = text.AsSpan().TrimStart();
            if (!EndsWithHardBreak(s)) s = s.TrimEnd();
            if (s.TrimEnd('\\').Trim().IsEmpty) return "";
            if (EndsWithHardBreak(s)) s = s[..^1].TrimEnd();
            return s.Length == text.Length ? text : s.ToString();
        }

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

    private static bool EndsWithHardBreak(ReadOnlySpan<char> line)
    {
        int count = 0;
        for (int i = line.Length - 1; i >= 0 && line[i] == '\\'; i--) count++;
        return count % 2 == 1;
    }
}
