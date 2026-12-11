using System.Text;
using OmlDoc.Model;
using OmlDoc.Render.Markdown;

namespace OmlDoc.Render.Chunking;

/// One chunk of the Markdown output. Text is exactly Markdown[Start..End].
public sealed record Chunk(
    int Index,
    IReadOnlyList<string> HeadingPath,
    string Text,
    int Tokens,
    int Start,
    int End,
    IReadOnlyList<Provenance?> Sources,
    bool Oversize);

/// Splits the rendered Markdown into RAG chunks along its top-level blocks.
///
/// Rules (deterministic, no randomness, no culture):
///  - A heading starts a new chunk, unless the chunk so far holds only headings (a title directly followed
///    by a subtitle stays together). Every chunk carries the heading path (outer to inner) in force at its start.
///  - Blocks are packed greedily while the chunk stays within the limit.
///  - A table is never split. A table that does not fit with the text before it starts a new chunk; a table
///    larger than the limit becomes a chunk of its own (with only the headings directly above it), flagged
///    Oversize. We chose "own oversize chunk" over "split by rows with the header repeated".
///  - A list is kept whole when it fits; a longer list is cut between top-level items. Any other block longer
///    than the limit is cut at line ends, then sentence ends, then spaces.
///  - Front matter, the headers/footers section, and the notes/notices tail never share a chunk with body text.
/// Token estimate: ASCII char = 1/4 token, CJK/Hangul/kana char = 1 token, any other char = 1/2 token,
/// summed and rounded up. It is an estimate, not a tokenizer's count.
public static class Chunker
{
    public static int EstimateTokens(string s, int start, int end)
    {
        long q = 0;
        for (int i = start; i < end; i++) q += Quarter(s[i]);
        return (int)((q + 3) / 4);
    }

    private static int Quarter(char c) =>
        c < 0x80 ? 1
        : (c >= 0x2E80 && c <= 0x9FFF) || (c >= 0xAC00 && c <= 0xD7AF) || (c >= 0xF900 && c <= 0xFAFF) ? 4
        : 2;

    private sealed class Unit
    {
        public required RenderPiece Piece;
        public int Section; // 0 front, 1 body, 2 headers/footers, 3 tail
        public int Level;   // heading level, 0 otherwise
        public bool IsTable;
        public bool IsList;
        public string? HeadingText;
    }

    public static List<Chunk> Split(RenderMap map, int maxTokens)
    {
        if (maxTokens < 1) throw new ArgumentOutOfRangeException(nameof(maxTokens));
        string md = map.Markdown;
        var units = new List<Unit>(map.Pieces.Count);
        foreach (var p in map.Pieces)
        {
            var u = new Unit
            {
                Piece = p,
                Section = p.Kind switch { "frontMatter" => 0, "block" => 1, "headersFooters" => 2, _ => 3 },
            };
            switch (p.Block)
            {
                case Block.Heading h: u.Level = h.Level; u.HeadingText = PlainText(h.Content); break;
                case Block.TableBlock: u.IsTable = true; break;
                case Block.ListBlock: u.IsList = true; break;
            }
            units.Add(u);
        }

        var chunks = new List<Chunk>();
        var stack = new List<(int Level, string Text)>(); // heading path in force
        int startIdx = -1;          // first unit of the current chunk
        int endIdx = -1;            // last unit
        bool hasBody = false;       // current chunk holds more than headings
        List<string> startPath = [];
        var sources = new List<Provenance?>();

        void Flush(bool oversize = false)
        {
            if (startIdx < 0) return;
            int s = units[startIdx].Piece.Start, e = units[endIdx].Piece.End;
            chunks.Add(new Chunk(chunks.Count, startPath, md.Substring(s, e - s), EstimateTokens(md, s, e), s, e,
                [.. sources], oversize));
            startIdx = -1; hasBody = false; sources.Clear();
        }

        for (int i = 0; i < units.Count; i++)
        {
            var u = units[i];
            int ps = u.Piece.Start, pe = u.Piece.End;

            if (u.Level > 0 && u.Section == 1)
            {
                if (hasBody) Flush();
            }
            else if (startIdx >= 0 && units[startIdx].Section != u.Section)
            {
                Flush();
            }

            // Heading path in force before this unit's own heading takes effect.
            if (u.Level > 0 && u.Section == 1)
            {
                while (stack.Count > 0 && stack[^1].Level >= u.Level) stack.RemoveAt(stack.Count - 1);
                stack.Add((u.Level, u.HeadingText ?? ""));
            }

            int curStart = startIdx >= 0 ? units[startIdx].Piece.Start : ps;
            int joined = EstimateTokens(md, curStart, pe);
            bool fits = joined <= maxTokens;

            if (startIdx >= 0 && !fits && hasBody) Flush();

            if (startIdx < 0)
            {
                startIdx = i;
                startPath = u.Section == 1 ? PathFor(stack, u) : u.Section == 2 ? ["Headers and footers"] : [];
            }
            else if (u.Section == 1 && u.Level == 0 && !hasBody)
            {
                // First body content after bare headings: path is the deepest heading in force.
                startPath = PathFor(stack, u);
            }
            endIdx = i;
            if (u.Level == 0) hasBody = true;
            sources.Add(u.Piece.Block?.Source);

            int total = EstimateTokens(md, units[startIdx].Piece.Start, pe);
            if (total > maxTokens)
            {
                if (u.IsTable)
                {
                    Flush(oversize: true); // whole table (plus headings above it) as one oversize chunk
                }
                else if (u.Level == 0)
                {
                    // Too long and not a table: cut this unit's text out of the chunk and split it.
                    CutAndSplit(i);
                }
            }
        }
        Flush();
        return chunks;

        void CutAndSplit(int i)
        {
            var u = units[i];
            // Emit any headings that preceded this unit as part of the first piece.
            int chunkStart = units[startIdx].Piece.Start;
            var path = startPath;
            var src = new List<Provenance?>(sources);
            startIdx = -1; hasBody = false; sources.Clear();
            int from = chunkStart, end = u.Piece.End;
            bool first = true;
            while (from < end)
            {
                int cut = FindCut(md, from, end, maxTokens, u.IsList);
                chunks.Add(new Chunk(chunks.Count, path, md.Substring(from, cut - from),
                    EstimateTokens(md, from, cut), from, cut, first ? src : [u.Piece.Block?.Source],
                    EstimateTokens(md, from, cut) > maxTokens));
                from = cut;
                while (from < end && (md[from] == '\n' || md[from] == ' ')) from++;
                first = false;
            }
        }
    }

    private static List<string> PathFor(List<(int Level, string Text)> stack, Unit u)
    {
        var path = new List<string>(stack.Count);
        foreach (var s in stack) path.Add(s.Text);
        return path;
    }

    /// Largest cut in (from, end] whose text stays within the limit, preferring top-level list-item starts or
    /// line ends, then sentence ends, then spaces; always makes progress.
    private static int FindCut(string md, int from, int end, int maxTokens, bool isList)
    {
        long q = 0;
        int lastLine = -1, lastSentence = -1, lastSpace = -1, i = from;
        long limit = (long)maxTokens * 4;
        for (; i < end; i++)
        {
            q += Quarter(md[i]);
            if (q > limit) break;
            char c = md[i];
            if (c == '\n')
            {
                bool itemStart = i + 1 < end && md[i + 1] != ' ' && md[i + 1] != '\t';
                if (!isList || itemStart) lastLine = i;
            }
            else if ((c == '.' || c == '!' || c == '?') && i + 1 < end && md[i + 1] == ' ') lastSentence = i;
            else if (c == ' ') lastSpace = i - 1;
        }
        if (i >= end) return end;
        int cut = lastLine > from
            ? lastLine
            : lastSentence > from ? lastSentence + 1 : lastSpace > from ? lastSpace + 1 : -1;
        if (cut <= from) cut = Math.Max(from + 1, i);
        return cut;
    }

    internal static string PlainText(IReadOnlyList<Inline> inlines)
    {
        var sb = new StringBuilder();
        void Walk(IReadOnlyList<Inline> list)
        {
            foreach (var inl in list)
            {
                switch (inl)
                {
                    case Inline.Text t: sb.Append(t.Value); break;
                    case Inline.Link l: Walk(l.Content); break;
                    case Inline.Image img: sb.Append(img.Alt); break;
                    case Inline.LineBreak: sb.Append(' '); break;
                }
            }
        }
        Walk(inlines);
        return sb.ToString().Trim();
    }
}
