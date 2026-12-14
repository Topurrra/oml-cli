# Architecture

One page for a new maintainer: the assemblies, one line per folder, and the path of one command from `oml.exe` to its
output. The maintainer docs start at [docs/tech/README.md](tech/README.md).

## The assemblies

One process, two load contexts. The launcher and the libraries it uses run in .NET's default load context. Core and
Service Studio's own assemblies run in a second context, `ServiceStudioContext`
([src/Program.cs](../src/Program.cs)), so Core sees the library versions that the installed Service Studio ships.

| Assembly | Project | What it is |
|---|---|---|
| `oml.exe`, `oml.dll` | [src/OmlCli.csproj](../src/OmlCli.csproj) | The launcher. Every command that needs no Service Studio runs here, and it is the way into Core. Targets net10.0 with `RollForward` Major and `TieredPGO` off (the comments in the csproj give the measurements). References no Service Studio type. |
| `OmlCli.Shared` | [src/Shared/OmlCli.Shared.csproj](../src/Shared/OmlCli.Shared.csproj) | What the launcher and Core both use: `ICoreEntry`, terminal and JSON output, usage text, paths, the usage log, the Studio launch guard and permit, the check catalog. Loaded once, in the default context; Core's context hands out the same copy. References neither the launcher nor Core nor any Service Studio assembly. |
| `OmlCli.Core` | [src/Core/OmlCli.Core.csproj](../src/Core/OmlCli.Core.csproj) | The model engine: reads and changes modules through Service Studio's typed Model API. Compiled against the installed Service Studio (`$(SS)`, compile time only, `Private=false`). At run time Service Studio's assemblies come from `ServiceStudioContext`. |
| `OmlDoc` | [src/OmlDoc](../src/OmlDoc) | The document parser: documents to Markdown (`oml doc read`, document search). |
| `OmlSearch`, `OmlSearch.Adapters.OutSystems` | [src/OmlSearch](../src/OmlSearch), [src/OmlSearch.Adapters.OutSystems](../src/OmlSearch.Adapters.OutSystems) | The search engine and its OutSystems domain pack. |
| `OmlMemory`, `OmlMemory.Adapters.OutSystems` | [src/OmlMemory](../src/OmlMemory), [src/OmlMemory.Adapters.OutSystems](../src/OmlMemory.Adapters.OutSystems) | The memory engine and its OutSystems adapter. Used by the launcher only. |
| `OmlCodeMode` | [src/OmlCodeMode](../src/OmlCodeMode) | Code mode: the C# host of `oml code` (policy, approvals, execution log). Outside the shared build settings and `format-check`; see [fork-and-release.md](tech/fork-and-release.md). Python programs run in the guest under [codemode/](../codemode). |
| `ServiceStudioBridge`, `ServiceStudioBridge.Hook` | [studio/src](../studio/src), [studio/src/Hook](../studio/src/Hook) | oml's add-on inside Service Studio. The hook (netstandard2.0, named by `DOTNET_STARTUP_HOOKS`) loads the add-on (net10.0) into Service Studio only. The add-on references no Service Studio assembly; it finds everything by name at call time. oml never loads either one. |

The launcher never names a Core type. `Program.EntryOf` reads `[assembly: CoreEntry]` from the loaded `OmlCli.Core`
and the launcher calls Core only through `ICoreEntry` ([src/Shared/ICoreEntry.cs](../src/Shared/ICoreEntry.cs)). The
rules are enforced by [tests/structure-check.ps1](../tests/structure-check.ps1). More: [tech/architecture.md](tech/architecture.md).

Shared build settings are in [Directory.Build.props](../Directory.Build.props) (net10.0, nullable, analyzers at
`Recommended`, warnings as errors) and [src/Directory.Build.props](../src/Directory.Build.props) (the version, also used
by `studio/`). The SDK is pinned in [global.json](../global.json).

## Folder map

Each folder under `src/` holds one feature, and its namespace is `OmlCli.<Folder>`. Core and Shared nest one level:
`OmlCli.Core.<Folder>`, `OmlCli.Shared.<Folder>`. `structure-check` enforces this.

There are two exceptions, both on purpose. The files directly in `src/` are in `OmlCli`. And every file in
`src/Dashboard/` declares `partial class Dashboard` in namespace `OmlCli`, not `OmlCli.Dashboard`: a namespace named
like a class hides that class from code outside it. Do not "fix" this when reviewing; `tests/structure-check.ps1` has
the exception built in. The class `Migrate` has the same problem and is handled with an alias
(`using Migrate = OmlCli.Migrate.Migrate;` in `CommandTable.cs`).

### Launcher (`src/`)

| Folder | What is in it |
|---|---|
| `src/` (files) | `Program.cs` (entry, console, load context, last guard), `GlobalUsings.cs`. |
| `Cli/` | `CommandTable` (one entry per launcher command, and the MCP and warm rules), `CommandRunner`, `CrashGuard`, `Doctor`, `Setup` (Explorer entries), `CodeMode` (starts `oml code`), `FontAssets`. |
| `Docs/` | `oml doc`: topics, search, OutSystems docs library, notes folders. |
| `Mcp/` | `oml mcp`, the stdio server with the tools `read`, `write` and `gated`. |
| `Migrate/` | `oml migrate`, Traditional Web to Reactive: plan and screen translator. |
| `Skills/` | Agent files and hooks, company skills and their sync, frontend skills. |
| `Specs/` | `oml spec` (check, docs), `oml doc recipes`, the verification message catalog. |
| `Studio/` | The launcher side of `oml studio`: start, pull, references, watch, permit, canary. |
| `Project/` | Project configuration (`ProjectConfig.*`, the gates), `oml create`, `oml project`. |
| `Warm/` | Warm worker pool and worker. |
| `Dashboard/` | `oml dashboard`: `HttpListener` server, one handler per action, and `web/` (plain JavaScript modules, embedded). |
| `Map/` | `oml map`: queries over the stored application map, the offline impact report. |
| `Memory/` | `oml memory` over OmlMemory. |
| `Context/` | `oml context` and the automatic context switches. |
| `Afk/`, `Evolve/`, `Upskill/` | `oml afk`, `oml learn`, `oml upskill`. |
| `CodeHost/` | The C# glue over OmlCodeMode: policy table, config translation, query, run records. |
| `Qa/` | `oml browser`: CDP and UI Automation engines, locators, recorder, screenshots. |
| `TestData/`, `Plugin/`, `Menu/` | `oml test data`, `oml plugin export`, `oml menu`. |
| `Data/` | JSON data embedded in the build: `platform-apps.json`, `ui-library-map.json`. |

### Shared (`src/Shared/`)

Root files: `CliUsage.*` (usage text), `JsonOutput`, `Locations` (every state path), `InternalEnv` (process environment names), `ProjectSettings` (the typed project configuration every reader uses), `OptionReader` and `CommandException` (option parsing), `UsageLog`,
`BestEffort`, `Expressions`, `PlatformApps`, `SpecFiles`, `ScreenshotSize` and others. Sub-folders: `Terminal/`
(output, `--select`, `--out`, prompts, colors), `Studio/` (launch guard, permit, publish record), `Search/` (read store,
module search rank, domain pack), `Checks/` (the check catalog and the shape of check output).

### Core (`src/Core/`)

| Folder | What is in it |
|---|---|
| `Commands/` | `Cli` (the dispatch dictionary), its `Commands.*.cs` partials, `CoreEntry`, `SelfTest`, `Timings`, `Warm`, `CrashTest`. |
| `Models/` | Loading and borrowing a model, `Reflect`, element paths, history, platform guard, name clashes. |
| `Authoring/` | `Builder`: one partial class over many files (data, logic, screens, REST, SQL, emails, tests); production rules, references, reuse, `SpecHelp`. |
| `Specs/` | `Apply`, the spec records (`Spec` in `Apply.cs`), export, templates, scaffolding, test scaffolds. |
| `Inspection/` | Read commands: inspect, describe, find, query, the map build, the read store build. |
| `Checks/` | `oml check` rules, `oml architecture` (analysis, layout, page, compare) and the page templates. |
| `Reviews/` | `oml review`: change list, packet, report, template. |
| `StudioLink/` | Core's side of Service Studio: tabs, push, compare, guards, predicates. |
| `Visuals/` | Flow layout, image assets, tracing, SVG. |
| `Packaging/` | Packages, publish order and batch, OpenAPI. |
| `Data/` | `verify-message-ids.txt`. |

`Authoring`, `Checks` and `Specs` are layers in that order: a folder names no type of a folder after it
(`structure-check` fails on one).

### Outside `src/`

| Folder | What is in it |
|---|---|
| `studio/` | The add-on and hook ([studio/README.md](../studio/README.md)), and its tests: fake host, layout check, Service Studio check. |
| `skill/` | The agent skill. Its Markdown is also embedded in `oml.exe` (`oml doc`, `oml spec`); [src/OmlCli.csproj](../src/OmlCli.csproj) lists every embedded file. |
| `codemode/` | The Python side of `oml code`: the runtime, `engine/` (guest runner), helpers. Shipped as a folder beside `bin/`. |
| `prompts/`, `speckit/`, `models/` | The three ready prompts, the GitHub Spec Kit extension, the bundled semantic search model. |
| `tests/` | PowerShell regress units, fixtures, goldens, and the .NET test projects. |
| `scripts/`, `tools/` | `ci-check.ps1`; the test-package and install scripts. |
| `docs/` | The website (served by GitHub Pages), user guides (`user/`), maintainer docs (`tech/`). |

## The path of one command

`oml inspect Orders.oml --own`, from the process start to the output.

1. **`Program.Main`** ([src/Program.cs](../src/Program.cs)). `CrashGuard.Install()` first, so an unhandled exception
   ends the process here and never in Service Studio's crash handler. Then the console set-up, then
   `CliUsage.Normalize` (`--html` and `--out` spellings). A `--select` or `--out` on the line collects the output and
   shapes it (`RunSelected`); otherwise `Run`.
2. **`Run`** strips the global flags (`--pretty`, `--json`, `--human`, `--debug`, `--ask`, the hidden test options),
   records the folder oml started in, and replaces `ProjectSettings.Current` with settings built from the project configuration. `hooks`, `menu`, `mcp`
   and `warm serve` are taken here. Everything else runs inside `UsageLog.Measure` (unless the usage log is off).
3. **`Dispatch`** wraps the command in `ContextInject.Wrap` and `Guard`. `Guard` turns any exception into one JSON
   error: exit 2 for a path or argument problem, exit 4 for a crash.
4. **`DispatchCommand`**:
   1. `--help` or `-h` anywhere prints usage and runs nothing.
   2. `ProjectConfig.Adjust` applies the project profile and the `commands.*` gate. A refused command prints its
      refusal and exits 2.
   3. `ReadStore.Serve` answers `describe` and `find --text` from a stored read store, with no model load.
   4. `WarmPool.Run` hands a model command to a warm worker when one is free.
   5. `RunTail` asks `CommandTable.Find` ([src/Cli/CommandTable.cs](../src/Cli/CommandTable.cs)). A launcher command
      runs there. Anything else is a Core command: `RunCore`.
5. **`RunCore`** finds Service Studio (`Locations.ServiceStudio`), stops with exit 2 and a fix if it is missing, and
   calls `LoadCore` once per process: a `ServiceStudioContext`, `EntryOf`, then `Connect(CoreHost)`.
6. **`CoreEntry.Run`** ([src/Core/Commands/CoreEntry.cs](../src/Core/Commands/CoreEntry.cs)) calls `Cli.Run`
   ([src/Core/Commands/Cli.cs](../src/Core/Commands/Cli.cs)): help, then `Cli.Gate` (the `commands.*` refusal),
   then `SelfTest.EnsurePassed` for `new`, `inspect`, `validate`, `apply`, `tidy` and `install`, then the handler from
   the `Dispatch` dictionary. `inspect` is `CmdInspect` in `Commands.Read.cs`.
7. **Output.** Handlers print through `TerminalOutput` and `JsonOutput` (Shared). JSON is the default; `--human` asks
   for the terminal view. The exit code goes back up the same path: 0 ok, 1 model or validation failure, 2 usage or
   environment, 4 crash.

Every way into Core passes `Cli.Run`: the CLI, `oml batch`, `oml mcp`, a warm worker and the dashboard. That is why a
gate set once holds everywhere. Details: [tech/safety-and-gates.md](tech/safety-and-gates.md).

## Where to go next

- What to change, and which tests prove it: [tech/where-to-change.md](tech/where-to-change.md).
- Step lists for a command, check rule, spec key, dashboard page or MCP tool: [tech/adding-features.md](tech/adding-features.md).
- Build, test, measure: [CONTRIBUTING.md](../CONTRIBUTING.md) and [tech/testing-and-debugging.md](tech/testing-and-debugging.md).
- Mistakes that cost a day: [tech/traps.md](tech/traps.md).
