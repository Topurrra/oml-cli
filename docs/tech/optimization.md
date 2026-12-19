# Optimization progress

Continue with **P3, B11** on the `optimization` branch. P0 through P2 are implemented. The full Windows checks in P5 are still pending. The [agent harness proposals](agent-harness/implementation-plan.md) have a separate schedule.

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

The previous machine used an isolated launcher build without Studio or Core. The focused checks passed. Repeat the Python daemon credential rotation case under load. It failed once with a missing `daemon.json` and passed in isolation.

## P3 · Keep useful context within budget

- [ ] **B11** Reject empty and whitespace-only selectors in `SelectPath.Take`. With a 1 KB limit, an empty selector expanded a 345-byte summary to 26,883 bytes. Test CLI and MCP, missing aliases and intentional sparse projections.
- [x] ✅ **B12 and OPT-3b** Count rendered headers, records and separators in memory context. Skip records that cannot fit. Keep the trust warning, citations and recovery instructions concise.
- [ ] **B13** In `ContextCommand.Fit`, try the complete rendering before reserving an omission footer. A 79-token result lost guidance at a budget of 79. Test one below, exactly at and one above the limit.
- [ ] **B14** In `OutFile.cs`, generate working examples for a saved selection. Run the suggestions after `doc --search entity --select hits --out doc.json`. Check array length and individual hits.
- [ ] **OPT-3a** Measure shallower preview shapes on deep and wide results in both hosts. Check saved leaf retrieval, full output, selected subtrees and CPU cost.
- [ ] **OPT-3c** Compress consecutive omitted IDs in the footer. Preserve gaps, order and the structured list. Include the rendered footer when fitting records.
- [ ] **OPT-3d** Measure repeated MCP instructions and client caching. Check tool choice before shortening any description.

## P4 · Profile existing operations

- [ ] **OPT-1a–c** Compare per-request caller indexes for brief and impact with the current scans. Test small and large maps, cycles, duplicate names, qualified calls, screen exclusions and non-flow references. Profile a shared map snapshot for context reads.
- [ ] **OPT-2a–c** Measure direct selection on parsed MCP responses, filtered indexing and alias reuse. Check errors, nulls, escaping, negative indices and saved files. Profile log buffers, temporary JSON, context rendering and sorting.
- [ ] Profile scoped memory recall, filtered hybrid search and diversity ranking separately. Preserve ranking, tie order and invalidation. Measure cold and warm runs, allocations and peak memory. Require equivalent output before accepting a speed improvement.

## P5 · Verify before distribution

- [ ] Run the [full regression suite](testing-and-debugging.md) with Studio 11. Include real worker responses, module extraction, incremental map rebuilds and the full Code Mode checks.
- [ ] Repeat measurements on small and large projects, mixed application packages and representative agent sessions. Capture failures, response bytes, timing and memory. Report provider token counts only when available.
- [ ] Follow the [release checklist](fork-and-release.md). Verify clean installation and first use. Check documentation links and exclude private modules, local plans and caches from the package.
