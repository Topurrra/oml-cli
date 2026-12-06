# OmlSearch, vendored

Source: the user's engine, C:\Users\user\Desktop\ForOmlCli\search at commit 96d0c91 (2026-12-07; src\OmlSearch and src\OmlSearch.Adapters.OutSystems; a plain `git archive` of both folders). Since 75582ff: index format v6 (position tables) is the default (`SearchOptions.PositionTable = true`; v5 bitpacking was already the default), faster cursors and candidate lists (results identical per the source's golden), a new `Rerank` folder (the cross-encoder reranker, unused by oml), `Model2VecEmbedder.TokenizeIds` and `EmbedTokenIds` (additive, for OmlMemory's rerank). **Index files written by this build are v6: oml 2.5.0 and older cannot open them ("Unsupported OML2 index version 6", an InvalidDataException; every oml cache catches it and rebuilds). Write older formats with `PositionTable = false` (v5) and `BitpackPostings = false` (v4).** Earlier base 75582ff (= 1c8e1d9 plus HfTokenizer 30aac7b plus `SearchOptions.Analyzer` public and `SearchDocument.LexicalKeys`, unused by oml: index bytes unchanged; the Semantic\Model2Vec\HfTokenizer.cs line below is now part of the source). Earlier base:
0090959 plus f06ea83 (the one-argument `TextAnalyzer.Stem` overload kept, so `.Select(TextAnalyzer.Stem)` in OmlMemory compiles) and
1c8e1d9 (`OutSystemsDomainPack.WithConcepts` / `WithoutConcepts`), plus `Semantic/Model2Vec/HfTokenizer.cs` from 30aac7b (88fa9d6's fix with a vectorised pre-check, so clean text costs nothing: noncharacters
and lone surrogates become U+FFFD before normalizing: one U+FFFE in a document used to fail the whole embedding index build).
Port guide: ForOmlCli\search\PORTING.md.

Differences from the source (everything else is byte for byte the same; checked with diff --strip-trailing-cr):

- `OmlSearch.csproj` and `OmlSearch.Adapters.OutSystems.csproj`: net10.0 only (the source multi-targets net10.0 and net11.0), the shared
  properties of the source's Directory.Build.props inlined, no `InternalsVisibleTo` for the test and bench projects (not vendored).
  `OmlSearch.csproj` also has `<NoWarn>$(NoWarn);CS0649</NoWarn>` since 96d0c91: the engine's legacy A/B switches (about 23 static fields, set only by
  its test and bench projects) would otherwise add 23 "never assigned" warnings to oml's build.

There is no local patch any more: oml's earlier SymSpell-build patch (parallel delete hashes, one sort) is upstream since f35a3bf (feedback
item 23, byte-identical output).

What oml uses of the 3 fixes of f35a3bf (feedback items 24 to 26):

- `SearchOptions.ParseOperators = false`: every options object oml searches with (`SearchText.WordsOnly`, Search.cs and the options of
  DocSearch, SearchCache, ModuleSearch, memory recall). Replaces oml's `SearchText.Plain` query rewriting.
- `SegmentSearchIndex.AnalyzeQuery` (the same analyzed query `SearchResult.Analyzed` carries): `oml doc --search-terms` and the
  snippet words of `oml find --text`. Replaces oml's rebuilt `SearchText.QueryTerms`, which ignored the engine's idf gate on synonyms
  (a very common word such as "list" gets no synonyms) and so listed terms the engine does not search.
- Global statistics across segments: for the memory store (the segments of an incremental store score as one).
- Kept in oml: `SearchVocabulary.Merges` (`oml doc --search-stems`): the stemmer's merges across a whole corpus are not part of the analyzed query.

Since 0090959 (re-vendor of b3ab556 to 0090959): the engine's hybrid fusion default is now Linear, its default model blink-8M, and the query
syntax (`+required`, `title:`, `body:`, `keys:`) is on by default. oml keeps its ranking exactly: `SemanticModel.Fusion` pins
`Fusion = HybridFusion.Rrf` in every options object that sets an Embedder (SearchCache, library, bench; OML_SEARCH_FUSION=linear is a
maintainer-bench switch), `ParseOperators = false` stays on every options object, and the bundled model stays potion-base-8M. Checked:
`oml doc --search-bench tests/search-bench.json --mode full|gated|hybrid` gives the same rank, weak flag and scores for all 380 queries as the
exe built before the re-vendor. Index format v4 (older indexes open; oml's caches rebuild when the key changes).

The OutSystems pack of 0090959 has a new concept, "LifeTime" (target troubleshooting#lifetime), for which oml's docs have no heading: inert, but
`oml doc --search-verify` rejects it, and adding the heading moves 5 benchmark queries. oml's searches use `OmlDomainPack.Instance`
(src/Core/OmlDomainPack.cs) = `OutSystemsDomainPack.Instance.WithoutConcepts("LifeTime")` (the pack's own API since 1c8e1d9; before that oml
wrapped the pack). Search-verify: 713 entries, as before.

Measured on tests/search-bench.json (the engine's new defaults against oml's: gated, potion, Rrf): no combination of {potion, blink} x {Rrf, Linear}
x {gated, on} passed oml's rule (blind4 top1/top3/MRR all at least today's, no other set's MRR down by more than 0.01, unanswerable weak flags
not worse), so the default stays gated + potion + Rrf. Linear fusion and the blink-8M model are not bundled. Georgian: doc, library and
`--in` searches get the engine's script analysis automatically (English results are byte-identical: search-check); `oml memory`
recall, add and the contradiction warning get it too since OmlMemory fdde996 (its matching, and its LexicalContradictionDetector, use this engine's analyzer).

Not vendored: tests, bench, the standalone CLI, Model2Vec models. Hybrid search runs only when the bundled Model2Vec model loads (SemanticModel, `search.semantic`: off, gated (the default: only a weak words-only result is searched again by words and meaning) or on).

Since f35a3bf (items 39 and 43, e2bc79d and 6a59c70, docs b3ab556): IncrementalSearchStore.BulkUpsert writes one segment and a size-tiered
merge keeps at most MaxSegmentsBeforeMerge (4) segments; the top-10 no longer drifts between a grown and a rebuilt index (heap ties break by
document id, the proximity boost looks at the top N). oml does not use IncrementalSearchStore (its indexes are one OML2 segment built by
SegmentSearchIndex.Build or ParallelSegmentBuilder.BuildToFile: the library file is one segment by construction), so only the ranking part
reaches oml: on tests/search-bench.json 7 of 385 queries move rank or weak flag (ranks 4 to 10, one weak flag).
