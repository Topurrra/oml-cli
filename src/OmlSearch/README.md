# OmlSearch

A full-text search engine for documents held in memory or in a memory-mapped index file (format `OML2`).

What it does: BM25F ranking with block-max WAND pruning, proximity, phrases, query operators, typo tolerance
(SymSpell), synonyms through a domain pack, script-aware analysis (CJK, Georgian, Greek), optional meaning search with
a Model2Vec embedder, metadata filters and facets, and an incremental multi-segment store.

Public entry points:

- `SegmentSearchIndex.Build`, `SegmentSearchIndex.OpenFile`, `ParallelSegmentBuilder.BuildToFile`: build and open one
  index segment.
- `IncrementalSearchStore`: a crash-safe store of segments with upsert, delete and merge. oml's memory engine uses it.
- `SearchOptions`, `SearchDocument`, `SearchHit`, `SearchResult`: the data types of a search.
- `TextAnalyzer`, `ScriptText`, `Model2VecEmbedder`, `ISearchDomainPack`, `HybridFusion`.

What oml uses it for: the docs search (`oml doc`), the library search, `oml find --text`, and the memory store's recall.
The OutSystems vocabulary lives in `OmlSearch.Adapters.OutSystems`.

Index format: oml writes format v6 and reads v2 to v9. A v9 index (written with `StoreSymSpellTable = false`) is
refused by older oml builds, whose caches then rebuild it. Typo tables built on first use are written to a `.sym` file
next to the index only when `PersistLazySymSpell` is true (off by default).

Tested through `tests/search-check.ps1`, `tests/library-check.ps1`, `tests/doc-read-check.ps1` and the 380-query
benchmark `oml doc --search-bench tests/search-bench.json`.
