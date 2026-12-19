# OmlSearch

A full-text search engine for documents held in memory or in a memory-mapped index file (format `OML2`).

The engine uses BM25F ranking with block-max WAND pruning, proximity, phrases, query operators, typo tolerance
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

Index format: oml writes format v6 and reads v2 to v6. The typo table is stored in the index.

Tested through `tests/search-check.ps1`, `tests/library-check.ps1`, `tests/doc-read-check.ps1` and the search
benchmark `oml doc --search-bench tests/search-bench.json`.

## Scoring

`TermCursor` reads term frequencies from postings. For multiple matches in the same document, the scorer shares title, key and body length normalization across terms. Keep the original addition order when changing the scan. Even a small rounding difference can change a tie.
