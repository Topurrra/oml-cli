using System.Buffers;
using OmlDoc.Model;
using OmlDoc.Package.Xml;
using OmlDoc.Shared;

namespace OmlDoc.Formats.Docx;

internal readonly record struct RawBodyItem(bool IsParagraph, ParaKind? Kind, List<Piece>? Pieces, List<Block>? Blocks);

/// Parallel UTF-8 chunking and streaming body parsing for large word/document.xml parts,
/// with per-chunk XML DOM fallback for complex/unusual markup.
internal static partial class DocxFast
{
    private const int MinChunkedBytes = 64 * 1024;
    private const int MinChunkSize = 32 * 1024;

    private static readonly SearchValues<byte> TextSpecialBytes =
        SearchValues.Create((byte)'&', (byte)'\r', (byte)'\n');

    /// With a committer, the blocks are handed over as the body is read (see BodyCommitter): chunk by
    /// chunk on the direct path, and as each chunk's items are read on the DOM path. The blocks that
    /// come back are the same as without one.
    public static List<Block> ParseDocumentBody(byte[] mainBytes, string mainPart, Ctx ctx, BodyCommitter? commit = null)
    {
        if (mainBytes.Length >= MinChunkedBytes &&
            ParallelContext.Depth == 0 &&
            TrySplitBody(mainBytes, out var prefix, out var suffix, out var slices, out bool allowDirectUtf8))
        {
            if (allowDirectUtf8 &&
                !ctx.Numbering.HasOrderedLevels() &&
                (!ctx.Options.IncludeComments || ctx.CommentIds is not { Count: > 0 }) &&
                (!ctx.Options.EmitDeletedChangeNotice || mainBytes.AsSpan().IndexOf("w:del"u8) < 0) &&
                (!ctx.OmitHidden || mainBytes.AsSpan().IndexOf("anish"u8) < 0) &&
                mainBytes.AsSpan().IndexOf("drawing"u8) < 0 &&
                mainBytes.AsSpan().IndexOf("pict"u8) < 0 &&
                mainBytes.AsSpan().IndexOf("object"u8) < 0 &&
                mainBytes.AsSpan().IndexOf("imagedata"u8) < 0)
            {
                if (commit is not null)
                {
                    var streamed = TryStreamChunksDirect(mainBytes, prefix, suffix, slices, ctx, commit);
                    if (streamed is not null) return streamed;
                }
                else
                {
                    var fastItems = TryParseChunksParallelDirect(mainBytes, prefix, suffix, slices, ctx);
                    if (fastItems is not null)
                    {
                        return MergeRawItems(fastItems);
                    }
                }
            }

            var bodies = ParseChunkBodies(mainBytes, prefix, suffix, slices);
            if (bodies is not null)
            {
                bool canParallelBlocks =
                    !ctx.Numbering.HasOrderedLevels() &&
                    mainBytes.AsSpan().IndexOf("drawing"u8) < 0 &&
                    mainBytes.AsSpan().IndexOf("pict"u8) < 0 &&
                    mainBytes.AsSpan().IndexOf("object"u8) < 0 &&
                    mainBytes.AsSpan().IndexOf("imagedata"u8) < 0;

                if (canParallelBlocks && commit is not null)
                {
                    var blocks = new List<Block>();
                    var runs = new Runs();
                    OrderedParallel.Run(bodies.Length,
                        i =>
                        {
                            ParallelContext.Depth++;
                            try
                            {
                                var items = new List<RawBodyItem>(64);
                                CollectRawItems(bodies[i], ctx, items);
                                return items;
                            }
                            finally
                            {
                                ParallelContext.Depth--;
                            }
                        },
                        (_, items) =>
                        {
                            MergeItemsInto(items, blocks, runs);
                            commit.Commit(blocks);
                            return true;
                        });
                    runs.Flush(blocks);
                    return blocks;
                }
                else if (canParallelBlocks)
                {
                    var chunkItems = new List<RawBodyItem>[bodies.Length];
                    Parallel.For(0, bodies.Length, i =>
                    {
                        ParallelContext.Depth++;
                        try
                        {
                            var items = new List<RawBodyItem>(64);
                            CollectRawItems(bodies[i], ctx, items);
                            chunkItems[i] = items;
                        }
                        finally
                        {
                            ParallelContext.Depth--;
                        }
                    });
                    return MergeRawItems(chunkItems);
                }
                else
                {
                    var blocks = new List<Block>();
                    var runs = new Runs();
                    for (int i = 0; i < bodies.Length; i++)
                    {
                        CollectBodyBlocksSequential(bodies[i], ctx, blocks, runs);
                        commit?.Commit(blocks);
                    }
                    runs.Flush(blocks);
                    return blocks;
                }
            }
        }

        var docTree = XmlParser.ParseXml(mainBytes);
        var body = docTree.Find(Ns.W, "document")?.Find(Ns.W, "body")
            ?? throw ConvertException.MalformedPart(mainPart, "no document body");
        return Content.ParseBlocks(body, ctx, commit is null ? null : commit.Commit);
    }

    private static List<Block> MergeRawItems(List<RawBodyItem>[] chunkItems)
    {
        var blocks = new List<Block>();
        var runs = new Runs();
        for (int i = 0; i < chunkItems.Length; i++)
            MergeItemsInto(chunkItems[i], blocks, runs);
        runs.Flush(blocks);
        return blocks;
    }

    private static void MergeItemsInto(List<RawBodyItem> items, List<Block> blocks, Runs runs)
    {
        for (int k = 0; k < items.Count; k++)
        {
            var item = items[k];
            if (item.IsParagraph)
            {
                Content.EmitParagraph(item.Kind!, item.Pieces!, blocks, runs);
            }
            else
            {
                runs.Flush(blocks);
                if (item.Blocks is { Count: > 0 } ready) blocks.AddRange(ready);
            }
        }
    }

    private static List<RawBodyItem>[]? TryParseChunksParallelDirect(
        byte[] mainBytes, byte[] prefix, byte[] suffix, List<(int Start, int End)> slices, Ctx ctx)
    {
        var chunkItems = new List<RawBodyItem>[slices.Count];
        var nodeCounts = new int[slices.Count];
        ConvertException? fatalLimit = null;
        bool failed = false;

        Parallel.For(0, slices.Count, i =>
        {
            try
            {
                var read = ReadDirectChunk(mainBytes, prefix, suffix, slices[i], ctx);
                if (read is null)
                {
                    failed = true;
                    return;
                }
                chunkItems[i] = read.Items;
                nodeCounts[i] = read.Nodes;
            }
            catch (ConvertException e)
            {
                Interlocked.CompareExchange(ref fatalLimit, e, null);
            }
        });

        if (fatalLimit is not null) throw fatalLimit;
        if (failed) return null;

        long totalNodes = 2;
        for (int i = 0; i < nodeCounts.Length; i++) totalNodes += nodeCounts[i];
        if (totalNodes > Package.Limits.MaxXmlNodes)
            throw ConvertException.ResourceLimit(
                "max_xml_nodes", $"XML element count exceeds {Package.Limits.MaxXmlNodes}");

        return chunkItems;
    }

    private sealed record DirectChunk(List<RawBodyItem> Items, int Nodes);

    /// The same blocks as TryParseChunksParallelDirect, handed to the committer chunk by chunk, in
    /// order, while the later chunks are still being read. Null when a chunk cannot be read, like
    /// there. A chunk's items reach the blocks list only through the same merge, so the blocks that
    /// come back are the same.
    private static List<Block>? TryStreamChunksDirect(
        byte[] mainBytes, byte[] prefix, byte[] suffix, List<(int Start, int End)> slices, Ctx ctx, BodyCommitter commit)
    {
        var blocks = new List<Block>();
        var runs = new Runs();
        long totalNodes = 2;
        bool failed = false;
        ConvertException? fatalLimit = null;

        OrderedParallel.Run(slices.Count,
            i =>
            {
                try
                {
                    return ReadDirectChunk(mainBytes, prefix, suffix, slices[i], ctx);
                }
                catch (ConvertException e)
                {
                    Interlocked.CompareExchange(ref fatalLimit, e, null);
                    return null;
                }
            },
            (_, read) =>
            {
                if (read is null)
                {
                    failed = true;
                    return false;
                }
                totalNodes += read.Nodes;
                if (totalNodes > Package.Limits.MaxXmlNodes)
                    throw ConvertException.ResourceLimit(
                        "max_xml_nodes", $"XML element count exceeds {Package.Limits.MaxXmlNodes}");
                MergeItemsInto(read.Items, blocks, runs);
                commit.Commit(blocks);
                return true;
            });

        if (fatalLimit is not null) throw fatalLimit;
        if (failed) return null;
        runs.Flush(blocks);
        return blocks;
    }

    /// One slice of the body as raw items (null when it cannot be read); throws only a fatal limit.
    private static DirectChunk? ReadDirectChunk(
        byte[] mainBytes, byte[] prefix, byte[] suffix, (int Start, int End) slice, Ctx ctx)
    {
        ParallelContext.Depth++;
        try
        {
            var (start, end) = slice;
            var chunkSpan = mainBytes.AsSpan(start, end - start);
            var items = new List<RawBodyItem>(64);
            int nodes = 0;

            if (chunkSpan.IndexOf("xmlns"u8) < 0 &&
                new Utf8ChunkReader(chunkSpan, ctx).TryReadBodyItems(items, ref nodes))
            {
                return new DirectChunk(items, nodes);
            }

            // Per-chunk fallback to XmlParser + CollectRawItems
            int sliceLen = end - start;
            var buf = new byte[prefix.Length + sliceLen + suffix.Length];
            Buffer.BlockCopy(prefix, 0, buf, 0, prefix.Length);
            Buffer.BlockCopy(mainBytes, start, buf, prefix.Length, sliceLen);
            Buffer.BlockCopy(suffix, 0, buf, prefix.Length + sliceLen, suffix.Length);

            var tree = XmlParser.ParseXml(buf);
            var body = tree.Find(Ns.W, "document")?.Find(Ns.W, "body");
            if (body is null) return null;
            nodes = CountElements(body) - 1;
            items.Clear();
            CollectRawItems(body, ctx, items);
            return new DirectChunk(items, nodes);
        }
        catch (ConvertException e) when (e.IsFatal)
        {
            throw;
        }
        catch (Exception)
        {
            // Any failure in a worker sends the whole part to the DOM parser, which reports it properly.
            return null;
        }
        finally
        {
            ParallelContext.Depth--;
        }
    }

    private sealed class DirectTcInfo
    {
        public List<Block> Blocks = [];
        public int ColSpan = 1;
        public int RowSpan = 1;
        public bool Covered;
    }

    private readonly record struct CachedParaStyle(
        HeadingSpec? Heading,
        BlockStyle? BlockStyle,
        ulong? StyleNumId,
        Style ParagraphLevel);

    private static XmlElement[]? ParseChunkBodies(
        byte[] mainBytes, byte[] prefix, byte[] suffix, List<(int Start, int End)> slices)
    {
        var bodies = new XmlElement[slices.Count];
        var nodeCounts = new int[slices.Count];
        ConvertException? fatalLimit = null;
        bool failed = false;

        Parallel.For(0, slices.Count, i =>
        {
            ParallelContext.Depth++;
            try
            {
                var (start, end) = slices[i];
                int sliceLen = end - start;
                var buf = new byte[prefix.Length + sliceLen + suffix.Length];
                Buffer.BlockCopy(prefix, 0, buf, 0, prefix.Length);
                Buffer.BlockCopy(mainBytes, start, buf, prefix.Length, sliceLen);
                Buffer.BlockCopy(suffix, 0, buf, prefix.Length + sliceLen, suffix.Length);

                var tree = XmlParser.ParseXml(buf);
                var body = tree.Find(Ns.W, "document")?.Find(Ns.W, "body");
                if (body is null)
                {
                    failed = true;
                    return;
                }
                bodies[i] = body;
                nodeCounts[i] = CountElements(body) - 1;
            }
            catch (ConvertException e) when (e.IsFatal)
            {
                Interlocked.CompareExchange(ref fatalLimit, e, null);
            }
            catch (Exception)
            {
                // Any failure in a worker sends the whole part to the DOM parser, which reports it properly.
                failed = true;
            }
            finally
            {
                ParallelContext.Depth--;
            }
        });

        if (fatalLimit is not null) throw fatalLimit;
        if (failed) return null;

        long totalNodes = 2;
        for (int i = 0; i < nodeCounts.Length; i++) totalNodes += nodeCounts[i];
        if (totalNodes > Package.Limits.MaxXmlNodes)
            throw ConvertException.ResourceLimit(
                "max_xml_nodes", $"XML element count exceeds {Package.Limits.MaxXmlNodes}");

        return bodies;
    }

    private static int CountElements(XmlElement root)
    {
        int count = 1;
        var stack = new Stack<XmlElement>(32);
        stack.Push(root);
        while (stack.Count > 0)
        {
            var cur = stack.Pop();
            var children = cur.Children;
            for (int i = 0; i < children.Count; i++)
            {
                if (children[i] is XmlElement child)
                {
                    count++;
                    stack.Push(child);
                }
            }
        }
        return count;
    }

    private static void CollectRawItems(XmlElement parent, Ctx ctx, List<RawBodyItem> output)
    {
        var children = parent.Children;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is not XmlElement child) continue;
            if (child.Is(Ns.Mc, "AlternateContent"))
            {
                if (Ctx.AlternateBranch(child) is { } branch) CollectRawItems(branch, ctx, output);
                continue;
            }
            if (child.Is(Ns.M, "oMathPara") || child.Is(Ns.M, "oMath"))
            {
                var mathBlocks = new List<Block>();
                foreach (var tex in Omml.OmathParaToTex(child)) mathBlocks.Add(new Block.Math(tex));
                if (mathBlocks.Count > 0) output.Add(new RawBodyItem(false, null, null, mathBlocks));
                continue;
            }
            if (child.Ns != Ns.W) continue;
            switch (child.Local)
            {
                case "p":
                {
                    var (kind, pieces) = Content.ParseParagraph(child, ctx);
                    output.Add(new RawBodyItem(true, kind, pieces, null));
                    break;
                }
                case "tbl":
                    output.Add(new RawBodyItem(false, null, null, Content.ParseTable(child, ctx)));
                    break;
                case "sdt":
                    if (child.Find(Ns.W, "sdtContent") is { } content) CollectRawItems(content, ctx, output);
                    break;
                case "customXml":
                    CollectRawItems(child, ctx, output);
                    break;
            }
        }
    }

    private static void CollectBodyBlocksSequential(XmlElement parent, Ctx ctx, List<Block> blocks, Runs runs)
    {
        var children = parent.Children;
        for (int i = 0; i < children.Count; i++)
        {
            if (children[i] is not XmlElement child) continue;
            if (child.Is(Ns.Mc, "AlternateContent"))
            {
                if (Ctx.AlternateBranch(child) is { } branch) CollectBodyBlocksSequential(branch, ctx, blocks, runs);
                continue;
            }
            if (child.Is(Ns.M, "oMathPara") || child.Is(Ns.M, "oMath"))
            {
                runs.Flush(blocks);
                foreach (var tex in Omml.OmathParaToTex(child)) blocks.Add(new Block.Math(tex));
                continue;
            }
            if (child.Ns != Ns.W) continue;
            switch (child.Local)
            {
                case "p":
                {
                    var (kind, pieces) = Content.ParseParagraph(child, ctx);
                    Content.EmitParagraph(kind, pieces, blocks, runs);
                    break;
                }
                case "tbl":
                    runs.Flush(blocks);
                    blocks.AddRange(Content.ParseTable(child, ctx));
                    break;
                case "sdt":
                    if (child.Find(Ns.W, "sdtContent") is { } content)
                        CollectBodyBlocksSequential(content, ctx, blocks, runs);
                    break;
                case "customXml":
                    CollectBodyBlocksSequential(child, ctx, blocks, runs);
                    break;
            }
        }
    }
}
