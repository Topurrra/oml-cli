# Contributing

The code map (assemblies, folders, command flow, gates): [ARCHITECTURE.md](docs/ARCHITECTURE.md).

## Build

Use Windows, Service Studio 11, and the .NET 10 SDK.
Run commands from the repository root:

```powershell
dotnet build -c Release src/OmlCli.csproj
$env:PATH = "$PWD\src\bin\Release\net10.0;$env:PATH"
oml version
```

The executable is `src/bin/Release/net10.0/oml.exe`. Keep the build output folder together.
oml finds Service Studio in its standard folder under Program Files. For a build against another Service Studio folder, set the build property:

```powershell
dotnet build -c Release src/OmlCli.csproj '-p:SS=D:\OutSystems\Service Studio'
```

The launcher in `src/Program.cs` loads the installed assemblies.
Core uses typed interfaces and reflection to handle build differences.
The self-test checks behavior instead of relying on a supported-build list.

## Run tests

Build first, then run:

```powershell
pwsh -NoProfile -File tests/regress.ps1
```

Exit `0` means pass. The exit code is the number of failed checks. The suite needs PowerShell 7. At the start it empties `tmp/` (a leftover directory junction is removed as a link, not followed) and rebuilds every fixture module it needs (`tmp/base`), so nothing depends on an earlier run. It stops with a clear message if a fixture cannot be built.

### Smoke or full

```powershell
pwsh -NoProfile -File tests/regress.ps1 -Smoke   # quick tier, about 2 to 3 minutes, with the real applications
pwsh -NoProfile -File tests/regress.ps1          # full suite, about 12 minutes; a pass on a clean tree is recorded for release.ps1
```

`-Smoke` builds the fixtures once and runs only the quick units: a few apply fixtures (`logic`, `service`, `web`, `datamodel`, `edits`), then the `names`, `edits`, `inspect`, `turns`, `validate`, `parsers`, `encoding`, `hooks`, `spec`, `doc`, `evolve` and `log` checks (the list is `$smokeUnits` in `tests/regress.ps1`). It prints its time on the last line (`smoke tier: total 132s ...`). Use it while you work; run the full suite before you commit a change to a command's output or an apply fixture. `release.ps1` always runs the full suite.
`-Throttle N` sets how many checks run at once (default 4).
It applies JSON fixtures, checks saved models and runs the self-test.

### How the suite runs

`tests/regress.ps1` splits the work into units. A unit is one fixture apply or one `*-check.ps1` script.

1. Setup, one at a time: it builds the blank modules (`r0`, `s0`, `w0`) and the producer module in `tmp/base`.
2. Parallel lane: up to `-Throttle` units at once. Each unit runs in its own `pwsh` process with its own work folder `tmp/<unit>` (a copy of `tmp/base`) and its own `TEMP`. A unit can wait for other units (`-After`). A unit that makes `out-*.oml` files that others read publishes them into `tmp/base` (`-Publish`).
3. Alone lane, one at a time, after the parallel lane: `doctor-check` (reads machine-wide state), `log-check`, `test-scaffold-check`, `architecture-page-check`, `check-page-check`, `review-page-check`, `image-check` and `dashboard-check` (headless browser with timeouts, flaky under load; `image-check` also times a 1024 px trace; the dashboard check also binds a local port), `setup-check` (writes to HKCU under a throwaway key and compares real `HKCU\Software\Classes` keys before and after) and `selftest` (long, heavy, records the build as checked; its `selftest-check.ps1` removes the build from its own record file (in the unit's redirected `LOCALAPPDATA`, so other `oml` processes are not affected) and starts `oml dashboard` on a free port).

Output is printed per unit in the order of the list in the script, with the unit's time. Read the exit code and every `FAIL` line.

### Add a regression check

1. Write `tests/<name>-check.ps1`. Take `$Oml` and `$Tmp` as parameters. Put every file in `$Tmp`. It is your own folder, a copy of the shared base modules. Throw (or call `Write-Error`) on failure.
2. In `tests/regress.ps1` add a `Unit '<name>' { ... }` where the script is listed, in the order you want its output. Copy the pattern of a neighbour: `try { & (Join-Path $tests '<name>-check.ps1') $oml $tmp } catch { $global:fail++; Write-Host "FAIL ...: $_" }`.
3. The body sees `$oml`, `$tests`, `$tmp`, `$reactive`, `$service`, `$web`. Count failures with `$global:fail++`.
4. Parallel is the default. Add `-After 'other-unit'` if you read a file another unit makes. Add `-Group <name>` only if the check shares something with other checks (a browser, the usage log, a machine-wide record or registry key); units of one group run at most `$groupLimit` at a time. Put the reason in the comment at the top of `regress.ps1`.
5. Do not write outside `$Tmp`, and do not rely on files made by another unit unless you declare it with `-After`.
6. Isolate the script. Dot-source `tests/lib.ps1` and work in a fresh subfolder of `-Tmp`, removed in a `finally`: `$Fixtures = $Tmp; $Tmp = New-TestFolder $Tmp '<name>'; try { ... } finally { Remove-TestWorkFolder $Tmp }` (read fixture modules such as `r0.oml` from `$Fixtures`). Remove folders with `Remove-TestFolder`, never `Remove-Item -Recurse` on a tree that may hold a junction or symlink: it deletes links as links and leaves their targets. Call `Require-TestFile` for a module the check needs, so a missing file fails with a plain message. Set `OML_KEEP_TEST_TMP=1` to keep the subfolder (screenshots, reports) for a look.

Running the suite while you work:

```powershell
pwsh -NoProfile -File tests/regress.ps1 -Only edits-check          # one unit, plus the units it waits for (-After)
pwsh -NoProfile -File tests/regress.ps1 -Only edits-check -Warm    # the same through warm workers
pwsh -NoProfile -File tests/regress.ps1 -Warm -Throttle 8          # every unit, warm: the fast development run
pwsh -NoProfile -File tests/regress.ps1 -Smoke -Warm               # the quick tier, warm
```

For a change, run `pwsh -NoProfile -File tests/affected.ps1 -Run` (add `-Base <rev>` to compare with a revision other than the upstream merge-base; `-Json` prints the plan): it picks the regress units that cover the changed files, uncommitted ones included, from `tests/affected-map.json` and runs them with `-Only`, and it says which file chose each unit. A changed file that no rule covers selects the full suite and is named. Run the full suite (`tests/regress.ps1` with no switch) before a release. The unit `affected-map-check` fails when a tracked file matches no rule or the map names a unit that does not exist, so a new file or unit needs its rule or unit name in the map.

`-Warm` runs the units' oml commands through warm workers (a command takes about 0.1 s instead of 2.4 s) and uses the default pool of 2 workers; `-WarmWorkers 8` raises it with a temporary `.oml/oml-config.json` in the repository root (about 14% faster, but six units that assume no project config above them then fail, so it is off by default). Units that test a fresh process stay cold: they are listed in `$coldUnits` in `regress.ps1`, each with its reason. Add a unit to that list only when it fails warm and passes cold because it checks fresh-process behaviour (timing phases, the self-test record, process and file handling); when only the test's own assumption is wrong, fix the test. A run with `-Only`, `-Warm` or `-Smoke` never records a pass for `release.ps1`: only the default run (every unit, all cold) does.

To run the build capability check alone:

```powershell
oml selftest
```

## Benchmarks

`tests/bench/` holds the reproducible benchmarks behind [BENCHMARKS.md](docs/BENCHMARKS.md): the OutSystems MCP side against `oml`, run through Claude Code. A run uses real API usage and needs Service Studio for the MCP side, so it is not part of the regression suite. Read [tests/bench/README.md](tests/bench/README.md) before you run it, and use `-DryRun` first to check the plan.

### Memory speed

`oml memory bench <new folder> --records 100000` writes a synthetic store and prints recall times without the index cache, with a rebuild of it, and with it. `tests/memory-check.ps1` runs it at 1k, 10k and 100k records and prints the numbers; the table in `skill/reference/commands.md` ("Memory", "Speed") comes from such a run. When you change the record layout, the hash or the search fields, update the format table there and the layout constants at the top of `memory-check.ps1`, which recomputes the hash chain outside the C# code.

## Releasing

Build releases locally on Windows with PowerShell 7, Service Studio 11, and the .NET SDK.
Update `src/Directory.Build.props` and add a matching `## <version>` section to `CHANGELOG.md`,
then commit all changes. Configure `origin`; the script checks both local and remote tags.
Install Service Studio 11 in its standard folder and ensure `dotnet` is on PATH.

```powershell
pwsh -NoProfile -File ./release.ps1
```

The script requires a clean working tree on a branch, a pass of the full suite recorded for that exact commit (run
`tests/regress.ps1` after committing; `-FullSuite` runs it here instead) and real applications listed in an ignored
`corpus.txt` or `OML_CORPUS` (`-NoCorpus` releases without them). It scans `skill/` with `tests/skill-scan.ps1`
(NVIDIA SkillSpector, `--no-llm`, offline; set `OML_SKILLSPECTOR` to its `skillspector.exe`, else the step is skipped; it fails
above score 20 after the reviewed findings in `tests/skill-scan-baseline.yaml`). It cleans, runs the quick tier with the real
applications on a fresh build (about 3 minutes), publishes a framework-dependent win-x64 CLI, checks that
no Service Studio files are included, and smoke-tests the extracted archive.
It writes the zip, SHA-256 checksum, and `release-notes.md` to ignored `dist/` and prints
the exact tag, push, and GitHub CLI release commands for you to run.
`-Version` overrides the shared version for the build and package; `-OutDir` changes the output folder.
Use an ignored folder or a folder outside the repository for output.
With `-Publish`, it shows the repository, tag, and files and requires interactive confirmation
before running those commands. This requires an authenticated `gh` CLI. Never use `-Publish` in tests.
If publishing stops partway through, inspect the local and remote tag and release state before retrying.

## Add a feature

1. Add a focused file in `src/Core/`. Extend the shared builder when needed.
   A command the launcher runs itself (no Service Studio) gets one entry in `src/Cli/CommandTable.cs` and its usage line in `src/Shared/CliUsage.cs`; `oml commands --check` says when the two disagree.
2. Use `Reflect` for interface members, setters, and deferred expressions.
   Use `Refs` for element names and references. Do not create separate lookup rules.
3. Add the spec key to its typed record or raw-object handler.
   Define defaults, supported module kinds, and behavior for existing elements.
4. Add a fixture in `tests/`. Check saved behavior after reopening, including targets, types, and arguments.
   Add refusal cases for unsafe or unsupported input.
5. Add a self-test step for the installed API behavior that the feature needs.
6. Add the fixture or checks to the regression suite. Build and run the suite.
7. Document the key, limits, and an example in `skill/reference/spec.md`. Add it to the key index (the "Spec keys" section of `spec.md`) and to `README.md` when users need to know it.
8. Raise the shared release version in `src/Directory.Build.props` when preparing a release.

See [the Model API reference](skill/reference/model-api.md) before changing model construction.

## Dashboard

`oml dashboard` lives in the launcher, in `src/Dashboard/`:

| File | Contents |
|---|---|
| `Dashboard.cs` | The `HttpListener` server on 127.0.0.1, the key, `Host` and `Origin` checks, static files (the web root and one folder level; `..`, backslashes and deeper paths give 404), sandboxed views, and `Oml(...)`: the one way the dashboard runs a command. |
| `DashboardApi.cs` | One handler per action of the page. Each checks its input and builds the arguments of a normal `oml` command. |
| `web/` | The page, in plain JavaScript ES modules (no build step, no framework). `web/readme.md` describes it. Embedded into `oml.exe` at build time, so rebuild after a change. |

The `web/` folder:

| File or folder | Contents |
|---|---|
| `index.html`, `theme.js`, `app.css` | The page, the theme before first paint (and the script error count), the styles. |
| `main.js` | The shell: router, sidebar and global controls. |
| `nav.js` | The sidebar: groups and page ids in order. The only place to change it. |
| `pages/<id>.js` | One page each: `{ id, group, title, description, icon, render(main, ctx) }`. Registered in `pages/index.js`. |
| `core/` | Shared code, no page logic: `dom.js` (`h`, `add`, `icon`, the `ICONS` list), `api.js` (`api`, `need`), `ui.js` (`task`, `copyButton`, `cli`, downloads), `viewer.js` (`viewer`), `router.js`, `store.js`, `workset.js`. |
| `data/` | Fixed lists: `cookbook.js` (every `oml --help` command needs an entry) and `prompts.js` (the Small task and Architect templates). |
| `tools.js`, `tools-more.js`, `tools-ui.js` | The browser-only Developer tools. |

Keep every file under 400 lines. Embedded files must be plain ASCII (`encoding-check`). A new subfolder needs its own `EmbeddedResource` line in `src/OmlCli.csproj`.

How a command runs: `Oml(...)` queues it on one worker thread. Launcher commands (`doctor`, `spec`, `font`, `log`) run with `Console.Out` captured; model commands go through `Cli.Capture` in Core (`src/Core/Commands/Commands.Run.cs`), which is `oml batch`'s step runner with modules kept open between calls. Core refuses any command that is not on its `DashboardAllowed` list, as a second lock behind the API.

To add a page:

1. If it needs the server, add a case to the `switch` in `DashboardApi.Api` and a handler that checks its input (`ModuleFile`, `UserPath`, `ElementName`) and calls `Oml(...)`. Only read commands; never add `install`, `publish`, `references`, `apply`, or `batch`. Outputs a person keeps go to `NewWorkFolder(...)`; intermediate files go to a temporary folder that the handler deletes.
2. Add `web/pages/<id>.js` that exports the page object, and register it in `web/pages/index.js`. Build elements with `h()`, run actions with `task(...)`, and show each command with `cli(data.cli)`. Show every image and `/view/` page with `viewer({...})`.
3. Add the id to a group in `web/nav.js`, and an icon path under the same id in `ICONS` (`web/core/dom.js`).
4. Add a check to `tests/dashboard-check.ps1`, build, run `$env:OML_KEEP_TEST_TMP = 1; tests/dashboard-check.ps1` and look at the screenshots in the `tmp/dashboard-<id>/` folder it keeps, and run the suite.

To change the sidebar, edit `web/nav.js` only: rename a group, move or reorder ids, or remove an id to hide a page (it stays reachable by its URL). `dashboard-check` compares the sidebar on screen with `nav.js`.
## Rules

- Add no new dependencies.
- Never edit OML XML. Use the typed model API.
- Use generic interface and descriptor discovery instead of hard-coded concrete classes or descriptor GUIDs.
- Never swallow model errors or reflection failures. Report the failed operation and its context.
- Create elements and references before binding expressions.
- Bind arguments by parameter name, never by position.
- Refuse silent renames. Reuse existing elements without changing unrelated content.
- Validate before saving and after reopening. Preserve the source file during development.
- Run one model-edit job per process: model providers and plugin registries are global singletons.
- Do not redistribute Service Studio assemblies or bypass IPP and licensing checks.
- Keep credentials out of fixtures, logs, and reports.

## Report a bug

Include:

- The command and its exit code.
- The output of the version command below.
- The spec that reproduces the problem.
- The complete JSON output, including validation errors and warnings.
- The expected result and the actual result.
- The module kind, required references, and a shareable source file if company policy permits.

```powershell
oml version
```

Remove credentials and confidential data before sharing a report.
Keep error message texts and element paths unchanged when possible.

## Website

Open `docs/index.html` in a browser to preview the site. It uses plain HTML, CSS and JavaScript. No website build is needed.

To regenerate the architecture demo, remove the existing `docs/architecture-demo.html` first (the renderer refuses overwrites). Run from the repository root:

```powershell
$env:PATH="$env:USERPROFILE\.dotnet;$env:PATH"
dotnet build src -c Release
src\bin\Release\net10.0\oml.exe architecture-render tests\architecture-sample.json docs\architecture-demo.html
```

The demo uses the CLI's own page template and the checked-in sample. It needs no model command or server connection. Keep its license notice. The demo keeps a "Back to oml" link that is added to the generated header, not to the template. Add it again after each regeneration:

```powershell
$f = 'docs\architecture-demo.html'
(Get-Content -Raw $f).Replace('<header><div class="mark"', '<header><a href="index.html" style="color:inherit;text-underline-offset:3px">Back to oml</a><div class="mark"') | Set-Content -NoNewline -Encoding utf8 $f
```

The page and `src/Core/Checks/ArchitectureLayout.cs` run the same layout algorithm, one in JavaScript and one in C#. Change them together: `tests/architecture-page-check.ps1` compares their edge crossings for the sample and for a generated 100-module sample. `tests/architecture-baseline.json` stores the crossings the sample and the generated 100-module and 300-module portfolios (`tests/architecture-synthetic.ps1`) may not exceed; if a change lowers them, lower the baseline by hand.

GitHub Pages serves `docs/` from `main`. Configure Settings → Pages → Deploy from a branch → main, /docs.

## Project layout

| Folder or file | Contents |
|---|---|
| `src/` | C# launcher, project files, and shared version settings. |
| `src/Dashboard/` | `oml dashboard`: the local web server, its API and the embedded page (`web/`). |
| `src/Memory/` | `oml memory` (launcher only): `MemoryFormat.cs` (the 850-byte record and the hash chain), `MemoryStore.cs` (log, lock, repair, the `memory.idx` cache), `MemorySecrets.cs` (contradictions: the engine's LexicalContradictionDetector), `MemoryCommand.cs`, `MemoryBench.cs`. |
| `src/Core/` | `OmlCli.Core.dll`: everything that touches Service Studio's model. A folder is a namespace (`OmlCli.Core.<Folder>`); `OmlCli.Core.Models` is a global using. |
| `src/Core/Commands/` | `Cli` (the dispatch table and the `Commands.*.cs` handlers), the entry point the launcher calls (`CoreEntry`), the self-test, the crash test, `--timings` and the warm-worker side. |
| `src/Core/Models/` | Loading and reading a model: `Model`, `Reflect`, element paths, history, module header and settings, name clashes, the platform guard. |
| `src/Core/Inspection/` | Read-only commands: `inspect`, `describe`, `find`, `query`, the module search and the read store, the map build, the model API list, flow graphs. |
| `src/Core/Authoring/` | `Builder`, one partial class over many files: data, logic, flows, screens, REST, SQL, emails, tests. A partial class stays in one folder, so these files cannot be split by topic. |
| `src/Core/Specs/` | Spec in and out: `Apply`, `Export`, edits helpers, templates and scaffolding, content, references, static entities, test scaffolds. |
| `src/Core/Checks/` | `oml check`: the rules, production rules, the architecture view and the pages (`check-template.html`, `architecture-template.html`). |
| `src/Core/Reviews/` | `oml review`: change list, packet, report and `review-template.html`. |
| `src/Core/StudioLink/` | The Core side of Service Studio: tabs, push, compare, guards, tool errors. |
| `src/Core/Packaging/` | Packages and their manifest, publish order and batch, OpenAPI. |
| `src/Core/Visuals/` | Flow layout, image assets, tracing and SVG. |
| `src/Shared/` | `OmlCli.Shared.dll`, used by the launcher and Core: output, locations, usage text; one namespace per folder (`Checks`, `Search`, `Studio`, `Terminal`). |
| `tests/` | JSON fixtures, and PowerShell regression checks. |
| `skill/` | The agent skill: `SKILL.md` (on demand), `AGENTS.md` (always-on instructions for any agent; keep its rules and its "Writing to the user" block the same as `rules.md` and `SKILL.md`, `doc-check` compares them), `rules.md`, `recipes/`, and `reference/`. |
| `docs/` | The website, served by GitHub Pages. |
| `licenses/` and `THIRD-PARTY-NOTICES.md` | Licenses of adapted third-party code. |
