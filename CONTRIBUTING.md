# Contributing

Start with the [code map](docs/ARCHITECTURE.md). Use the [maintainer guide](docs/tech/README.md) to find the files and tests for your change.

## Build

Use Windows, Service Studio 11, the .NET 10 SDK ([global.json](global.json)) and PowerShell 7.
Run commands from the repository root:

```powershell
dotnet build -c Release src/OmlCli.csproj
$env:PATH = "$PWD\src\bin\Release\net10.0;$env:PATH"
oml version
```

The executable is `src/bin/Release/net10.0/oml.exe`. Keep the build output folder together. The build must have 0
warnings: warnings are errors.

oml finds Service Studio in its standard folder under Program Files. Core compiles against that install. For another
Service Studio folder, set the build property:

```powershell
dotnet build -c Release src/OmlCli.csproj '-p:SS=D:\OutSystems\Service Studio'
```

The launcher in `src/Program.cs` loads the installed assemblies. Core uses typed interfaces and reflection to handle
build differences. The self-test checks behavior instead of relying on a supported-build list. To run it alone:

```powershell
oml doctor --selftest --show
```

## Check your work

Fast checks, about a minute (build, unit tests, studio smoke, format, structure, affected map):

```powershell
pwsh -NoProfile -File scripts/ci-check.ps1
```

If output could have changed: `pwsh -NoProfile -File tests/golden-check.ps1`. The test layers, the units a change needs
and the failing-check table are in [docs/tech/testing-and-debugging.md](docs/tech/testing-and-debugging.md).

## Run the regression suite

```powershell
pwsh -NoProfile -File tests/regress.ps1
```

Exit `0` means pass; the exit code is the number of failures. Run it in a clone outside the repository: it stops when
any folder above the run has `.oml/oml-config.json`, which a worktree below the repository does. It needs PowerShell 7.
At the start it empties `tmp/` (a leftover directory junction is removed as a link, not followed) and rebuilds the
fixture modules in `tmp/base`, so nothing depends on an earlier run.

### Choose a test run

Run these commands from the repository root in PowerShell 7. Times are estimates on a 32-thread machine.

| Situation | Command | Typical duration |
|---|---|---|
| Everyday development | `./tests/regress.ps1 -Tier fast` | About 3 minutes |
| Changed functionality | `./tests/affected.ps1 -Run` | Depends on the changes |
| Memory changes | `./tests/regress.ps1 -Only memory-check` | About 3–4 minutes |
| Quick check including configured real applications | `./tests/regress.ps1 -Smoke` | Depends on the corpus |
| Official release | `./tests/regress.ps1` | About 15 minutes on a recent run |

Preview the selection with `./tests/affected.ps1` before using `-Run`. Use `-Base HEAD` to limit the comparison
to uncommitted changes. Some changes select the full suite.

`-Tier fast` skips timing assertions. To investigate performance, run `./tests/regress.ps1 -Tier timing`
on a quiet machine. Only a full pass on the clean release commit satisfies `release.ps1`.

### How the suite runs

`tests/regress.ps1` splits the work into units. A unit is one fixture apply or one `*-check.ps1` script.

1. Setup, one at a time: the blank modules (`r0`, `s0`, `w0`) and the producer module in `tmp/base`.
2. Units run in parallel, up to `-Throttle` at once, longest first (times of the last full run). Each unit runs in its
   own `pwsh` job with its own folder `tmp/<unit>` (a copy of `tmp/base`) and its own `TEMP`, `APPDATA` and
   `LOCALAPPDATA`. A unit can wait for others (`-After`). A unit that makes `out-*.oml` files that others read
   publishes them into `tmp/base` (`-Publish`).
3. Units that share something are put in a group and run at most N at a time: `browser` (3; headless Edge or Chrome and a
   local port), `hkcu` (1; a throwaway registry key), `launch` (1; fake Service Studio processes). The reason for each
   group is in the header of `regress.ps1`. A unit past `-UnitMinutes` (default 30) is stopped and fails.

Output is printed per unit in the order of the list in the script, with the unit's time. Read the exit code and every
`FAIL` line.

### Adding a regression check

1. Write `tests/<name>-check.ps1`. Take `$Oml` and `$Tmp` as parameters. Put every file in `$Tmp`. It is your own folder,
   a copy of the shared base modules. Throw (or call `Write-Error`) on failure.
2. In `tests/regress.ps1` add a `Unit '<name>' { ... }` where the script is listed, in the order you want its output.
   Copy the pattern of a neighbor: `try { & (Join-Path $tests '<name>-check.ps1') $oml $tmp } catch { $global:fail++; Write-Host "FAIL ...: $_" }`.
3. The body sees `$oml`, `$tests`, `$tmp`, `$reactive`, `$service`, `$web`. Count failures with `$global:fail++`.
4. Parallel is the default. Add `-After 'other-unit'` if you read a file another unit makes. Add `-Group <name>` only if the
   check shares something with other checks (a browser, the usage log, a machine-wide record or registry key). Put the
   reason in the comment at the top of `regress.ps1`.
5. Do not write outside `$Tmp`, and do not rely on files made by another unit unless you declare it with `-After`.
6. Isolate the script. Dot-source `tests/lib.ps1` and work in a fresh subfolder of `-Tmp`, removed in a `finally`:
   `$Fixtures = $Tmp; $Tmp = New-TestFolder $Tmp '<name>'; try { ... } finally { Remove-TestWorkFolder $Tmp }` (read
   fixture modules such as `r0.oml` from `$Fixtures`). Remove folders with `Remove-TestFolder`, never `Remove-Item -Recurse`
   on a tree that may hold a junction or symlink. Call `Require-TestFile` for a module the check needs. Run
   `tests/regress.ps1 -KeepTmp` to keep the subfolder (screenshots, reports) for a look (a check run by hand: `$global:TestKeepWork = $true`).
7. Make the unit reachable from `tests/affected-map.json` (a rule for its files, or its name in a rule's `units`). `affected-map-check`
   fails on a tracked file with no rule and on a rule that names a missing unit.

Running the suite while you work:

```powershell
pwsh -NoProfile -File tests/regress.ps1 -Only edits-check          # one unit, plus the units it waits for (-After)
pwsh -NoProfile -File tests/regress.ps1 -Only edits-check -Warm    # the same through warm workers
pwsh -NoProfile -File tests/regress.ps1 -Warm -Throttle 8          # every unit, warm: the fast development run
pwsh -NoProfile -File tests/regress.ps1 -Smoke -Warm               # the quick tier, warm
```

For a change, `pwsh -NoProfile -File tests/affected.ps1 -Run` picks the units that cover the changed files, uncommitted
ones included, from `tests/affected-map.json`, and runs them with `-Only`. Add `-Base <rev>` to compare with a revision
other than the upstream merge-base, or `-Json` to print the plan. A changed file that no rule covers selects the full
suite and is named.

`-Warm` runs the units' oml commands through warm workers (a command takes about 0.1 s instead of 2.4 s) with the
default pool of 2. `-WarmWorkers N` raises it, but six units that assume no project config above them then fail, so it
is off by default. Units that test a fresh process stay cold: they are listed in `$coldUnits` (today `timings-check`).
Add a unit to that list only when it fails warm and passes cold because it checks fresh-process behavior; when only the
test's own assumption is wrong, fix the test. A run with `-Only`, `-Warm`, `-Smoke` or `-Tier fast|timing` never records a pass for
`release.ps1`.

## Add a feature

Playbooks, in [docs/tech/adding-features.md](docs/tech/adding-features.md): a launcher command, a Core command, a spec key,
a check rule, an MCP tool, a dashboard page, a studio tool, a Spec Kit change, and changing output safely.
[docs/tech/where-to-change.md](docs/tech/where-to-change.md) maps each kind of change to its files and tests.
See [the Model API reference](skill/reference/model-api.md) before changing model construction.

## Benchmarks

`tests/bench/` holds the reproducible benchmarks behind [BENCHMARKS.md](docs/BENCHMARKS.md): the OutSystems MCP side
against `oml`, run through Claude Code. A run uses real API usage and needs Service Studio for the MCP side, so it is
not part of the regression suite. Read [tests/bench/README.md](tests/bench/README.md) before you run it, and use `-DryRun`
first to check the plan.

For startup and size, use `tests/golden/measure-baseline.ps1` (interleaved builds, medians); see the Measure section of
[docs/tech/testing-and-debugging.md](docs/tech/testing-and-debugging.md#measure).

### Memory speed

`oml memory bench <new folder> --records 100000` writes a synthetic store and prints recall times without the index cache,
with a rebuild of it, and with it. `tests/memory-check.ps1` runs it at 1k, 10k and 100k records and prints the numbers; the
table in `skill/reference/commands.md` ("Memory", "Speed") comes from such a run. When you change the record layout, the
hash or the search fields, update the format table there and the layout constants at the top of `memory-check.ps1`, which
recomputes the hash chain outside the C# code.

## Releasing

The full steps and what `release.ps1` checks are in [docs/tech/fork-and-release.md](docs/tech/fork-and-release.md). Short
form: raise `<Version>` in `src/Directory.Build.props`, add a matching `## <version>` section to `CHANGELOG.md`, commit on
a branch with a clean tree, run the full suite on that commit, then:

```powershell
pwsh -NoProfile -File ./release.ps1
```

It writes the zip, SHA-256 checksum and `release-notes.md` to the ignored `dist/` and prints the exact tag, push and GitHub
CLI commands for you to run. `-Publish` shows the repository, tag and files and asks you to type the tag; it needs an
authenticated `gh` CLI. Never use `-Publish` in tests. Push and publish only when the owner says so.

## Rules

- Add no new dependencies without the owner's yes.
- Never edit OML XML. Use the typed model API.
- Use generic interface and descriptor discovery instead of hard-coded concrete classes or descriptor GUIDs.
- Never swallow model errors or reflection failures. Report the failed operation and its context.
- Create elements and references before binding expressions.
- Bind arguments by parameter name, never by position.
- Refuse silent renames. Reuse existing elements without changing unrelated content.
- Validate before saving and after reopening. Preserve the source file during development.
- Run one model-edit job per process: model providers and plugin registries are global singletons.
- Do not redistribute Service Studio assemblies or bypass IPP and licensing checks.
- Keep credentials out of fixtures, logs and reports.

Code style, analyzers and comments: [docs/tech/conventions.md](docs/tech/conventions.md). Mistakes to avoid:
[docs/tech/traps.md](docs/tech/traps.md).

## Report a bug

Include:

- The command and its exit code.
- The output of `oml version`.
- The spec that reproduces the problem.
- The complete JSON output, including validation errors and warnings.
- The expected result and the actual result.
- The module kind, required references, and a shareable source file if company policy permits.

Remove credentials and confidential data before sharing a report. Keep error message texts and element paths unchanged
when possible.

## Website

Open `docs/index.html` in a browser to preview the site. It uses plain HTML, CSS and JavaScript. No website build is needed.

To regenerate the architecture demo, remove the existing `docs/architecture-demo.html` first (the renderer refuses
overwrites). Run from the repository root:

```powershell
$env:PATH="$env:USERPROFILE\.dotnet;$env:PATH"
dotnet build src -c Release
src\bin\Release\net10.0\oml.exe architecture-render tests\architecture-sample.json docs\architecture-demo.html
```

The demo uses the CLI's own page template and the checked-in sample. It needs no model command or server connection. Keep
its license notice. The demo keeps a "Back to oml" link that is added to the generated header, not to the template. Add it
again after each regeneration:

```powershell
$f = 'docs\architecture-demo.html'
(Get-Content -Raw $f).Replace('<header><div class="mark"', '<header><a href="index.html" style="color:inherit;text-underline-offset:3px">Back to oml</a><div class="mark"') | Set-Content -NoNewline -Encoding utf8 $f
```

The page and `src/Core/Checks/ArchitectureLayout.cs` run the same layout algorithm, one in JavaScript and one in C#. Change
them together: see [docs/tech/architecture.md](docs/tech/architecture.md#9-the-architecture-page).

GitHub Pages serves `docs/` from `main`. Configure Settings, Pages, Deploy from a branch, main, /docs.
