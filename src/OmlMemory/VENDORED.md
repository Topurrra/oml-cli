# OmlMemory, vendored

Source: the user's memory engine, C:\Users\user\Desktop\ForOmlCli\memory at HEAD 9a5ab5c (src\OmlMemory and src\OmlMemory.Adapters.OutSystems).
Port guide: ForOmlCli\memory\PORTING.md. It needs OmlSearch (src\OmlSearch, b3ab556).

Differences from the source (everything else is byte for byte the same; checked with diff --strip-trailing-cr):

- `OmlMemory.csproj` and `OmlMemory.Adapters.OutSystems.csproj`: net10.0 only, the shared properties inlined, the reference to the search engine
  points at src\OmlSearch, no `InternalsVisibleTo` for the test and bench projects (not vendored). oml needs no `InternalsVisibleTo` of its own
  any more: the legacy import is `OmlMemoryEngine.ImportLegacy`.

What oml does around it (src\Memory): oml's secret rules and contradiction classifier replace the engine's through its two interfaces
(`OmlRedactionProvider`, `OmlContradictionDetector`); `MemoryOptions.SearchOptions.ParseOperators` is false (a question is words); the engine is
opened by one process at a time per folder (`.lock`); the search index is rebuilt when it cannot be read. The legacy import runs in a folder of its
own and moves memory.wal into place whole (ImportLegacy writes where it is told).
Workarounds of the a448f79 port that 0542c4d makes unnecessary, removed: dropping memory.snap and the index when oml's own scan finds a bad record
(38: open verifies the chain head, a tampered record is not trusted) and the tombstones oml appended after the last record that read (42: ImportLegacy
fills those places, atomically). memory-check's tamper and import cases (a lost last record included) pass without them.
Recall no longer scans memory.wal when `memory.seal` (length and write time left by oml's last command) matches the file: the engine's open check trusts
the part of the file before its snapshot when the file only grew (an in-place edit of an earlier record was not seen, and the record was returned: engine
finding, to report). A file that does not match is scanned whole and what the engine returns is kept only if the scan holds it intact and live.
Still oml's own: the full scan of memory.wal in doctor, show, list, history, pack, graph, handoff, traps, dream and the replaced/superseded views, and in recall on an unsealed file.
Not vendored: tests, bench, the standalone CLI, `OutSystemsRedactionProvider` is compiled but not used (oml's own rules are).

Merge verdict (2.4.0 work, measured): see the commit message. Not ready: recall --module is slower than the 2.2.2 store from 3,000 records, and blind MRR is lower.
