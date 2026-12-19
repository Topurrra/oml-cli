# OmlMemory

A persistent memory store for notes about past work: a hash-chained write-ahead log (`memory.wal`), a snapshot and an
entity graph as caches, and a search index (OmlSearch) kept in step with the records.

The store supports adding and retracting records, recall by question (lexical, optionally hybrid with an embedder), scoped recall,
contradiction and near-duplicate detection when a record is added, supersede overrides, consolidation, context
compression, an entity graph, secret redaction, and import of the older 850-byte log (`memory.log`).

Public entry points:

- `OmlMemoryEngine.Open`, `Add`, `Retract`, `Recall`, `List`, `GraphNeighbors`, `Consolidate`, `ImportLegacy`.
- `MemoryWalStore`: the log, its seal, scan and repair of a torn tail.
- `MemoryOptions`, `MemoryRecord`, `MemoryHit`, `MemoryRecallResult`.
- `LexicalContradictionDetector`: also used directly by `oml memory recall` and `dream`.
- `IRedactionProvider`: oml plugs in its own secret redactor.

What oml uses it for: `oml memory` (add, recall, list, dream, bench) and the hooks that write and read memory.
The OutSystems options and redaction provider live in `OmlMemory.Adapters.OutSystems`.

Files: the WAL header, frames and seal are format-compatible with earlier oml builds in both directions; the search
folder under `memory/search` is derived data and is rebuilt when it cannot be read.

Tested through `tests/memory-check.ps1`, `tests/evolve-check.ps1`, `tests/hooks-check.ps1`, and the record-level bench
`oml memory --bench`.

## Packing records

`MemoryContextCompressor` ranks hits by relevance and diversity. Similarity alone cannot merge citations. Different sources, reasons, validity periods, numeric limits or negations can change the meaning of a record. The estimator counts each complete line and heading, including the trap section. The JSON envelope is outside the estimate.
