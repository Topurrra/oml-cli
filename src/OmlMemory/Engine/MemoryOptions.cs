using OmlMemory.Contradiction;
using OmlMemory.Security;
using OmlSearch.Models;

namespace OmlMemory.Engine;

/// <summary>
/// Configuration and pluggable security, contradiction, and retrieval providers for an OmlMemory engine.
/// </summary>
public sealed record MemoryOptions
{
    public IRedactionProvider Redactor { get; init; } = DefaultSecretRedactor.Instance;
    /// <summary>
    /// What Add/Retract/Consolidate do when the redactor finds a secret: refuse the write (the fail-closed default)
    /// or store it with the secret spans replaced by <c>[REDACTED:kind]</c> markers (see <see cref="SecretMode"/>).
    /// </summary>
    public SecretMode SecretMode { get; init; } = SecretMode.Refuse;
    public IContradictionDetector ContradictionDetector { get; init; } = LexicalContradictionDetector.Instance;
    /// <summary>
    /// Search options. Fusion is pinned to RRF, the ranking the memory quality suite was tuned on; OmlSearch's own
    /// default became Linear in S3, which measured no better on memory's non-blind splits (see RESULTS.md, M1 step 0).
    /// </summary>
    public SearchOptions SearchOptions { get; init; } = new() { Fusion = HybridFusion.Rrf };
    public int AutoFlushThreshold { get; init; } = 512;
    public double SemanticStrongThreshold { get; init; } = 0.38;
    /// <summary>Hybrid weak check: top-hit lexical coverage at or above this (but above 0) counts as lexical
    /// agreement.</summary>
    public double LexicalAgreementFloor { get; init; } = 0.25;
    /// <summary>Hybrid weak check: extra cosine required when the top hit shares a few query terms but under
    /// <see cref="LexicalAgreementFloor"/> of them.</summary>
    public double LexicalDisagreementMargin { get; init; } = 0.15;
    /// <summary>
    /// Index the date tokens (relative dates resolved against the record's own timestamp) found in each record's text
    /// as extra search keys. Derived from the text, never stored: stores written without it open as before, and a
    /// store indexed under another setting is re-indexed once. Off by default: measured on LongMemEval-S it gained
    /// nothing for BM25 and cost 4 to 5 points of turn Recall@5 with a hybrid model (the tokens enter the embedded
    /// text).
    /// </summary>
    public bool ExtractAtAdd { get; init; }
    /// <summary>With <see cref="ExtractAtAdd"/>: whether the extracted entities (capitalised spans, quoted names, code
    /// identifiers, e-mail addresses, URL hosts) go into the keys too. Measured neutral to slightly
    /// negative.</summary>
    public bool IndexEntities { get; init; }
    /// <summary>With <see cref="ExtractAtAdd"/>: index the extracted keys for BM25 only
    /// (<see cref="SearchDocument.LexicalKeys"/>), so they never enter the embedded text.</summary>
    public bool ExtractedKeysLexicalOnly { get; init; }
    /// <summary>
    /// Also index every record of at least <see cref="FactMinChars"/> characters as atomic facts (sentence groups) that
    /// point back at the record. Costs index size and ingest time; off by default.
    /// </summary>
    public bool IndexFacts { get; init; }
    public int FactMinChars { get; init; } = 600;
    /// <summary>
    /// Query expansion along entity links: for a query that names no known entity, the entities of the best direct hits
    /// seed the entity graph and the records it reaches join the result below the best direct hit. Off by default so
    /// library hosts keep the old ranking; the omlmemory CLI decides (see RESULTS.md, M4).
    /// </summary>
    public bool ExpandViaEntities { get; init; }
    /// <summary>How many of the best direct hits seed the expansion.</summary>
    public int ExpansionSeeds { get; init; } = 2;
    /// <summary>Score of an expanded record relative to the best direct hit (times its graph activation, 0 to
    /// 1).</summary>
    public double ExpansionWeight { get; init; } = 0.5;
    /// <summary>Most records one query can add through the expansion.</summary>
    public int ExpansionMax { get; init; } = 3;
    public bool FlushOnDispose { get; init; } = true;
    public bool FastContradictionCheck { get; init; } = true;
    public bool EnableGraphRecall { get; init; } = true;
    /// <summary>
    /// The graph co-activation boost of a record that also matched the query's words is at most this fraction of its
    /// own direct (lexical) score (0.05 = up to 5 percent): a tie-breaker between comparable direct matches, never a
    /// way for a weaker match to overtake a clearly stronger one. Records found only through the graph, and the
    /// explicit trap
    /// intent of a query, are not limited by it. A negative value turns the limit off.
    /// </summary>
    public double GraphBoostCap { get; init; } = 0.05;
    /// <summary>
    /// Evidence boost (Phase 6, experimental): a consolidated record (one carrying evidence seqs) scores up to
    /// <see cref="EvidenceBoostCap"/> higher, scaled by log2 of its proof count, so a merge backed by many sources
    /// outranks a comparable single record. 0 (the default) is off until measured.
    /// </summary>
    public double EvidenceBoost { get; init; }
    /// <summary>Largest extra fraction (0.15 = 15 percent) the evidence boost may add.</summary>
    public double EvidenceBoostCap { get; init; } = 0.15;
    /// <summary>
    /// Deterministic entity aliasing (experimental): query tokens and graph lookups also match known entities under
    /// case/separator folding ("order_submitter", "order-submitter" and "OrderSubmitter" name the same node).
    /// Off by default until measured on the graph benches; the CLI opt-in is <c>--aliases</c> (recall, graph).
    /// </summary>
    public bool EntityAliases { get; init; }
}
