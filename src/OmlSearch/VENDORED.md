# OmlSearch, vendored

Source: the user's engine, C:\Users\user\Desktop\ForOmlCli\search at HEAD b3ab556 (src\OmlSearch and src\OmlSearch.Adapters.OutSystems).
Port guide: ForOmlCli\search\PORTING.md.

Differences from the source (everything else is byte for byte the same; checked with diff --strip-trailing-cr):

- `OmlSearch.csproj` and `OmlSearch.Adapters.OutSystems.csproj`: net10.0 only (the source multi-targets net10.0 and net11.0), the shared
  properties of the source's Directory.Build.props inlined, no `InternalsVisibleTo` for the test and bench projects (not vendored).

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

Not vendored: tests, bench, the standalone CLI, Model2Vec models. Hybrid search runs only when the bundled Model2Vec model loads (SemanticModel, `search.semantic`: off, gated (the default: only a weak words-only result is searched again by words and meaning) or on).

Since f35a3bf (items 39 and 43, e2bc79d and 6a59c70, docs b3ab556): IncrementalSearchStore.BulkUpsert writes one segment and a size-tiered
merge keeps at most MaxSegmentsBeforeMerge (4) segments; the top-10 no longer drifts between a grown and a rebuilt index (heap ties break by
document id, the proximity boost looks at the top N). oml does not use IncrementalSearchStore (its indexes are one OML2 segment built by
SegmentSearchIndex.Build or ParallelSegmentBuilder.BuildToFile: the library file is one segment by construction), so only the ranking part
reaches oml: on tests/search-bench.json 7 of 385 queries move rank or weak flag (ranks 4 to 10, one weak flag).
