# OmlMemory, vendored

Source: the user's memory engine, C:\Users\user\Desktop\ForOmlCli\memory at commit 92945a5 (2026-12-07, deliberately not the repo's HEAD 59cd5fc; a plain `git archive` of src\OmlMemory and src\OmlMemory.Adapters.OutSystems; builds against OmlSearch 96d0c91). Since 6af6af4: the learned reranker (`RerankWeights.cs`, 16,009 bytes: integer boosted trees trained on LoCoMo, CC BY-NC 4.0, and LongMemEval, MIT; listed in the source's THIRDPARTY.md, which is not vendored) with `MemoryOptions.Rerank` now `bool?` (null = auto: on only when more than half of the live records are of kind `episode`, what a chat import writes; oml writes no `episode`, see src\Memory\MemoryFormat.Kinds, so it stays off in every oml store); an unreadable search folder (a later index format or a damaged segment) is rebuilt from the WAL by the engine itself; new segments are index format v6 (oml 2.5.0 and older cannot open them: oml's `MemoryStore.Use` catches the InvalidDataException and rebuilds); many engine speedups with the same results; opt-in options oml does not set (`ChatContext`, `QueryFocus`, `ExplainRecall`). Earlier base 6af6af4 (b537f44: contradiction negations and antonyms in Georgian, Greek, Russian, Chinese, Japanese and Korean; library otherwise as fdde996) (src\OmlMemory and src\OmlMemory.Adapters.OutSystems; builds against OmlSearch 75582ff): memory matching (scoped recall, weak flag, near-duplicates, traps, override and contradiction tokens) uses OmlSearch's script-aware analysis (Georgian, CJK, Greek; English identical); new opt-in options ExtractedKeysLexicalOnly and ExpandViaEntities, off by default. Earlier base c671342:
2d8b76f plus claim-sized contradiction overrides in the lexical detector (4a0e88d; oml plugs in its own detector, so it does not apply here), time-aware recall (MemoryOptions.TimeAware), ExtractAtAdd and IndexFacts, all off by default, Add's optional timestampUtc, a one-time re-index on first open. Before that: 684c058 plus noncharacters and lone surrogates replaced by U+FFFD on write (they crashed the embedder's normalizer) and Fusion pinned to RRF
in MemoryOptions and the OutSystems options (the ranking memory's quality suite was tuned on).
Port guide: ForOmlCli\memory\PORTING.md. It needs OmlSearch (src\OmlSearch, 96d0c91).

Differences from the source (everything else is byte for byte the same; checked with diff --strip-trailing-cr):

- `OmlMemory.csproj` and `OmlMemory.Adapters.OutSystems.csproj`: net10.0 only, the shared properties inlined, the reference to the search engine
  points at src\OmlSearch, no `InternalsVisibleTo` for the test and bench projects (not vendored). oml needs no `InternalsVisibleTo` of its own
  any more: the legacy import is `OmlMemoryEngine.ImportLegacy`.
- `Engine\RerankWeights.cs` is NOT vendored (owner's decision, 2026-12-07: its weights are trained partly on LoCoMo, CC BY-NC 4.0, which
  oml does not ship). oml's `OmlSide\RerankWeights.cs` gives the same type with empty data, so `RerankModel.Embedded` is null and the
  learned reranker never runs (auto mode would only ask for it on a store that is mostly `episode` records, which oml never writes). On the
  next re-vendor, delete `Engine\RerankWeights.cs` from the fresh copy again.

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

Checked at 92945a5 (probe: `oml memory recall`, 154 questions over copies of 6 stores, 12 to 140 records, each build with its own usage log; the recall also depends on the usage log): updating OmlSearch alone changes nothing (154 of 154 identical); updating OmlMemory too changes the hits of 54 of them in 3 stores. The cause is the engine's stricter contradiction check (9ee2ce7, 4386530): oml's `MemoryCommand.Learned` hides an older record when `LexicalContradictionDetector.Classify` says a newer hit contradicts it, and records that were hidden for no reason (for example "phase2 latency swings 2x" folded 3 unrelated records into its `overrides`) now show. Rank and hits of the rest are unchanged. `oml memory pack`, `dream` and `handoff` use the same check.

Merge verdict (2.4.0, measured on 684c058 against the 2.2.2 store, per command): recall within a module within 4 ms at
1k-10k records and 55 ms faster at 50k; add 33-79 ms faster; blind recall .956. (The a448f79 port was slower; 684c058's
seal and oml's lazy scan closed the gap.)
