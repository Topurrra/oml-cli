# OmlMemory, vendored

Source: the user's memory engine, C:\Users\user\Desktop\ForOmlCli\memory at HEAD 6af6af4 (b537f44: contradiction negations and antonyms in Georgian, Greek, Russian, Chinese, Japanese and Korean; library otherwise as fdde996) (src\OmlMemory and src\OmlMemory.Adapters.OutSystems; builds against OmlSearch 75582ff): memory matching (scoped recall, weak flag, near-duplicates, traps, override and contradiction tokens) uses OmlSearch's script-aware analysis (Georgian, CJK, Greek; English identical); new opt-in options ExtractedKeysLexicalOnly and ExpandViaEntities, off by default. Earlier base c671342:
2d8b76f plus claim-sized contradiction overrides in the lexical detector (4a0e88d; oml plugs in its own detector, so it does not apply here), time-aware recall (MemoryOptions.TimeAware), ExtractAtAdd and IndexFacts, all off by default, Add's optional timestampUtc, a one-time re-index on first open. Before that: 684c058 plus noncharacters and lone surrogates replaced by U+FFFD on write (they crashed the embedder's normalizer) and Fusion pinned to RRF
in MemoryOptions and the OutSystems options (the ranking memory's quality suite was tuned on).
Port guide: ForOmlCli\memory\PORTING.md. It needs OmlSearch (src\OmlSearch, 75582ff).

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
memory.seal is the engine's (684c058, item 45: 64 bytes, magic OMLSEAL1, written under the WAL lock after each of its own writes; a grown file is
trusted only when length, write time, last frame offset and hash match it, else a full verified scan). oml neither reads nor writes it, and its own seal
(a text file of the same name) is removed: an old text seal is read by the engine as missing, then replaced. recall and add rely on the engine's check alone.
Still oml's own: the full scan of memory.wal in doctor, show, list, history, pack, graph, handoff, traps, dream, the replaced/superseded views, retract and
add --supersedes (they need every record, the chain problems or the torn-tail report, which the engine's open does not return).
Not vendored: tests, bench, the standalone CLI, `OutSystemsRedactionProvider` is compiled but not used (oml's own rules are).

Merge verdict (2.4.0, measured on 684c058 against the 2.2.2 store, per command): recall within a module within 4 ms at
1k-10k records and 55 ms faster at 50k; add 33-79 ms faster; blind recall .956. (The a448f79 port was slower; 684c058's
seal and oml's lazy scan closed the gap.)
