# Architecture

The code map for a new maintainer: the assemblies, where things live, how a command runs, and how to change it
safely. Detailed playbooks for adding features, debugging, and fork maintenance are in [tech-docs/README.md](tech-docs/README.md),
and the release/test mechanics are in [CONTRIBUTING.md](CONTRIBUTING.md).

## Assemblies and load contexts

One process, two load contexts. The launcher and everything it loads directly run in the default context;
Core and Service Studio's own assemblies run in a context of their own (`ServiceStudioContext` in
`src/Program.cs`), so whatever library versions the installed Service Studio ships are the ones used.

| Assembly | Project | What it is |
|---|---|---|
| `oml` (`oml.exe`, `oml.dll`) | `src/OmlCli.csproj` | The launcher: every command that needs no Service Studio, and the way into Core. Targets net10.0, `RollForward Major`, `TieredPGO false` (measured: a short command runs faster without dynamic PGO). |
| `OmlCli.Shared` | `src/Shared/OmlCli.Shared.csproj` | What the launcher and Core both use: `ICoreEntry`, output (`TerminalOutput`, `JsonOutput`), usage text (`CliUsage`), locations, the usage log, the Studio launch guard and permit. References neither the launcher nor Core, and no Service Studio assembly. One copy per process, resolved from the default context by both sides. |
| `OmlCli.Core` | `src/Core/OmlCli.Core.csproj` | The model engine: reads and changes modules through Service Studio's typed Model API. Compiled against the installed Studio (`$(SS)`, compile-time only, `Private=false`); at run time every Studio assembly comes from the launcher's load context. |
| `OmlDoc` | `src/OmlDoc/` | Vendored document-to-Markdown port (`oml doc read`, documents in `oml doc --search --in`). No Service Studio. |
| `OmlSearch` (+ `.Adapters.OutSystems`) | `src/OmlSearch*/` | Vendored search engine: memory-mapped OML2 segments, Block-Max WAND, hybrid semantic search; the OutSystems domain pack. |
| `OmlMemory` (+ `.Adapters.OutSystems`) | `src/OmlMemory*/` | Vendored memory engine: WAL store, persistent search index, entity graph, pack. |
| `OmlCodeMode` | `src/OmlCodeMode/` | Code-mode runtime (policy, approvals, hash-chained execution log, batch fan-out). Vendored from the author's engine (`VENDORED.md` records the origin) and maintained here to the same standard as the rest; `src/CodeHost/` is the glue. |
| `ServiceStudioBridge` (+ `.Hook`) | `studio/src/` | oml's add-on inside Service Studio. Built with oml, copied to `bin/studio/`, never loaded by oml itself. It references no Service Studio assembly at compile time (everything by name at call time). The hook (`DOTNET_STARTUP_HOOKS`, netstandard2.0) loads it into Service Studio only. |

The launcher never names a Core type: `Program.EntryOf` reads `[assembly: CoreEntry]` from the loaded
`OmlCli.Core` and calls everything else through `ICoreEntry` (`src/Shared/ICoreEntry.cs`). Right after the
load, `Connect(CoreHost)` hands Core the launcher's services: `Gate` (the project's commands.* refusal),
`Isolate` (the self-test reads no project profile), `LauncherRun` (the `oml batch` steps that live in the
launcher: spec, doc, memory, map, explain-warning), `SelfTestLimitSeconds` and `RefuseLoadsContaining`
(hidden test options). `tests/structure-check.ps1` enforces the reference rules, the one reflection step,
and that every file's namespace is its folder.

## Source layout

`src/` root keeps only `Program.cs` (entry, console, load context, the guard) and `GlobalUsings.cs`.
Each feature folder's namespace is `OmlCli.<Folder>`:

| Folder | Contents |
|---|---|
| `Cli/` | `CommandTable` (one entry per launcher command), `CommandRunner`/`CommandException`, `OptionReader`, `CodeMode`, `CrashGuard`, `Doctor`, `Setup` (Explorer entries), `FontAssets` |
| `Docs/` | `doc` command, `DocRead`, `DocNotes`, the search corpus (`DocSearch`), `Library` (OutSystems docs), `SearchCache`, `SemanticModel` |
| `Mcp/` | `oml mcp`: the stdio server and its read/write/gated tools |
| `Migrate/` | Traditional Web to Reactive: the plan (`Migrate`), the screen translator (`ScreenTranslator`), the UI library map |
| `Skills/` | Agent files and hooks (`AgentFiles`, `AgentHooks`), company skills and sync, frontend skills |
| `Specs/` | `spec` command and checker, `SpecDocs`, `RecipesCommand`, `VerifyCatalog` |
| `Studio/` | The launcher side of `oml studio`: start, pull, refs, watch, permit command, canary (one partial class, `StudioBridge`) |
| `Afk/`, `Evolve/`, `Upskill/` | The end of a session, `learn`, `upskill` |
| `CodeHost/` | The C# host over the vendored OmlCodeMode (policy table, query, records) |
| `Context/` | Computed, remembered facts of one module in a token budget |
| `Dashboard/` | The local web page: `HttpListener` server, one handler per action; `web/` is plain JavaScript ES modules, embedded at build time |
| `Map/` | Application map queries and the offline impact report |
| `Memory/` | The `memory` command over OmlMemory |
| `Menu/`, `Project/`, `Qa/`, `TestData/`, `Plugin/`, `Warm/` | The menu; project config and create; the browser engine; test data; plugin export; warm workers |
| `Shared/` | `Terminal/` (output, --select/--out, prompt), `Studio/` (launch guard, permit), `Search/` (read store, domain pack), `Checks/` (the check catalog), and the root helpers both sides use |
| `Core/` | `Commands/` (`Cli` dispatch and its partials, `CoreEntry`, `SelfTest`, `Warm`, `Timings`), `Models/` (load/borrow, `Reflect`, `Refs`), `Authoring/` (apply, edits), `Specs/` (spec records, scaffolding, export), `Inspection/` (inspect, describe, find, query, map build), `Checks/`, `Reviews/`, `StudioLink/` (Studio's MCP client, guards, predicates), `Visuals/` (image, SVG, flow layout), `Packaging/` (publish, OpenAPI), `Data/` |

The vendored folders keep their own namespaces (`VENDORED.md` in each records the upstream commit); all of
them, `src/OmlCodeMode/` included, are maintained here to the same standard as the rest of the code. Embedded resources keep their logical names
(`OmlCli.web.*`, `OmlCli.frontend.*`, `OmlCli.spec.md`, `OmlCli.recipes.*`, ...); `src/OmlCli.csproj` lists
them, and a release zip works from them alone.

A folder's namespace hides a class of the same name from outside it: the class `Migrate` keeps its name
behind an alias in `CommandTable.cs`, and the tests that name Core's `Cli` alias it inside their namespace
(the `Dashboard` folder stays in `OmlCli` for the same reason).

## How a command runs

`Program.Main`: `CrashGuard.Install` first (an unhandled exception ends the process here, never in
Studio's crash handler), then `CliUsage.Normalize` (an old command name becomes its new name), then
`--select`/`--out` wrap the run. `Run` takes the long-running routes early (`log`, `hooks`, `menu`,
`mcp`, `warm serve`), and the usage log wraps the rest. `Dispatch`:

1. Help (`--help` anywhere) prints usage and runs nothing, without Service Studio.
2. `ProjectConfig.Adjust` applies the profile and the commands.* gate.
3. `ReadStore.Serve` answers `describe` and `find --text` from a stored read store, no model load.
4. `WarmPool.Run` sends a model command to a free warm worker when one is free.
5. `CommandTable.Find` runs a launcher command; anything else goes to `RunCore`, then `LoadCore`, then
   `ICoreEntry.Run`. In Core, `Cli.Run` asks the gate, then its `Dispatch` dictionary runs the handler
   (partials in `Commands.Read/Change/Studio/Assets.cs`). Every way into Core (CLI, `oml batch`,
   `oml mcp`, a warm worker, the dashboard) passes `Cli.Run`, so a turned-off command never runs.

The guard turns an unhandled exception into one JSON error (exit 4, a crash; 2 for a path or argument
problem and for a system module the model refuses to load). `--debug` prints the stack on stderr.

## MCP and warm workers

`oml mcp` is a JSON-RPC 2.0 server on stdin/stdout with three tools, `read`, `write` and `gated`, each
taking `{"args": [...]}` (an oml command line). `CommandTable.Mcp` says which tool runs a command;
`McpTools` adds the per-subcommand rules. Commands run in this process so the model loads once and a
read-only module stays open between calls (`Model.Borrow`). One command thread owns the process-wide
state; reads a warm worker can take run in parallel workers, and a write waits for every read before it.

`WarmPool`: a model command goes to a background oml process with Service Studio's model already loaded
(about 0.1 s instead of 2 to 5 s). A worker runs from a copy of the build (`bin-<key>` in the state
folder, keyed by oml build + Studio build), so a rebuild never blocks a running worker. Pool:
`performance.warmWorkers` (default 2), idle stop `performance.warmIdleMinutes` (default 20). Anything
that goes wrong on the warm path runs the command cold instead; no command takes a worker before the
build's self-test is recorded.

## Safety gates

- **commands.*** (`ProjectConfig.Gate`, `src/Project/`): a turned-off command is refused on every route.
  Core receives the gate as `CoreHost.Gate`, then `Cli.Gate`; the dashboard also has its own allow-list.
- **StudioLaunch** (`src/Shared/Studio/`): rule 1 a person is present (or a permit), rule 2 one launch at
  a time, rule 3 at most 3 new Service Studio starts in 10 minutes. `StudioPermit` lets a person allow
  their own agent for up to 24 h on one environment, in their own terminal only; fail closed, every launch
  logged.
- **SelfTest** (`src/Core/Commands/SelfTest.cs`): the build's compatibility probe against the installed
  Studio, recorded per build; `--selftest-limit` bounds it in tests, and a self-test past its limit fails
  the call, not the server.
- **apply's production rules** (`skill/rules.md`): never delete or retype an attribute, never make an
  entity again; deletes of other elements, shorter lengths and data-changing SQL need `--user-approved`;
  install and publish ask a person. OutSystems' own applications are read-only
  (`src/Data/platform-apps.json` plus Studio's own predicates).

## Add a command or an MCP tool

A launcher command (no Service Studio):

1. The handler in its feature folder; one entry in `src/Cli/CommandTable.cs` (`Run`, `When`,
   `NoTimings`, `OwnHelp`, `Hidden`, `Mcp`, `Warm`).
2. Its usage line in `src/Shared/CliUsage.cs`; `oml commands --check` says when the two disagree.
3. MCP exposure: the entry's `Mcp` field (`read`, `write`, `gated`, or both) and `McpTools` rules.
4. `tests/affected-map.json`: a rule for the new files (or extend one). `affected-map-check` fails when a
   tracked file matches no rule, and a rule that matches nothing is dead.
5. Goldens: `tests/golden/<command>.json` records --help, one argument error and one success path;
   `golden-check.ps1 -Update -Only <command>` re-records on purpose (read the diff before committing).
   The normaliser (`golden-lib.ps1`) masks only what truly varies: paths, versions, times, sizes, GUIDs.
6. A regress unit for behavior (`tests/<name>-check.ps1`, registered in `regress.ps1`): see CONTRIBUTING.

A Core command: a handler in a `src/Core/Commands/` partial of `Cli` and a `Dispatch` entry; the gate
applies automatically. Add a self-test step for the installed API behavior it needs, a fixture, and the
unit. A new spec key also needs its record in `src/Core/Specs/` and its documentation in
`skill/reference/spec.md` (CONTRIBUTING, "Add a feature").

## Build, test, release

Windows, Service Studio 11 in its standard folder (or `-p:SS=<folder>`), the .NET 10 SDK (`global.json`),
PowerShell 7. The build is at 0 warnings (`TreatWarningsAsErrors`).

```powershell
dotnet build src/OmlCli.csproj -c Release
dotnet build studio/src/ServiceStudioBridge.csproj -c Release
```

| Check | What it covers |
|---|---|
| `dotnet test tests/OmlCli.Tests -c Release` | xUnit v3 unit tests (Microsoft.Testing.Platform). The WithStudio collection skips with a reason when Service Studio is not installed. |
| `tests/golden-check.ps1` | 354 recorded command outputs, byte-identical after the normaliser. |
| `studio/tests/smoke.ps1` | The add-on and the hook in a fake host: token, Origin/Host checks, the tool list. |
| `tests/format-check.ps1` | `dotnet format` whitespace and style find nothing to change (`.editorconfig`). |
| `tests/structure-check.ps1` | Assembly references, no file in two projects, namespace = folder, a Core command runs through ICoreEntry. |
| `tests/affected-map-check.ps1` | Every tracked file mapped, every named unit real, no dead rule. |
| `tests/regress.ps1` | The full suite (about 15–17 minutes). Run it in a clean clone: a project profile above the work folder stops it. A passing default run records the commit `release.ps1` requires. |

`tests/affected.ps1 -Run` picks the regress units that cover your change from `affected-map.json`.
`scripts/ci-check.ps1` runs the fast PR checks in order.

Release: `release.ps1` (clean tree on a branch, the version of `src/Directory.Build.props`, the recorded
full-suite pass, the real applications of `corpus.txt`, a ReadyToRun win-x64 publish, the zip and its
SHA-256; `-Publish` asks before it pushes). The details and the manual live checks are in CONTRIBUTING
and `tests/live-pass.md`.

## CI

There is no hosted workflow: Core compiles against the installed Service Studio assemblies, so a runner
without Service Studio cannot build. Run `scripts/ci-check.ps1` on a Windows machine or a self-hosted
Windows runner with Service Studio 11, the .NET 10 SDK and PowerShell 7.
