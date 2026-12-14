using System.Buffers;
using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using OmlSearch.Domain;
using OmlSearch.Query;
using OmlSearch.Semantic;
using OmlSearch.Storage;
using OmlSearch.Text;
namespace OmlSearch.Models;

/// <summary>Hybrid fusion strategy.</summary>
public enum HybridFusion
{
    /// <summary>Weighted reciprocal rank fusion of the lexical and semantic lists (legacy default).</summary>
    Rrf = 0,

    /// <summary>
    /// Score fusion: (1 - SemanticWeight) * lexical score / best lexical score + SemanticWeight * min-max cosine,
    /// over the lexical candidates plus the semantic top list.
    /// </summary>
    Linear = 1,

    /// <summary>Like Linear, but only the lexical candidates are reordered; semantic-only documents are not
    /// added.</summary>
    Rerank = 2,
}

/// <summary>
/// Configurable BM25F weights, expansion rules, confidence thresholds, and hybrid semantic options.
/// </summary>
public sealed record SearchOptions
{
    public bool Normalize { get; init; } = true;
    public bool Fields { get; init; } = true;
    public bool Synonyms { get; init; } = true;
    public bool Typos { get; init; } = true;
    public bool Exact { get; init; } = true;
    public bool Substring { get; init; }
    public bool GlossaryDocs { get; init; } = true;
    public bool ParseOperators { get; init; } = true;

    /// <summary>
    /// Longest query, in UTF-16 characters, that is searched; a longer one is cut (at a word boundary when one is near
    /// the
    /// end, never inside a surrogate pair) and the result carries a warning. Bounds the cost of a hostile or accidental
    /// 64 KB query. Default 4,096; zero or negative turns the cap off. Queries within the cap are searched unchanged.
    /// </summary>
    public int MaxQueryLength { get; init; } = Query.QueryGuard.DefaultMaxLength;

    /// <summary>
    /// Script-aware tokenization (default on): CJK bigrams, Georgian suffix stripper, Greek final sigma. It only
    /// changes
    /// words with non-Latin letters, so English/ASCII results are identical whether it is on or off. Stored in the
    /// index.
    /// </summary>
    public bool ScriptAware { get; init; } = true;

    /// <summary>
    /// Fold accents out of stems ("cafe" matches the accented spelling; Greek tonos, Cyrillic yo). Off by default so
    /// Latin text with accents keeps its legacy terms. Stored in the index: queries follow the index, not this
    /// option.
    /// </summary>
    public bool FoldDiacritics { get; init; }

    /// <summary>The analyzer mode these options index and query with, for hosts that tokenize text the same
    /// way.</summary>
    public Text.AnalyzerMode Analyzer =>
        (ScriptAware ? Text.AnalyzerMode.Scripts : Text.AnalyzerMode.None) |
        (FoldDiacritics ? Text.AnalyzerMode.FoldDiacritics : Text.AnalyzerMode.None);

    public double TitleWeight { get; init; } = 5.0;
    public double KeysWeight { get; init; } = 1.5;
    public double BodyWeight { get; init; } = 1.0;
    public double K1 { get; init; } = 1.6;
    public double TitleB { get; init; } = 0.6;
    public double KeysB { get; init; } = 0.5;
    public double BodyB { get; init; } = 0.5;

    public double SynonymWeight { get; init; } = 0.4;
    public double TypoWeight { get; init; } = 0.7;
    public double ExactQuery { get; init; } = 25.0;
    public double ExactWord { get; init; } = 6.0;
    public double SynonymMinIdf { get; init; } = 2.5;
    public double ConceptWeight { get; init; } = 0.2;
    public int ConceptMinWords { get; init; } = 2;

    public double WeakCoverage { get; init; } = 0.6;
    public double WeakScore { get; init; } = 5.0;
    public double ProximityWeight { get; init; } = 0.35;

    public ITextEmbedder? Embedder { get; init; }
    public IReranker? Reranker { get; init; }
    public bool Hybrid { get; init; } = true;
    public double HybridRrfK { get; init; } = 40.0;
    public double LexicalRrfWeight { get; init; } = 1.0;
    public double SemanticRrfWeight { get; init; } = 1.15;
    public double SemanticFloor { get; init; } = 0.26;
    public double SemanticStrongThreshold { get; init; } = 0.44;

    /// <summary>
    /// How lexical and semantic results are combined when an embedder is set. Linear (default since S3) was chosen on
    /// SciFact train + the repo quality suite: unlike RRF it never fell below lexical-only there. Rrf keeps the old
    /// ranking.
    /// </summary>
    public HybridFusion Fusion { get; init; } = HybridFusion.Linear;

    /// <summary>Linear/Rerank fusion: weight of the normalised cosine (lexical gets 1 - this).</summary>
    public double SemanticWeight { get; init; } = 0.5;

    /// <summary>Linear/Rerank fusion: how many lexical candidates are kept, as a multiple of top (at least
    /// 64).</summary>
    public int FusionDepthFactor { get; init; } = 8;

    /// <summary>
    /// Linear/Rerank fusion: when the best lexical score leads the second by at least this fraction of itself,
    /// the lexical order is kept for the top result (0 disables the gate).
    /// </summary>
    public double LexicalConfidenceGap { get; init; }

    /// <summary>
    /// Build option. When false the index is written without its SymSpell typo table (about 45% of an index on
    /// natural text). Searches over that index then have typo tolerance off unless <see cref="LazySymSpell"/> is set;
    /// every other result is unchanged. Default true (the table is stored, as before).
    /// </summary>
    public bool BuildSymSpellTable { get; init; } = true;

    /// <summary>
    /// Build option, with <see cref="BuildSymSpellTable"/>. When false the typo table is not stored: the index is
    /// written as format v9 (a smaller file) and every reader builds the identical table on the first query that
    /// needs a typo correction, then keeps it in a cache file next to the index (<see cref="PersistLazySymSpell"/>).
    /// Older builds refuse a v9 file. Default true: the table is stored in the index (v4 to v8, readable by older
    /// builds).
    /// </summary>
    public bool StoreSymSpellTable { get; init; } = true;

    /// <summary>
    /// Query option. For an index written with <see cref="BuildSymSpellTable"/> false: build the identical table in
    /// memory on the first query that needs it (a one-off wait, same corrections and scores as a stored table).
    /// Ignored for indexes that store their table, and not needed for v9 indexes (<see cref="StoreSymSpellTable"/>
    /// false), which
    /// always build it on first use. Default false: an index written without a table before v9 has typo tolerance off.
    /// </summary>
    public bool LazySymSpell { get; init; }

    /// <summary>
    /// Query option, for an index opened from a file whose typo table is built on first use (v9, or
    /// <see cref="LazySymSpell"/>): keep the table in a cache file next to the index (<c>.sym</c>), and load it from
    /// there in later processes instead of building it again. It is only a cache: it is written atomically, carries a
    /// key of the index it belongs to and a checksum of its contents, and a missing, stale, truncated or damaged file
    /// is ignored and rebuilt; a read-only folder means it is not written. It is about as big as the table the index
    /// omitted. Default false: nothing extra is written.
    /// </summary>
    public bool PersistLazySymSpell { get; init; }

    /// <summary>
    /// Build option. When true each document's body is stored Deflate-compressed (about 13% smaller index on
    /// abstracts); the text is decompressed when a hit is displayed. Everything else, including every score, is
    /// unchanged. Default false.
    /// </summary>
    public bool CompressStoredText { get; init; }

    /// <summary>
    /// Build option. When true, full posting blocks (128 documents) store document ids and term frequencies bit-packed
    /// instead of as varints (format v5): faster to decode, every result and score unchanged. Builds before S16b cannot
    /// open such an index (they report an unsupported version). Default true since S16c (owner decision 2026-12-06);
    /// set false to write the v4 format that older builds can read.
    /// </summary>
    public bool BitpackPostings { get; init; } = true;

    /// <summary>
    /// Build option. When true, every posting block of 16 or more documents also stores where each document's positions
    /// end (format v6), so phrase and proximity checks read one document's positions without walking the others before
    /// it. Every result and score is unchanged; the index grows by the tables. Builds before S18b cannot open such an
    /// index (they report an unsupported version). Default true since S18c (owner decision 2026-12-07); set false to
    /// write v5 (or v4 with BitpackPostings = false) for older builds.
    /// </summary>
    public bool PositionTable { get; init; } = true;

    /// <summary>
    /// Build option. When true, each segment also stores a columnar metadata index (format v7): one dictionary-coded
    /// column
    /// per metadata key and for the kind. Filters (<see cref="SearchScope.Filters"/>, <see cref="SearchScope.Where"/>)
    /// then become a
    /// document bit set before scoring, facets and sorting read the columns instead of decoding stored documents, and
    /// Block-Max WAND skipping stays on for filtered queries. Every result is the same as without it. Builds before S20
    /// cannot open such an index (they report an unsupported version). Default false.
    /// </summary>
    public bool IndexMetadata { get; init; }

    /// <summary>
    /// Build option. When true and the index has vectors, each segment also stores a 1-bit sign code of every vector
    /// (format v8:
    /// <c>dimensions / 8</c> bytes per document) for <see cref="BinaryPrefilter"/>. Builds before S22 cannot open such
    /// an index.
    /// Default false.
    /// </summary>
    public bool BinaryVectors { get; init; }

    /// <summary>
    /// Query option. When true, a vector scan of a segment that has the 1-bit codes (<see cref="BinaryVectors"/>) and
    /// at least
    /// <see cref="BinaryPrefilterMinDocs"/> documents first picks the <see cref="BinaryOversample"/> times the wanted
    /// hits
    /// with the smallest Hamming distance (a popcount per 64 dimensions), then rescoring just those exactly with the
    /// Int8 dot product.
    /// Used by <c>SearchByVector</c>, <c>SearchSimilar</c> and the semantic half of hybrid search. Default false: every
    /// scan is exact.
    /// </summary>
    public bool BinaryPrefilter { get; init; }

    /// <summary>Query option: candidates kept by the 1-bit scan, as a multiple of the hits wanted (at least 128 in
    /// all). Default 20.</summary>
    public int BinaryOversample { get; init; } = 20;

    /// <summary>Query option: segments with fewer documents are always scanned exactly. Default 8,192.</summary>
    public int BinaryPrefilterMinDocs { get; init; } = 8192;

    /// <summary>
    /// Query option for search-as-you-type. When true, the last word of the query, if the query does not end in white
    /// space and
    /// the word is plain text of at least two letters or digits (not an operator, a quoted phrase, a field scope or a
    /// <c>prefix*</c>),
    /// also matches every word that starts with it (up to 24 words, like a <c>prefix*</c> wildcard, weight 0.9), and,
    /// when nothing starts with
    /// it, the words that start with it minus one letter (one wrong or extra letter, typo weight). The word still
    /// matches itself as
    /// before (with its typo corrections). Queries that do not qualify, and every query with this off, are searched as
    /// before. Default false.
    /// </summary>
    public bool PrefixLastToken { get; init; }

    /// <summary>
    /// Query option. When set, every hit also carries <see cref="SearchHit.Highlights"/> and <see
    /// cref="SearchHit.HighlightedSnippet"/>
    /// (computed on first read, like the snippet); <see cref="SearchHit.Snippet"/> itself never changes. Default null
    /// (off).
    /// </summary>
    public HighlightOptions? Highlight { get; init; }

    /// <summary>
    /// Query option for servers that answer many queries at once (<c>a server</c>). When true, a
    /// search of a store runs all its segments one after the other on the calling thread instead of fanning them out
    /// over the
    /// thread pool, and a segment's own parallel scans (hybrid ranges, vector scans) run on that thread too. Results
    /// are identical;
    /// one query uses less CPU in all and takes longer, so concurrent queries share the cores better. Default false:
    /// the fan-out
    /// as before.
    /// </summary>
    public bool SingleThreadSearch { get; init; }

    public ISearchDomainPack DomainPack { get; init; } = EmptyDomainPack.Instance;

    public static SearchOptions Mode(string mode, ISearchDomainPack? domainPack = null)
    {
        var pack = domainPack ?? EmptyDomainPack.Instance;
        return mode switch
        {
            "full" => new() { DomainPack = pack },
            "typos" => new() { ConceptWeight = 0, GlossaryDocs = false, DomainPack = pack },
            "synonyms" => new() { Typos = false, ConceptWeight = 0, GlossaryDocs = false, DomainPack = pack },
            "bm25f" => new()
            {
                Typos = false,
                Synonyms = false,
                ConceptWeight = 0,
                GlossaryDocs = false,
                DomainPack = pack
            },
            "bm25" => new()
            {
                Normalize = false,
                Fields = false,
                Typos = false,
                Synonyms = false,
                Exact = false,
                TitleWeight = 1.0,
                K1 = 1.2,
                TitleB = 0.75,
                ConceptWeight = 0,
                GlossaryDocs = false,
                DomainPack = pack,
            },
            "grep" => new() { Substring = true, GlossaryDocs = false, DomainPack = pack },
            _ => throw new ArgumentException(
                $"Unknown search mode '{mode}'. Use full, typos, synonyms, bm25f, bm25 or grep.", nameof(mode)),
        };
    }
}
