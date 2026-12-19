# Optimization progress

P0 through P5 engineering checks are complete for the 2.10.0 working tree on `optimization`. Distribution requires a clean-commit pass. The [agent harness proposals](agent-harness/implementation-plan.md) have a separate schedule.

## Set up a fresh checkout

Use Windows, PowerShell 7, the .NET 10 SDK and Service Studio 11. See [build instructions](../../CONTRIBUTING.md) for a custom Studio location. Code Mode also needs Python 3.9 or newer.

```powershell
git clone --branch optimization https://github.com/Topurrra/oml-cli.git
Set-Location ./oml-cli
git status --short --branch
dotnet build src/OmlCli.csproj -c Release
$oml = (Resolve-Path ./src/bin/Release/net10.0/oml.exe).Path
& $oml version
```

Use the built executable in tests so an older installation on PATH cannot mask a change. The parser, search, memory and Code Mode libraries build from this repository. No other source checkout is required.

## Completed work

| Phase | Behavior to preserve | Regression checks |
|---|---|---|
| ✅ P0 · Usage and learning | Serialize concurrent usage writes and rotation. Record the final MCP exit and UTF-8 reply size once. Exclude help from learning. Count overlapping time once. | [MCP](../../tests/mcp-check.ps1), [usage writer](../../tests/OmlCli.Tests/Shared/UsageLogWriterTests.cs), [session time](../../tests/OmlCli.Tests/Shared/UsageSessionTests.cs) |
| ✅ P1 · Dependencies | Keep timer targets in the correct module. Resolve duplicate module exports consistently. Match REST methods by API as well as name. | [Maps](../../tests/map-check.ps1), [impact reports](../../tests/impact-check.ps1) |
| ✅ P2 · Code Mode | Wait for active runs and report timeout or cancellation. Preserve Unicode in stored logs. Distinguish omitted results from saved nulls. | [Both hosts](../../tests/code-check.ps1), [C#](../../tests/CodeHostTests/UnitTests.cs), [Python](../../codemode/tests/test_oml_patches.py) |

The [engine tests](../../tests/OmlCli.Tests/Engines/EngineRegressionTests.cs) cover changes to memory packing, search, execution records and document conversion. Keep each engine independent of external source trees.

### Recheck the fixes

Run these from the repository root after building. The focused checks use an isolated test directory.

```powershell
./tests/mcp-check.ps1 -Oml $oml -Tmp $env:TEMP -UsageOnly
./tests/map-check.ps1 -Oml $oml -Tmp $env:TEMP -CachedOnly
./tests/impact-check.ps1 -Oml $oml -Tmp $env:TEMP
./tests/code-check.ps1 -Oml $oml -Tmp $env:TEMP -RuntimeOnly
dotnet run --project tests/CodeHostTests -c Release -- --unit
```

The Release build passed with Studio and Core. The map, impact, MCP, memory, evolve and Code Mode checks passed. MCP usage logging now respects a target project’s opt-out even when the server project allows logging. The Python daemon credential rotation case passed five times under load.

## P3 · Keep useful context within budget ✅

- [x] ✅ **B11** `SelectPath.Take` rejects blank selectors in either spelling. A missing alias by itself fails. A sparse projection still returns the fields it finds.
- [x] ✅ **B12 and OPT-3b** Count rendered headers, records and separators in memory context. Skip records that cannot fit. Keep the trust warning, citations and recovery instructions concise.
- [x] ✅ **B13** `ContextCommand.Fit` tries all lines before reserving space for recovery instructions. Check the complete estimate and one token on either side.
- [x] ✅ **B14** Saved selections retain their path in `next`. For `doc --search entity --select hits --out doc.json`, `out-check` reruns the suggestions for the count, first hit and projected fields. For projections that would change the meaning of a suffix, repeat the selection.
- [x] ✅ **OPT-3a** Both Code Mode hosts limit truncated preview shapes to two levels and eight keys per object. `code-check` covers selected subtrees, saved leaves and full retrieval. Explicit `shape()` keeps its defaults.
- [x] ✅ **OPT-3c** The footer groups runs of at least three consecutive IDs in either direction. `context-check` expands them and compares the order with `leftOut`. The fit calculation includes the rendered footer.
- [x] ✅ **OPT-3d** Shorten the shared MCP argument example. Keep the generated command lists, approval rules and recovery instructions.

### Measurements on Windows with Service Studio 11.55.101.65529

- With a 1 KB MCP limit, `doc --search entity --top 20` returned a 507-byte summary. A blank selector used to return 6,043 bytes. It now returns a 301-byte error.
- A 76-token context at a budget of 76 previously lost the map guidance and used 45 tokens. It now fits in full. With 12 consecutive omissions at a budget of 95, the estimate fell from 93 to 85 and the JSON from 534 to 504 UTF-8 bytes.
- For 64 records, 40 warmups and 300 calls to `Fit`, allocations per call fell from about 602 to 9 KB when all records fit and from 421 to 260 KB under a tight budget. Full-fit time fell from 425 to 8 µs. Tight-budget time varied from 379 to 453 µs against 451 µs before.
- With 12 keys per level, three levels, 80 ASCII characters per leaf and a 500-character preview, C# stdout fell from 32,041 to 2,801 bytes and Python from 32,045 to 2,805. Full replies stayed at 157,271 and 157,273 bytes. Shape generation alone took about 142 to 4 µs in C# and 422 to 16 µs in Python. C# allocated 339,216 bytes per shape before and 17,456 after.
- With JSON-RPC ID 1, `tools/list` fell from 4,106 to 3,521 bytes. Two agents, one per wording, chose the same tools for 18 prompts covering reads, writes and approvals. Both formed the filter for nonpublic blocks. This small check cannot predict every model's choices. The C# connector requested the list once in ten calls to a local test server. Other clients may cache differently.

## P4 · Profile existing operations ✅

- [x] ✅ **OPT-1a** Index exact callers once per map query, including uses outside flows.
- [x] ✅ **OPT-1b** Keep the first impact search broad and reuse the index for exact traversal.
- [x] ✅ **OPT-1c** Share parsed source documents between module brief and context references for one request. Preserve each reader’s ordering.
- [x] ✅ **OPT-2a** Select directly from the parsed MCP answer. Keep command errors, text and saved output handling.
- [x] ✅ **OPT-2b** Index filtered lists directly, parse aliases once and clone only nodes that need a new parent.
- [x] ✅ **OPT-2c** Reuse the context rendering buffer, skip duplicate log capture in the bridge and decode JSON from the existing stream buffer. Keep the stable sort.
- [x] ✅ **Scoped recall** Skip the sequence lookup table for direct lexical searches without graph expansion. Reuse the live list when no kind filter applies.
- [x] ✅ **Filtered hybrid search** Track the bounded semantic candidates and reuse the query’s lexical list after fusion.
- [x] ✅ **Diversity ranking** Update each remaining candidate’s maximum similarity only against the newest pick. Keep the original tie order.

### P4 measurements

These Windows Release comparisons use the local P3 build as the baseline. The fixtures are synthetic. Timings include process startup only for map brief and impact. Allocation figures are per operation, in decimal KB or MB. Peak working set refers to the process.

| Operation | Before | After | Allocation before → after |
|---|---:|---:|---:|
| Map brief, 2,000 public actions | 1,212 ms | 121 ms | 2,204 → 14.8 MB |
| Impact, 60% directly affected | 808 ms | 115 ms | 1,330 → 15.1 MB |
| Context, 80 map sources | 9.22 ms | 6.83 ms | 8.04 → 6.28 MB |
| MCP, first name of 2,500 rows | 5.75 ms | 2.09 ms | 2.53 → 1.05 MB |
| MCP, last filtered row | 7.21 ms | 3.30 ms | 5.32 → 3.15 MB |
| CLI selection, nested aliases | 8.51 ms | 7.19 ms | 12.80 → 10.10 MB |
| Context fitting, 100 records, 2,000 tokens | 340 µs | 249 µs | 2,886 → 270 KB |
| Protocol loop, 500 log frames | 1.24 ms | 0.89 ms | 3.15 → 2.13 MB |
| Protocol reply, 500 rows | 272 µs | 259 µs | 1.34 → 1.13 MB |
| Scoped recall, 3,000 records | 598 µs | 564 µs | 694 → 575 KB |
| Diversity packing, 10 hits | 86 µs | 58 µs | 101 → 84 KB |
| Diversity packing, 100 hits | 34.2 ms | 1.27 ms | 18.13 → 0.80 MB |
| Linear hybrid search, 20,000 documents, 50% allowed | 1,697 µs | 1,565 µs | 1,423 → 1,101 KB |
| Same search, 1% allowed | 568 µs | 577 µs | 41.6 → 35.7 KB |

- **Maps.** Five alternating pairs per fixture gave identical stdout in 35 comparisons. With ten actions, brief stayed at 91 ms. A shallow impact on the largest map stayed at 102 ms. Large-map peak working set fell from about 66 MB to 49 MB. Allocations came from separate warm in-process calls. Run `map-check`, `impact-check` and `context-check` for cycles, screen paths, non-flow references, duplicate owners and source changes.
- **Selection.** Measurements cover response processing. All 28 paired outputs matched. Run `select-check`, `out-check`, `mcp-check` and the selector unit tests. A negative index of −2,147,483,648 now reports the usual out-of-range error.
- **Context and protocol.** Five warm batches with tiered compilation off used 50 entities per source and 500 characters plus an emoji per log frame. All 120 mixed-budget context renderings matched. Sorting 70 pre-ranked entries cost about 3 µs and 1.2 KB under load, so the stable sort stays. Run `CodeHostTests --unit` and `code-check` for Unicode callbacks, captured logs, early exit and JSON replies.
- **Memory.** The scoped fixture puts one third of the records in the requested module. Thirty records took 46 → 45 µs. The 3,000-record store stayed at 887,044 bytes. First recall after setup took about 28 ms. First packing of 100 hits fell from 87 to 50 ms, with ten hits at 49 → 48 ms. Peak working sets stayed around 54–56 MB for packing and 58–66 MB for recall. No new on-disk index or persistent cache.
- **Search.** A deterministic 128-dimensional embedder isolated filtering and fusion. Ordered IDs and unrounded scores matched across 120 query, filter and ranking combinations. Peak working set stayed near 96 MB for the large fixture. First linear searches took 73–84 ms. At 100 documents and 50% allowed, warm time rose from 22.5 to 23.5 µs while allocations fell from 23,512 to 22,656 bytes. The consistent benefit was lower allocation. `EngineRegressionTests` covers ties, semantic-only hits, writes and retractions.

## P5 · Verify before distribution ✅

- [x] ✅ Run the [full regression suite](testing-and-debugging.md) with Service Studio 11.55.101.65529. All 147 units passed in 909 seconds, including worker responses, module extraction, incremental rebuilds and both Code Mode hosts. The first run found a worker left by the approval fixture. Its local profile now preserves the suite's cold execution and logging settings.
- [x] ✅ **OPT-4** Compare small, larger and mixed real inputs. Two application packages and three local modules passed corpus checks. All eight extracted or standalone modules passed individual checks. A second Studio pull left all five downloaded modules unchanged.
- [x] ✅ Verify the [release checklist](fork-and-release.md) through local packaging and first use. A fresh publish located the portable startup hook. The Windows validation layout and offline bundle matched across 204 payload files. All 197 relative links checked in the packaged guides resolved. Inspection of both ZIPs and the tool package found no private modules, cache files, local plans or local source path markers.

### 2.10.0 validation evidence

The Release build passed with zero warnings and errors on SDK 11.0.101 and .NET runtime 10.0.16. All 928 unit tests ran. Golden checks covered 339 cases with 18 success paths skipped. The CodeHost runner passed 99 checks. Python 3.13.17 passed 268 tests with one Linux-only skip. The bridge smoke test passed 103 checks and the installed Studio assemblies resolved all 22 capabilities.

Five paired runs per workload compared three new CLI processes with the second sequence on one MCP connection. Each sequence ran `map overview`, `map brief` and `inspect <file> --only references`. Warm workers were off. All 30 measured sequences returned matching JSON after removing the MCP envelope. The numbers describe these fixtures on this machine. No model provider was called.

| Input | CLI median / max ms | Warm MCP median / max ms | Peak working set MB, CLI / MCP | Bytes, CLI / MCP text / MCP wire | Map allocation B |
|---|---:|---:|---:|---:|---:|
| Small, one flow | 2,229.4 / 2,237.3 | 3.6 / 3.7 | 179 / 180 | 3,358 / 3,454 / 4,171 | 210,568 |
| Larger, 16 flows | 2,512.5 / 2,521.4 | 16.5 / 16.6 | 231 / 238 | 20,133 / 20,229 / 23,270 | 629,600 |
| One .oap and one .oml, two apps, five modules, 38 flows | 2,069.3 / 2,080.7 | 8.7 / 10.4 | 173 / 178 | 7,166 / 7,262 / 8,295 | 1,684,920 |

Working set is the median process peak excluding children. Bytes exclude final newlines. Allocations cover the two warm in-process map queries on the calling thread. MCP timings exclude startup and the first sequence.

### Release gates still open

- [ ] Commit reviewed changes, including the guide packaging helper. Run the full suite with a real corpus in a clean checkout of the exact release commit. A working-tree run cannot create the release record.
- [ ] Run the optional offline SkillSpector scan on a machine with it installed. Confirm team ownership, signing policy and distribution destination. Verify the official archive on a separate workplace account. Validation used isolated profiles on one machine and did not publish to an environment.
