using System.Text;
using OmlDoc.Model;
using OmlDoc.Shared;

namespace OmlDoc.Render.Markdown;

/// Maps internal anchor ids to the fragment they will have in the rendered
/// Markdown. Port of render/markdown/anchors.rs.
internal sealed class AnchorMap
{
    public static readonly AnchorMap Empty = new([]);
    private readonly Dictionary<string, Resolved> _resolved;

    public AnchorMap(Dictionary<string, Resolved> resolved) => _resolved = resolved;

    public string? Fragment(string id) =>
        _resolved.TryGetValue(id, out var r) ? r.Fragment : null;

    public string? HtmlId(string id) =>
        _resolved.TryGetValue(id, out var r) && r.EmitHtml ? r.Fragment : null;
}

internal sealed record Resolved(string Fragment, bool EmitHtml);

internal static class Anchors
{
    public static AnchorMap ResolveAnchors(Document doc)
    {
        var linked = new HashSet<string>();
        WalkBlocks(doc.Blocks, block => CollectLinkTargets(block, linked), skipPlainTables: true);
        foreach (var note in doc.Notes)
        {
            WalkBlocks(note.Blocks, block => CollectLinkTargets(block, linked), skipPlainTables: true);
        }
        if (linked.Count == 0) return AnchorMap.Empty;

        var ids = new UniqueIds();
        var resolved = new Dictionary<string, Resolved>();

        // Pass 1: headings claim their GFM slugs in render order, binding any
        // heading-coincident anchor ids to those slugs.
        WalkBlocks(doc.Blocks, block =>
        {
            if (block is not Block.Heading h) return;
            string slug = ids.Claim(GfmSlug(Inline.ToPlainText(h.Content)))!;
            void Bind(string id)
            {
                if (!resolved.ContainsKey(id)) resolved[id] = new Resolved(slug, false);
            }
            if (h.Anchor is { } anchorId) Bind(anchorId);
            ForEachAnchor(h.Content, Bind);
        });

        // Pass 2: every remaining anchor a link targets gets a sanitized HTML id.
        void Assign(string id)
        {
            if (linked.Contains(id) && !resolved.ContainsKey(id)
                && ids.Claim(SanitizeId(id)) is { } html)
            {
                resolved[id] = new Resolved(html, true);
            }
        }
        WalkBlocks(doc.Blocks, block => BindBlockAnchors(block, Assign));
        foreach (var note in doc.Notes)
        {
            WalkBlocks(note.Blocks, block => BindBlockAnchors(block, Assign));
        }

        return new AnchorMap(resolved);
    }

    private static void CollectLinkTargets(Block block, HashSet<string> output)
    {
        switch (block)
        {
            case Block.Heading h: ForEachLinkTarget(h.Content, output); break;
            case Block.Paragraph p: ForEachLinkTarget(p.Inlines, output); break;
        }
    }

    private static void ForEachLinkTarget(IReadOnlyList<Inline> inlines, HashSet<string> output)
    {
        foreach (var inline in inlines)
        {
            if (inline is Inline.Link l)
            {
                if (l.Target is LinkTarget.Anchor a) output.Add(a.Id);
                ForEachLinkTarget(l.Content, output);
            }
        }
    }

    private static void BindBlockAnchors(Block block, Action<string> assign)
    {
        switch (block)
        {
            case Block.Heading h: ForEachAnchor(h.Content, assign); break;
            case Block.Paragraph p: ForEachAnchor(p.Inlines, assign); break;
        }
    }

    /// Depth-first walk over all blocks, using an explicit stack.
    private static void WalkBlocks(IReadOnlyList<Block> blocks, Action<Block> f, bool skipPlainTables = false)
    {
        var stack = new Stack<Block>();
        for (int i = blocks.Count - 1; i >= 0; i--) stack.Push(blocks[i]);
        while (stack.Count > 0)
        {
            var block = stack.Pop();
            f(block);
            switch (block)
            {
                case Block.ListBlock lb:
                    for (int i = lb.List.Items.Count - 1; i >= 0; i--)
                    {
                        var itemBlocks = lb.List.Items[i].Blocks;
                        for (int j = itemBlocks.Count - 1; j >= 0; j--) stack.Push(itemBlocks[j]);
                    }
                    break;
                case Block.TableBlock tb when !skipPlainTables || !tb.Table.IsPlainTextOnly || tb.Table.HasLinks:
                    for (int r = tb.Table.Grid.Count - 1; r >= 0; r--)
                    {
                        var row = tb.Table.Grid[r];
                        for (int c = row.Count - 1; c >= 0; c--)
                        {
                            if (row[c] is CellSlot.Origin o)
                            {
                                for (int j = o.Cell.Blocks.Count - 1; j >= 0; j--) stack.Push(o.Cell.Blocks[j]);
                            }
                        }
                    }
                    break;
                case Block.BlockQuote bq:
                    for (int i = bq.Blocks.Count - 1; i >= 0; i--) stack.Push(bq.Blocks[i]);
                    break;
            }
        }
    }

    private static void ForEachAnchor(IReadOnlyList<Inline> inlines, Action<string> f)
    {
        foreach (var inline in inlines)
        {
            switch (inline)
            {
                case Inline.Anchor a: f(a.Id); break;
                case Inline.Link l: ForEachAnchor(l.Content, f); break;
            }
        }
    }

    /// Allocates ids without repeatedly probing used numeric suffixes.
    internal sealed class UniqueIds
    {
        private readonly HashSet<string> _used = [];
        private readonly Dictionary<string, int> _nextSuffix = [];

        public string? Claim(string baseId)
        {
            if (_used.Add(baseId))
            {
                if (!_nextSuffix.ContainsKey(baseId)) _nextSuffix[baseId] = 1;
                return baseId;
            }
            int n = _nextSuffix.TryGetValue(baseId, out int s) ? s : 1;
            while (true)
            {
                string candidate = $"{baseId}-{n}";
                n++;
                if (_used.Add(candidate))
                {
                    _nextSuffix[baseId] = n;
                    if (!_nextSuffix.ContainsKey(candidate)) _nextSuffix[candidate] = 1;
                    return candidate;
                }
            }
        }
    }

    /// GFM-style heading slugs: full-Unicode lowercase, spaces become hyphens,
    /// word-forming characters and hyphens survive, everything else drops.
    public static string GfmSlug(string text)
    {
        var sb = new StringBuilder();
        foreach (char c in text.Trim().ToLowerInvariant())
        {
            if (c == ' ') sb.Append('-');
            else if (c == '-') sb.Append(c);
            else if (Str.IsAlphanumeric(c) || Str.IsCombiningMark(c) || Str.IsConnectorPunctuation(c)) sb.Append(c);
        }
        return sb.Length == 0 ? "section" : sb.ToString();
    }

    /// Sanitize a source anchor id into a stable [a-z0-9-_] HTML id.
    public static string SanitizeId(string id)
    {
        var sb = new StringBuilder(id.Length);
        bool prevDash = false;
        foreach (char raw in id)
        {
            char c = Str.ToLowerAscii(raw);
            char mapped = c is (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_' or '-' ? c : '-';
            if (mapped == '-' && prevDash) continue;
            prevDash = mapped == '-';
            sb.Append(mapped);
        }
        string trimmed = sb.ToString().Trim('-');
        return trimmed.Length == 0 ? "anchor" : trimmed;
    }
}
