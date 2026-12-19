# Architecture in depth

[Maintainer guide](README.md)

Read the [assembly and folder map](../ARCHITECTURE.md) first. This page explains how commands cross process and assembly boundaries and where each check runs.

## 1. Two load contexts in one process

Service Studio 11 ships its own versions of third-party libraries. Loading its Model API into the default context
would clash with the libraries oml itself uses, and would slow every short command. So:

| Context | What runs in it |
|---|---|
| Default | `oml.dll`, `OmlCli.Shared`, `OmlDoc`, `OmlSearch`, `OmlMemory`, `OmlCodeMode` and their adapters. A command that needs no Service Studio never leaves it. |
| `ServiceStudioContext` (`class ServiceStudioContext` at the end of [src/Program.cs](../../src/Program.cs)) | `OmlCli.Core` and Service Studio's assemblies, loaded from its install folder and its `Plugins\ServiceStudio` folder. |

How `ServiceStudioContext.Load` decides:

- `OmlCli.Core`: loaded from `oml.exe`'s folder.
- `OmlCli.Shared`: returns null, so the default context supplies it. This is what makes `ICoreEntry` one type on both
  sides, and keeps the usage log, output state and Studio launch state one copy per process.
- Any other name that Service Studio's folder holds: loaded from there, unless the runtime already has a copy that is
  the same or newer. Then the runtime's copy is shared.
- Everything else (OmlSearch, for example): null, so it comes from the default context.

Runtime rules (comments in [src/OmlCli.csproj](../../src/OmlCli.csproj)):

- The launcher targets net10.0 with `RollForward` Major: it runs on .NET 10, or rolls forward to a later major. A
  newer major than the build means ReadyToRun code goes unused and the JIT works harder. The csproj records the
  measured cost, which is why it says Major and not LatestMajor.
- `TieredPGO` is off. A command runs once and is short; the csproj records a 7 to 18 percent gain.
- `Program.CoreProblem` reads `ServiceStudio.runtimeconfig.json`. If Service Studio runs on a newer .NET than the one
  installed, `oml` stops with exit 2 and `winget install Microsoft.DotNet.Runtime.<major>`. If Service Studio moves to
  a runtime newer than net10.0, oml's target framework has to move with it, because Service Studio's assemblies load
  in oml's process.
- Core and the test project compile against `$(SS)` (default `C:\Program Files\OutSystems\Service Studio 11\Service
  Studio`, set in [Directory.Build.props](../../Directory.Build.props)). Pass `-p:SS=<folder>` for another install.
  A machine without Service Studio cannot build Core. There is no hosted CI for that reason.

## 2. The `ICoreEntry` seam

[src/Shared/ICoreEntry.cs](../../src/Shared/ICoreEntry.cs) holds the interface, `CoreHost` (what the launcher gives
Core) and `CoreEntryAttribute`. Core's implementation is [src/Core/Commands/CoreEntry.cs](../../src/Core/Commands/CoreEntry.cs).

1. `Program.LoadCore` creates the context and loads `OmlCli.Core`.
2. `Program.EntryOf` reads `[assembly: CoreEntry]` and creates the entry. This is the only reflection step.
3. `Connect(CoreHost)` hands Core four things plus two test hooks:
   - `Gate`: `ProjectConfig.GateJson`, the `commands.*` refusal.
   - `Isolate`: lets the self-test ignore the user's project profile.
   - `LauncherRun`: lets an `oml batch` step run launcher commands (`spec`, `doc`, `memory`, `map`).
   - `SelfTestLimitSeconds`, `RefuseLoadsContaining`: the hidden options `--selftest-limit` and `--test-refuse-load`.
4. After that every call is typed: `Run`, `RunImage`, `Serve`, `Capture` (dashboard and watch), the self-test report,
   the spec-check helpers, and the three warm-worker members.

Adding a member to `ICoreEntry` means a change on both sides in one commit. A spec record that `oml spec check` has to
read by type name is added to `CoreEntry.SpecRecord`; the comment there says so.

`tests/structure-check.ps1` guards the seam. It reads assembly references from the built DLLs and fails when the
launcher references Core, when Core references the launcher, when Shared references either of them or a Service
Studio assembly, when a project compiles another project's file, when the launcher names a Core type in a string
(`GetType("OmlCli....")`), or when a file's namespace is not its folder.

Inside Core, `Authoring`, `Checks` and `Specs` are layers in that order. `Authoring` holds the `Builder`, the spec
records it builds from and what it needs (production rules, references, field mappings, reuse, `SpecHelp`); `Checks`
reads the model through it; `Specs` (`Apply`, export, scaffolding) drives both. A lower layer never names a type of a
higher one: it takes the values it needs as parameters, as `Builder.PlatformData(spec.Roles, spec.SiteProperties)`
does. `structure-check` fails with `file:line: Layer.Type` on a `using` or qualified name that points up.

## 3. Projects and what they compile

| Project | Notes |
|---|---|
| `src/OmlCli.csproj` | Excludes `Core\`, `Shared\` and the library folders (`OmlDoc`, `OmlSearch*`, `OmlMemory*`, `OmlCodeMode`) from its own compile (`DefaultItemExcludes`). Everything else under `src/` is compiled in. A new top-level folder with its own project must be added to that exclude list. Embeds the skill files, the dashboard `web/` files, templates and data. Copies the studio add-on next to `oml.exe` (`CopyStudioAddin`, `PublishStudioAddin`). |
| `src/Shared/OmlCli.Shared.csproj` | `InternalsVisibleTo` for `oml`, `OmlCli.Core` and the unit tests. Embeds `platform-apps.json` and `warnings.md`. |
| `src/Core/OmlCli.Core.csproj` | References Shared and OmlSearch, and Service Studio's DLLs with `Private=false`. Embeds the three page templates. |
| `src/OmlDoc`, `OmlSearch*`, `OmlMemory*` | oml's document parser, search and memory libraries. Under the shared build settings: same analyzers, same warnings as errors, same format check. |
| `src/OmlCodeMode` | Code Mode policy, guest execution and logs. Uses the shared build settings and also targets .NET 11 when available. |
| `studio/src/ServiceStudioBridge.csproj` and `Hook/` | The add-on and the hook. Version comes from `src/Directory.Build.props`. |
| `tests/OmlCli.Tests` | xUnit v3 on Microsoft.Testing.Platform. |
| `tests/AssetsTests`, `CodeHostTests`, `ShotTests`, `studio/tests/*` | Small console projects that regress units build and run. `CodeHostTests` and `ShotTests` compile product files in with `Compile Include`; that is allowed for a test project, never for the product. |

All of them are in [oml-cli.slnx](../../oml-cli.slnx). `dotnet format` and the format check run on that solution.

## 4. Embedded resources

A release zip has to work from the embedded copies alone, so skill files, templates, recipes and the dashboard are
resources with fixed logical names: `OmlCli.web.*`, `OmlCli.frontend.*`, `OmlCli.spec.md`, `OmlCli.recipes.*`,
`OmlCli.doc.*`, `OmlCli.commands.md`, `OmlCli.rules.md`, `OmlCli.Architecture.template.html` and others. Code finds
them by these names, so the names are part of the build identity: do not rename one without changing every reader.
A new file kind or a new `web/` sub-folder needs its own `EmbeddedResource` line in [src/OmlCli.csproj](../../src/OmlCli.csproj).

## 5. How a command is classified

[src/Cli/CommandTable.cs](../../src/Cli/CommandTable.cs) has one `Cmd` entry per command name:

| Field | Meaning |
|---|---|
| `Run` | The launcher handler. `null`: Core runs it (the entry only carries the other fields). |
| `When` | A condition on the arguments. False: the line goes to Core. |
| `NoTimings` | `--timings` is refused. |
| `OwnHelp` | The command prints a fuller `--help` than the usage lines. |
| `Hidden` | No usage line; a maintainer command or an old name. |
| `Mcp` | `read`, `write`, `gated`, or two of them. `null`: no `oml mcp` tool runs it. |
| `Warm` | A warm worker may run it. |

`CommandTable.McpTools` adds the per-subcommand rules (for example `studio open` is gated, `map build` is write).
Two more tables decide the write tool: `WriteOptions` (`--out`, `--force` and others: any command with one goes to
`write`) and `WritesByDefault` (a read command that writes a file with no option). A new default output of a read
command goes in `WritesByDefault` and nowhere else. `CommandTable.Warms` lists the forms that never go warm.

`oml commands --check` compares the table with `CliUsage.Text`, the overview, and the MCP rules. The `commands-check`
unit runs it.

## 6. `oml mcp` and the warm pool

`oml mcp` ([src/Mcp/](../../src/Mcp)) is a JSON-RPC 2.0 server on stdin and stdout with three tools, `read`, `write`
and `gated`. Each takes `{"args": [...]}`, which is an `oml` command line. `McpServer.Check` picks the right tool from
`CommandTable.McpTools` and tells a caller who used the wrong one which to call. `gated` commands run in a child
process and need a person's approval. Commands run in the server's own process so the model loads once. One command
thread owns the process state: a read that a warm worker can take runs in parallel, and a write waits for every read
before it. An answer above `mcp.maxAnswerKb` (default 32 KB) is saved to `.oml/out` and a summary returned.

The warm pool ([src/Warm/](../../src/Warm)):

- A model command goes to a background `oml warm serve` process that already has Service Studio's model loaded: about
  0.1 s instead of 2 to 5 s. The caller prints exactly what the worker sends.
- The pool size is `performance.warmWorkers` (default 2, at most 8). When every worker is busy, the caller runs the
  command itself. A worker stops after `performance.warmIdleMinutes` idle minutes (default 20) or `oml warm stop`.
- A worker runs from a copy of the build, `bin-<key>` in oml's state folder, so rebuilding is never blocked by a
  running worker. The key covers the oml files and the Service Studio build. A copy without `oml.exe` (the dotnet
  tool package) starts as `dotnet oml.dll` ([src/Warm/WarmLaunch.cs](../../src/Warm/WarmLaunch.cs)).
- Any failure on the warm path runs the command cold. A worker serves nothing before the build's self-test is
  recorded: on a fresh state folder its own warm-up runs the self-test (callers run cold meanwhile); a build that
  fails is written to `warm/selftest-failed.txt` and gets no worker. `oml warm` gives `why` and `fix` when none can run; the fix is `oml doctor --selftest`, and a pass there
  clears the marker (`WarmWorker.AfterWarmUp` is the worker's decision after warm-up).

## 7. The studio add-on

`studio/` is oml's part inside Service Studio ([studio/README.md](../../studio/README.md)). Service Studio is started
with `DOTNET_STARTUP_HOOKS` naming `ServiceStudioBridge.Hook.dll` for that one process (`oml studio start`, never
`setx`). The hook targets netstandard2.0, because the variable reaches every .NET process the user starts and a hook
that cannot load stops the process. It checks the process name and loads `ServiceStudioBridge.dll` only inside Service
Studio. The add-on targets net10.0, the runtime Service Studio 11 runs on. Everything it needs from Service Studio is
looked up by name when a tool runs ([studio/src/Reflect.cs](../../studio/src/Reflect.cs)), so a Service Studio update
can make a tool fail with a message but cannot stop Service Studio from starting.

It serves MCP on `http://127.0.0.1:48720/mcp` with a bearer token and Origin and Host checks. The tools are in
`studio/src/Tools.Read.cs` and `Tools.Actions.cs`. The launcher side is [src/Studio/](../../src/Studio). The folder
`studio\` next to `oml.exe` holds the built add-on; `oml studio start` copies it into
`%LOCALAPPDATA%\oml-cli\studio\bin\<version>` first, so a running Service Studio never locks oml's own folder.

The add-on has no version of its own. `oml studio` compares the running add-on's version with oml's and says to restart
Service Studio when the add-on is older.

## 8. Where state lives

Everything oml remembers is under `%LOCALAPPDATA%\oml-cli` (paths in [src/Shared/Locations.cs](../../src/Shared/Locations.cs):
the self-test record, warm state, the read store, maps, caches, the Studio permit and its log), plus the project's
`.oml/` folder (profile `oml-config.json`, memory, map, output, watch). No setting is read from an environment
variable that a user has to know; the project profile is the one place. `tests/regress.ps1` redirects `APPDATA`,
`LOCALAPPDATA` and `TEMP` for every unit, so a test run touches nothing of the developer's.

## 9. The architecture page

`oml architecture` writes one self-contained HTML page and, with `--json`, the same data. Both come from
[src/Core/Checks/](../../src/Core/Checks): `Architecture.Analyze.cs` and `Architecture.cs` build the data,
`ArchitectureLayout.cs` lays it out, `ArchitecturePage.cs` embeds the data in
[architecture-template.html](../../src/Core/Checks/architecture-template.html). The template is one embedded file: no
external resource, and the data goes in as escaped JSON (the check refuses a raw `<`, `>` or `&`).

The layered layout is written twice: in C# (`ArchitectureLayout.cs`) and in JavaScript inside the template. Both must
produce the same edge crossings, and the C# result is stored in the data as `layout.crossings`.
`tests/architecture-page-check.ps1` renders the sample ([tests/architecture-sample.json](../../tests/architecture-sample.json)),
a generated 100-module and a 300-module sample, and 11 parity documents (cycles, wrapped levels, duplicate names, random
graphs), loads the page in headless Edge or Chrome, and compares the page's crossings with `layout.crossings`. Change
the algorithm in both places in one commit.

[tests/architecture-baseline.json](../../tests/architecture-baseline.json) holds the most crossings each sample may
have. The check fails if a number goes up, and prints a note when it goes down; then lower the baseline by hand.

`oml architecture --compare <earlier.json>` takes the `--json` file of an earlier run. `Architecture.Compare.cs` adds a
`compare` object (added and removed modules and dependencies since then) to the data, and the page and summary show
it. Modules are matched by name and dependencies by (from, to). `--compare` does not work with `--publish-order`.

`oml architecture-render <data.json> <out.html>` is a hidden command that renders a page from a data file. The check and
the website demo use it. To rebuild `docs/architecture-demo.html`, see the Website section of [CONTRIBUTING.md](../../CONTRIBUTING.md).

## 10. The dashboard

`oml dashboard` runs in the launcher ([src/Dashboard/](../../src/Dashboard)). `Dashboard.cs` is the `HttpListener`
server on 127.0.0.1: a per-run key, `Host` and `Origin` checks, static files (the web root and one folder level; `..`,
backslashes and deeper paths give 404). `DashboardApi*.cs` has one handler per action; each checks its input and builds
the arguments of a normal `oml` command. `Dashboard.Exec.cs` holds `Oml(...)`, the one way the dashboard runs a command:
it queues the command on one worker thread. Launcher commands run with `Console.Out` captured; model commands go through
`Cli.Capture` in Core (`Commands.Run.cs`), which refuses anything not on `DashboardAllowed`.

The page is [src/Dashboard/web/](../../src/Dashboard/web): plain JavaScript ES modules, no build step, no framework, embedded in
`oml.exe`. [web/readme.md](../../src/Dashboard/web/readme.md) describes it: `main.js` (shell), `nav.js` (the sidebar, the only
place that sets it), `pages/<id>.js` (one file per page, registered in `pages/index.js`), `core/` (shared widgets),
`data/cookbook.js`. How to add a page: [adding-features.md](adding-features.md#add-a-dashboard-page).

## Engine boundaries and regression checks

| Operation | Boundary to preserve | How to check |
|---|---|---|
| Document conversion | Cancellation propagates separately from parse errors. Default conversions keep the existing output. | `doc-read-check.ps1` and the engine tests for pre-cancelled operations and quoted CSV |
| Search | Terms matching the same document share field lengths. Accumulate scores in the existing order so ties remain stable. | Compare top results and scores at different limits. Run `search-check.ps1` on a fixture module. |
| Memory packing | Count headings, scope labels, citations, reasons and traps against the estimate. Merge citations only for identical claims with the same source and evidence. | `memory-check.ps1` and boundary tests with different limits, negation and superseded records |
| Code Mode | Flush pending log entries at checkpoints and close. A clean close after a checkpoint needs no second disk sync. | Reopen the log after a final checkpoint and after a trailing entry in each durability mode. |

The focused tests live in [EngineRegressionTests.cs](../../tests/OmlCli.Tests/Engines/EngineRegressionTests.cs). Run them as part of `dotnet test tests/OmlCli.Tests -c Release`. See [the test guide](testing-and-debugging.md) for machine prerequisites.
