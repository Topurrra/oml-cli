using OmlDoc.Model;
using OmlDoc.Render.Markdown;

namespace OmlDoc.Shared;

/// Deduplicates header and footer block sequences in first-seen order.
internal static class HeadersFooters
{
    public static List<Block> Deduplicate(IEnumerable<IReadOnlyList<Block>> sections, ConvertOptions? options = null)
    {
        var opts = options ?? ConvertOptions.Default;
        var rc = new Ctx([], AnchorMap.Empty, opts);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<Block>();

        foreach (var section in sections)
        {
            if (section.Count == 0) continue;
            string rendered = MarkdownRenderer.RenderBlocks(section, rc).Trim();
            if (rendered.Length == 0) continue;
            if (seen.Add(rendered))
            {
                foreach (var b in section) result.Add(b);
            }
        }
        return result;
    }
}
