using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Models;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Index;

public static partial class ParallelSegmentBuilder
{
    private static void EmbedSingleDoc(
        SearchDocument doc,
        ITextEmbedder? embedder,
        int dim,
        float[] floatBuf,
        sbyte[] sbyteBuf,
        Span<byte> destRow)
    {
        if (doc.Vector is { Length: > 0 } own)
        {
            if (own.Length != dim)
            {
                throw new ArgumentException(
                    $"Document '{doc.Id}' has a vector of {own.Length} dimensions, but the index uses {dim}. Every " +
                        "vector of an index must have the same dimensions (as the embedder's, when one is set).");
            }

            foreach (var x in own)
            {
                if (!float.IsFinite(x))
                {
                    throw new ArgumentException(
                        $"Document '{doc.Id}' has a vector with a value that is not a finite number.");
                }
            }

            own.CopyTo(floatBuf, 0);
            if (!doc.VectorIsStored)
            {
                SimdVectorMath.NormalizeInPlace(floatBuf);
            }
        }
        else if (embedder is not null)
        {
            var text = doc.Title;
            if (doc.Keys.Length > 0) text = text + " " + doc.Keys;
            if (doc.Body.Length > 0)
            {
                var bodySlice = doc.Body.Length > 1500 ? doc.Body[..1500] : doc.Body;
                text = text + " " + bodySlice;
            }

            embedder.Embed(text.AsSpan(), floatBuf);
        }
        else
        {
            // An index of external vectors: a document without one has no vector (scale 0, never a match).
            destRow.Clear();
            return;
        }

        var scale = SimdVectorMath.QuantizeInt8(floatBuf, sbyteBuf);
        BinaryPrimitives.WriteSingleLittleEndian(destRow, scale);
        System.Runtime.InteropServices.MemoryMarshal.AsBytes(sbyteBuf.AsSpan()).CopyTo(destRow[4..]);
    }

    /// <summary>The 1-bit sign code of every stored Int8 vector: bit i of a document's words is set when component i is
    /// positive.</summary>
    internal static byte[] BuildVectorBits(byte[] vectorData, int docCount, int dim)
    {
        var rowStride = 4 + dim;
        var bitStride = SegmentHeader.VectorBitsStride(dim);
        var bits = new byte[(long)docCount * bitStride];
        Parallel.For(0, docCount, d =>
        {
            var row = vectorData.AsSpan((int)((long)d * rowStride) + 4, dim);
            var dest = bits.AsSpan((int)((long)d * bitStride), bitStride);
            for (var i = 0; i < dim; i++)
            {
                if ((sbyte)row[i] > 0)
                {
                    dest[i >> 3] |= (byte)(1 << (i & 7));
                }
            }
        });
        return bits;
    }

    private static IReadOnlyList<SearchDocument> ExpandDocs(IReadOnlyList<SearchDocument> docs, SearchOptions options)
    {
        if (!options.GlossaryDocs || options.DomainPack.Concepts.Count == 0)
        {
            return docs;
        }

        var targets = docs
            .GroupBy(static d => d.Id, StringComparer.Ordinal)
            .ToDictionary(static g => g.Key, static g => g.First(), StringComparer.Ordinal);
        var glossary = options.DomainPack.BuildGlossaryDocuments(targets);
        if (glossary.Count == 0)
        {
            return docs;
        }

        var combined = new List<SearchDocument>(docs.Count + glossary.Count);
        combined.AddRange(docs);
        combined.AddRange(glossary);
        return combined;
    }

    private static ShardResult EmptyShard(int shardIdx, int start) => new()
    {
        ShardIdx = shardIdx,
        StartDoc = start,
        Count = 0,
        Blobs = [],
        LenTitle = [],
        LenKeys = [],
        LenBody = [],
        Terms = new Dictionary<string, TermPostingBuilder>(StringComparer.Ordinal),
        Vocab = new Dictionary<string, (string, int)>(StringComparer.Ordinal),
        Exact = new Dictionary<string, List<int>>(StringComparer.Ordinal),
        PositionPool = [],
    };

    private static ShardResult BuildShard(
        int shardIdx,
        IReadOnlyList<SearchDocument> docs,
        int start,
        int count,
        SearchOptions options,
        AnalyzerMode mode,
        bool hasMetadata,
        bool hasLex,
        bool compressBody)
    {
        var blobs = new byte[count][];
        var lenTitle = new int[count];
        var lenKeys = new int[count];
        var lenBody = new int[count];
        var terms = new Dictionary<string, TermPostingBuilder>(StringComparer.Ordinal);
        var vocab = new Dictionary<string, (string Term, int Count)>(StringComparer.Ordinal);
        var exact = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        var positionPool = new List<int>(count * 16);

        var blobWriter = new ArrayBufferWriter<byte>(512);
        var docTermData = new Dictionary<string, DocTermAccum>(64, StringComparer.Ordinal);
        var accumPool = new Stack<DocTermAccum>(64);

        for (var i = 0; i < count; i++)
        {
            var docId = start + i;
            var doc = docs[docId];

            blobWriter.Clear();
            EncodeDocBlob(blobWriter, doc, hasMetadata, hasLex, compressBody);
            blobs[i] = blobWriter.WrittenSpan.ToArray();

            string f0 = options.Fields ? doc.Title : doc.Title + "\n" + doc.IndexedKeys + "\n" + doc.Body;
            string f1 = options.Fields ? doc.IndexedKeys : "";
            string f2 = options.Fields ? doc.Body : "";

            lenTitle[i] = TokenizeField(f0, 0, 0, options.Normalize, mode, docTermData, accumPool, vocab);
            lenKeys[i] = TokenizeField(f1, 1, 1_000_000, options.Normalize, mode, docTermData, accumPool, vocab);
            lenBody[i] = TokenizeField(f2, 2, 2_000_000, options.Normalize, mode, docTermData, accumPool, vocab);

            foreach (var (term, acc) in docTermData)
            {
                if (!terms.TryGetValue(term, out var builder))
                {
                    terms[term] = builder = new TermPostingBuilder();
                }

                var posStart = positionPool.Count;
                var posCount = acc.Positions.Count;
                if (posCount > 0)
                {
                    positionPool.AddRange(acc.Positions);
                }

                builder.Postings.Add(new ShardPosting(docId, acc.TfT, acc.TfK, acc.TfB, shardIdx, posStart, posCount));
                acc.Reset();
                accumPool.Push(acc);
            }

            docTermData.Clear();

            var exactCandidates = (doc.TitleIsName ? doc.Names.Append(doc.Title) : doc.Names)
                .Select(n => TextAnalyzer.Norm(n, mode))
                .Where(static n => n.Length > 0)
                .SelectMany(n => new[] { n, TextAnalyzer.Stem(n, mode) })
                .Distinct(StringComparer.Ordinal);

            foreach (var key in exactCandidates)
            {
                if (!exact.TryGetValue(key, out var list))
                {
                    exact[key] = list = [];
                }

                list.Add(docId);
            }
        }

        return new ShardResult
        {
            ShardIdx = shardIdx,
            StartDoc = start,
            Count = count,
            Blobs = blobs,
            LenTitle = lenTitle,
            LenKeys = lenKeys,
            LenBody = lenBody,
            Terms = terms,
            Vocab = vocab,
            Exact = exact,
            PositionPool = positionPool,
        };
    }

    private sealed class DocTermAccum
    {
        public int TfT;
        public int TfK;
        public int TfB;
        public readonly List<int> Positions = new(4);

        public void Reset()
        {
            TfT = 0;
            TfK = 0;
            TfB = 0;
            Positions.Clear();
        }
    }

    private static int TokenizeField(
        string text,
        int fieldIndex,
        int basePos,
        bool normalize,
        AnalyzerMode mode,
        Dictionary<string, DocTermAccum> docTermData,
        Stack<DocTermAccum> accumPool,
        Dictionary<string, (string Term, int Count)> vocab)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var tokenCount = 0;
        var pos = basePos;

        void Record(string raw, string term, int position)
        {
            tokenCount++;
            if (vocab.TryGetValue(raw, out var prev))
            {
                vocab[raw] = (prev.Term, prev.Count + 1);
            }
            else
            {
                vocab[raw] = (term, 1);
            }

            if (!docTermData.TryGetValue(term, out var acc))
            {
                acc = accumPool.Count > 0 ? accumPool.Pop() : new DocTermAccum();
                docTermData[term] = acc;
            }

            switch (fieldIndex)
            {
                case 0: acc.TfT++; break;
                case 1: acc.TfK++; break;
                default: acc.TfB++; break;
            }

            if (acc.Positions.Count < MaxStoredPositionsPerDocTerm)
            {
                if (acc.Positions.Count == 0 || position > acc.Positions[^1])
                {
                    acc.Positions.Add(position);
                }
            }
        }

        if (!normalize)
        {
            var sb = new StringBuilder();
            foreach (var c in text)
            {
                if (char.IsLetterOrDigit(c))
                {
                    sb.Append(char.ToLowerInvariant(c));
                }
                else if (sb.Length > 0)
                {
                    var s = sb.ToString();
                    Record(s, s, pos++);
                    sb.Clear();
                }
            }

            if (sb.Length > 0)
            {
                var s = sb.ToString();
                Record(s, s, pos++);
            }

            return tokenCount;
        }

        foreach (var word in TextAnalyzer.Words(text, mode))
        {
            var parts = TextAnalyzer.Parts(word);
            var firstPartPos = pos;
            var emittedParts = 0;

            foreach (var part in parts)
            {
                var lower = TextAnalyzer.Lower(part, mode);
                if (!TextAnalyzer.IsStopWord(lower))
                {
                    Record(lower, TextAnalyzer.Stem(lower, mode), pos++);
                    emittedParts++;
                }
            }

            if (parts.Count > 1)
            {
                var joined = TextAnalyzer.Norm(word, mode);
                Record(joined, TextAnalyzer.Stem(joined, mode), emittedParts > 0 ? firstPartPos : pos++);
            }
        }

        return tokenCount;
    }

    /// <summary>Stored bodies shorter than this are kept raw: a compressed frame would not pay for its tag.</summary>
    private const int MinCompressedBodyBytes = 64;

    private const byte BodyRaw = 0;
    private const byte BodyCompressedTag = 1;
}
