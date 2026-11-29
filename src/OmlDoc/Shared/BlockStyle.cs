using OmlDoc.Model;

namespace OmlDoc.Shared;

/// The block container a paragraph style designates.
public enum BlockStyle
{
    Quote,
    Code,
}

/// Paragraph styles that name a block container. Word, Pandoc and
/// LibreOffice all mark quotations and preformatted text with a built-in
/// paragraph style name rather than dedicated markup.
public static class BlockStyles
{
    /// The container a paragraph style name designates. ODF encodes spaces
    /// in internal style names as _20_.
    public static BlockStyle? FromStyleName(string name)
    {
        name = name.Replace("_20_", " ").Trim().ToLowerAscii();
        return name switch
        {
            // Word, Pandoc, LibreOffice.
            "quote" or "intense quote" or "block text" or "quotations" => BlockStyle.Quote,
            "html preformatted" or "source code" or "preformatted text" => BlockStyle.Code,
            _ => null,
        };
    }
}

/// Consecutive paragraphs sharing one styled container, folded into a
/// single block: producers write a multi-paragraph quote, and a code block
/// one line per paragraph, as a run of separately styled paragraphs.
public sealed class StyledRun
{
    private BlockStyle? _style;
    private List<Block>? _quoteBlocks;
    private List<string>? _codeLines;

    /// Add one styled paragraph, closing the open container first when the
    /// style changes.
    public void Push(BlockStyle style, IReadOnlyList<Inline> inlines, List<Block> output)
    {
        if (_style != style)
        {
            Flush(output);
            _style = style;
            if (style == BlockStyle.Quote) _quoteBlocks = [];
            else _codeLines = [];
        }
        if (_codeLines is not null)
        {
            // Code is literal text; character styling is presentation the
            // source applied to its syntax, never content.
            _codeLines.Add(Inline.ToPlainText(inlines));
        }
        else if (_quoteBlocks is not null && !Inline.AreEmpty(inlines))
        {
            _quoteBlocks.Add(new Block.Paragraph(inlines));
        }
    }

    /// Close the open container, if any.
    public void Flush(List<Block> output)
    {
        if (_quoteBlocks is { } inner)
        {
            if (inner.Count > 0) output.Add(new Block.BlockQuote(inner));
        }
        else if (_codeLines is { } lines)
        {
            // Blank lines count only between the code's own lines.
            int first = lines.FindIndex(l => l.Trim().Length > 0);
            int last = lines.FindLastIndex(l => l.Trim().Length > 0);
            if (first >= 0 && last >= 0)
            {
                output.Add(new Block.CodeBlock(null, string.Join("\n", lines.GetRange(first, last - first + 1))));
            }
        }
        _style = null;
        _quoteBlocks = null;
        _codeLines = null;
    }
}
