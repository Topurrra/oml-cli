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
    /// Time-aware recall: a query that names a window of days or asks for the latest or first record reorders its
    /// candidates by each record's own timestamp and the dates its text mentions (found on the first such query).
    /// Off by default so library hosts keep the old ranking; the omlmemory CLI turns it on.
    /// </summary>
    public bool TimeAware { get; init; }
    /// <summary>Score multiplier for a candidate whose timestamp falls inside the query's window.</summary>
    public double TimeWindowBoost { get; init; } = 1.3;
    /// <summary>Score multiplier for a candidate outside the window whose text mentions a day inside it.</summary>
    public double TimeMentionBoost { get; init; } = 1.1;
    /// <summary>Score multiplier for a candidate with no day inside the window.</summary>
    public double TimeWindowPenalty { get; init; } = 0.9;
    /// <summary>Largest extra multiplier (0.1 = 10 percent) the newest (or oldest) candidate gets over the other
    /// end.</summary>
    public double TimeRecencyStrength { get; init; } = 0.1;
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
    /// <summary>
    /// A request for advice ("can you recommend ...", "any tips for ...?") searches with its focus words only (see
    /// <c>QueryFocus</c>): the question and request frame is dropped before the index is searched, so the request
    /// matches the speaker's own statements rather than other requests and advice replies. Other queries are
    /// untouched (global recall only). Off by default so library hosts keep the old ranking: the measured gain is
    /// small (RESULTS.md, M9).
    /// </summary>
    public bool QueryFocus { get; init; }
    /// <summary>
    /// Chat-transcript recall (global recall only): records written as "Speaker: text", one per turn, added in order
    /// with one timestamp per conversation session. Three small levers act on the candidates: turns whose speaker the
    /// query names score <see cref="ChatSpeakerBoost"/> times higher; turns of a session that holds many strong
    /// candidates score up to <see cref="ChatSessionBoost"/> higher; and the next turn of each of the best
    /// <see cref="ChatNeighbourSeeds"/>
    /// hits (the reply) joins at <see cref="ChatNeighbourWeight"/> of that hit's score. Off by default so library hosts
    /// keep the old ranking: neighbours are the records added right after with the same timestamp and kind, which means
    /// nothing in a store of unrelated notes (see RESULTS.md, M10).
    /// </summary>
    public bool ChatContext { get; init; }
    /// <summary>With <see cref="ChatContext"/>: score multiplier of a turn whose speaker the query names. Alone this
    /// lifts multi-hop and costs adversarial questions (their evidence is the other speaker's turn); the neighbour
    /// pays that back.</summary>
    public double ChatSpeakerBoost { get; init; } = 1.2;
    /// <summary>With <see cref="ChatContext"/>: largest extra multiplier (0.1 = 10 percent) for the session whose
    /// candidates add up to the most score, scaled down for the others.</summary>
    public double ChatSessionBoost { get; init; } = 0.1;
    /// <summary>With <see cref="ChatContext"/>: score of the next turn, relative to the hit it follows.</summary>
    public double ChatNeighbourWeight { get; init; } = 0.75;
    /// <summary>With <see cref="ChatContext"/>: how many of the best hits pull in their next turn.</summary>
    public int ChatNeighbourSeeds { get; init; } = 5;
    /// <summary>
    /// Learned reranker (M15, auto since M18; set false for the old ranking). A global recall fetches up to 120
    /// candidates, adds the next turn of the 5 best, scores each with
    /// a small boosted-tree model over cheap features (fused rank and score, own BM25, query coverage, cosine, names,
    /// session, neighbours,
    /// age) and returns them in the model's order. Replaces <see cref="ChatContext"/> when both are set.
    /// Tri-state (M18): null (the default) is auto, on only for a chat-shaped store (more than half of the live
    /// records are of kind
    /// "episode", the kind a chat import writes; agent notes are fact, decision, trap and so on); true always; false
    /// never (the old ranking).
    /// </summary>
    public bool? Rerank { get; init; }
    /// <summary>Tests and training: weights to use instead of the embedded ones; an empty array keeps the fused scores
    /// (features only).</summary>
    public byte[]? RerankModel { get; init; }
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
    /// Preference-aware recall (Phase 4, experimental): a preference-shaped question ("what does X prefer",
    /// "my favorite ...") softly boosts records of kind "pref" and records whose text states a preference.
    /// Off by default until measured on the public preference splits; the CLI opt-in is <c>--pref</c>.
    /// </summary>
    public bool PreferenceAware { get; init; }
    /// <summary>With <see cref="PreferenceAware"/>: score multiplier for records of kind "pref".</summary>
    public double PrefKindBoost { get; init; } = 1.25;
    /// <summary>With <see cref="PreferenceAware"/>: score multiplier for records whose text states a
    /// preference.</summary>
    public double PrefTextBoost { get; init; } = 1.15;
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
    /// <summary>
    /// Subject check on chat stores: a question that names one speaker ("What did Caroline realize after her charity
    /// race?") whose best matching turns belong to the other speaker sets <see cref="Models.MemoryRecallResult.Weak"/>,
    /// because the store most likely holds that event under someone else's name. Tri-state like <see cref="Rerank"/>:
    /// null (the default) is on for a chat-shaped store only, true always, false never. It only adds to the weak flag;
    /// the hits and their order do not change. Measured on LoCoMo (RESULTS.md, M19).
    /// </summary>
    public bool? SubjectCheck { get; init; }
    /// <summary>
    /// Answer-type boost (global recall): a question that asks for a name (who, where, which, "what books ...") scores
    /// the best candidates whose text names some other entity (a capitalised span or a quoted title, not a speaker and
    /// not
    /// a name the question already holds) this fraction higher (0.4 = 40 percent). 0 (the default) is off: the measured
    /// gain is small (RESULTS.md, M19).
    /// </summary>
    public double AnswerTypeBoost { get; init; }
}
