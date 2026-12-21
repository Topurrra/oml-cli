# Maintainer docs

Use this guide to build, change and test oml-cli. For command examples, see the [user guide](../user/README.md).

## Start here

1. Trace one command in the [architecture overview](../ARCHITECTURE.md).
2. Use [Where to change what](where-to-change.md) to find its handler, dependencies and tests.
3. Review the [proposed read-only distribution](read-only-release.md) for build and permission boundaries.
4. Check [conventions](conventions.md) and [approval boundaries](safety-and-gates.md) before editing.
5. Run the [affected tests](testing-and-debugging.md) and check the [release checklist](fork-and-release.md) before distribution.

## Reference

See the [macOS build guide](macos.md) for Studio bundle discovery, native dependencies and release checks.

| Page | Read it when you need to |
|---|---|
| [ARCHITECTURE.md](../ARCHITECTURE.md) | See the assemblies, one line per folder, and the path of one command. |
| [architecture.md](architecture.md) | Understand the load contexts, the `ICoreEntry` seam, the command table, MCP, the warm pool, the studio add-on, the architecture page. |
| [where-to-change.md](where-to-change.md) | Find the files to touch and the tests that prove a change. |
| [adding-features.md](adding-features.md) | Follow the steps for a command, check rule, spec key, MCP tool, dashboard page, studio tool, or Spec Kit change, and change output safely. |
| [safety-and-gates.md](safety-and-gates.md) | Change anything that gates, refuses, launches Service Studio or handles crashes. |
| [testing-and-debugging.md](testing-and-debugging.md) | Run the checks, pick the units for a change, measure, and fix a failing check. |
| [fork-and-release.md](fork-and-release.md) | Change the parser, search, memory or code-mode libraries, cut a release, or build the test package. |
| [Project memory](project-memory.md) | Trace a revision, check evidence validity or diagnose an archive problem. |
| [Code mode](code-mode.md) | Trace preflight, tool resolution, execution and saved result reads. |
| [Agent workflows](agent-harness/workflows.md) | Connect a client to MCP and verify a staged change. |
| [conventions.md](conventions.md) | Match the code style, analyzer, comment and file rules. |
| [traps.md](traps.md) | Avoid the mistakes that cost a day. |
| [../../CONTRIBUTING.md](../../CONTRIBUTING.md) | Build, run the suite, add a regression check, report a bug. |

## First hour

1. Windows, Service Studio 11 in its standard folder (or `-p:SS=<folder>`), the .NET 10 SDK ([global.json](../../global.json)),
   PowerShell 7.
2. `dotnet build src/OmlCli.csproj -c Release`. The build must have 0 warnings.
3. `pwsh -NoProfile -File scripts/ci-check.ps1`, the fast checks.
4. Change something, then `pwsh -NoProfile -File tests/affected.ps1 -Run` in a clone outside the repository (see
   [testing-and-debugging.md](testing-and-debugging.md)).

## Rules that checks enforce

1. The build has 0 warnings and warnings are errors (`Directory.Build.props`).
2. A file's namespace is its folder, except `src/` root files and `src/Dashboard/` (`structure-check`).
3. The launcher references Shared, not Core. Core references Shared, not the launcher. Shared references neither, and no
   Service Studio assembly (`structure-check`).
4. Every `commands.*` gate holds on every route: CLI, batch, MCP, dashboard, warm (`gate-check`).
5. No source file reads a profile switch outside `ProjectConfig.Concern` unless `gate-check` lists it with a reason.
6. CLI output (stdout, stderr, JSON keys and order, exit codes) is recorded in `tests/golden/` and compared byte for
   byte (`golden-check`). The same commands under other cultures must print the same (`culture-check`).
7. Every tracked file is covered by a rule in `tests/affected-map.json` (`affected-map-check`).
8. `dotnet format whitespace` and `dotnet format style` find nothing to change on `oml-cli.slnx` (`format-check`).
9. Every command in the table has a usage line, and the reverse (`oml commands --check`, unit `commands-check`).
