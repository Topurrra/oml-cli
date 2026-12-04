# OmlMemory, vendored

Source: the user's memory engine, C:\Users\user\Desktop\ForOmlCli\memory at HEAD a448f79 (src\OmlMemory and src\OmlMemory.Adapters.OutSystems).
Port guide: ForOmlCli\memory\PORTING.md. It needs OmlSearch (src\OmlSearch, f35a3bf).

Differences from the source (everything else is byte for byte the same; checked with diff --strip-trailing-cr):

- `OmlMemory.csproj` and `OmlMemory.Adapters.OutSystems.csproj`: net10.0 only, the shared properties inlined, the reference to the search engine
  points at src\OmlSearch, no `InternalsVisibleTo` for the test and bench projects (not vendored). oml needs no `InternalsVisibleTo` of its own
  any more: the legacy import is `OmlMemoryEngine.ImportLegacy`.

What oml does around it (src\Memory): oml's secret rules and contradiction classifier replace the engine's through its two interfaces
(`OmlRedactionProvider`, `OmlContradictionDetector`); `MemoryOptions.SearchOptions.ParseOperators` is false (a question is words); the engine is
opened by one process at a time per folder (`.lock`); the search index is rebuilt when it cannot be read. The legacy import runs in a folder of its
own and moves memory.wal into place whole (ImportLegacy writes where it is told), and oml appends tombstones for places after the last record that
read (ImportLegacy only fills gaps between records). No merge of index segments any more: the engine scores them with the statistics of the whole store.
Not vendored: tests, bench, the standalone CLI, `OutSystemsRedactionProvider` is compiled but not used (oml's own rules are).

Merge verdict (2.4.0 work, measured): see the commit message of the re-vendor. Not ready: scoped recall and add are slower than the 2.2.2 store at 3,000
records and up, and blind MRR is lower.
