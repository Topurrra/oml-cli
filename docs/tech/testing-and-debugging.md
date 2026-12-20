# Testing, measuring and debugging

[Maintainer guide](README.md)

Build with `dotnet build src/OmlCli.csproj -c Release`. Unless noted otherwise, each test name below is a unit you can select in `tests/regress.ps1`.

## The test layers

| Layer | Where | What it covers | Run |
|---|---|---|---|
| Unit tests | [tests/OmlCli.Tests](../../tests/OmlCli.Tests) | Pure logic: parsers, config, map queries, migrate decisions, shared helpers. xUnit v3 on Microsoft.Testing.Platform (set in [global.json](../../global.json); no VSTest packages). The `WithStudio` tests run the engine on the installed Service Studio's model and skip with a reason when it is missing. | `dotnet test tests/OmlCli.Tests -c Release` |
| Goldens | [tests/golden/](../../tests/golden) | stdout, stderr and exit code of every command's `--help`, one argument error and one success path, byte for byte. About 340 cases in 56 files at the time of writing; the run prints the exact count. | `pwsh -NoProfile -File tests/golden-check.ps1` |
| Culture | [tests/culture-check.ps1](../../tests/culture-check.ps1) | The same commands under the invariant culture, tr-TR, de-DE and ar-SA. The culture is set by a startup hook built from `tests/golden/culture-hook`, in the child process only. | unit `culture-check` |
| Regress units | `tests/*-check.ps1`, `tests/*.json` fixtures | Behavior of commands on real modules, the dashboard, MCP, warm workers, the studio mocks, the pages in a headless browser. About 140 units. | `tests/regress.ps1` |
| Studio add-on | [studio/tests/](../../studio/tests) | The hook and add-on in a fake `ServiceStudio` process (`smoke.ps1`), the flow layout against `positions.txt`, the installed Service Studio's assemblies (`servicestudio-check.ps1`). | `pwsh -NoProfile -File studio/tests/smoke.ps1` |
| Structure | [tests/structure-check.ps1](../../tests/structure-check.ps1) | Assembly references, no file compiled twice, namespace = folder, a Core command runs through `ICoreEntry`. | unit `structure-check` |
| Format | [tests/format-check.ps1](../../tests/format-check.ps1) | `dotnet format whitespace` and `style` on `oml-cli.slnx`. | unit `format-check` |
| Map | [tests/affected-map-check.ps1](../../tests/affected-map-check.ps1) | Every tracked file has a rule, every unit named exists, no dead rule. | unit `affected-map-check` |

## Fast checks before a commit

```powershell
pwsh -NoProfile -File scripts/ci-check.ps1
```

[scripts/ci-check.ps1](../../scripts/ci-check.ps1) runs, in order: build the launcher, build the studio bridge,
`dotnet test tests/OmlCli.Tests`, `studio/tests/smoke.ps1`, `format-check`, `structure-check`, `affected-map-check`. It
does not run `golden-check`: run that yourself when output could change.

### Check cached maps without opening Service Studio

With a built launcher, run these checks from the repository root. Replace the executable path if you are testing a release.

```powershell
$oml = (Resolve-Path .\src\bin\Release\net10.0\oml.exe).Path
pwsh -NoProfile -File tests/map-check.ps1 -Oml $oml -Tmp $env:TEMP -CachedOnly
pwsh -NoProfile -File tests/impact-check.ps1 -Oml $oml -Tmp $env:TEMP
```

The cached fixtures cover cross-module timers, duplicate inputs, REST method names and the resulting test recommendations. Run `map-check.ps1` again without `-CachedOnly` on a machine with Service Studio 11 to verify module extraction and rebuilds.

### Check Code Mode without Service Studio

Use Python 3.9 or newer and a launcher with the matching `codemode` folder. This checks waiting, cancellation, Unicode logs and result storage on the C# and Python hosts.

```powershell
pwsh -NoProfile -File tests/code-check.ps1 -Oml $oml -Tmp $env:TEMP -RuntimeOnly
```

The full `code-check.ps1` suite also runs these checks before creating a test module.

## Run the regress suite

`tests/regress.ps1` builds `src/` first, then runs units in parallel. Each unit runs in its own `pwsh` job with its own
folder `tmp/<unit>` and its own `TEMP`, `APPDATA` and `LOCALAPPDATA`. It clears the `OML_*` variables that carry a
setting. It writes a run config (`.oml/oml-config.json` with warm workers off and the usage log off) at the repository
root and removes it at the end.

**Run it in a clone outside the repository.** It stops if any folder above the run has `.oml/oml-config.json`, because
that profile would apply to every unit. A git worktree below the repository sees the repository's `.oml/`, so it stops
there too.

```powershell
git clone C:\path\to\oml-cli C:\Temp\oml-clone
cd C:\Temp\oml-clone
git checkout <your commit>
Remove-Item -Recurse -Force .oml -ErrorAction SilentlyContinue
pwsh -NoProfile -File tests/regress.ps1 -Only doc-check
```

Switches:

| Switch | Effect |
|---|---|
| (none) | Every unit, all cold. About 24 minutes on a quiet 32-thread machine, 36 on a busy one (the sum of the unit times is 7.8 hours; check-check, paths-check, recipes-check, model-ops-check and reapply-check take 5 to 8 minutes each); the last run's times are in `%LOCALAPPDATA%\oml-cli\regress-times.json`, longest units start first. A pass on a clean tree is recorded for `release.ps1`. |
| `-Only a,b` | Those units plus the units they wait for (`-After`). An unknown name lists the closest names. |
| `-Tier fast` | The units of `$fastUnits` (61 with what they wait for: unit tests, goldens, apply fixtures, structure, format, affected map, and the quick text, spec, config and map checks), timing assertions off. About 2 minutes on a 32-thread machine (100 to 145 s measured). Run it for every change. |
| `-Tier timing` | Only the units of `$timingUnits`, one at a time, with their timing assertions on. About 8 minutes (browser-e2e-check is 3 of them). Run it alone on a quiet machine; a timing failure under load means nothing until it fails here too. |
| `-Tier full` | The default: every unit, behaviour and timing. |
| `-Smoke` | The older quick tier (`$smokeUnits` in the script), with the real applications of `corpus.txt`. |
| `-Warm` | Units use warm workers (a command takes about 0.1 s instead of 2.4 s) except `$coldUnits` (today: `timings-check`). The fast development run. |
| `-Throttle N` | Units at once. Default: half the logical processors, 4 to 16. |
| `-UnitMinutes N` | Time limit per unit (default 30). A unit past it is stopped and fails. |

`-Only`, `-Warm`, `-Smoke` and `-Tier fast|timing` never record a pass for the release. Only a default run does.

A timing assertion (a duration, "faster than", a budget in ms) lives in a check script behind its `-Parts` parameter:
`all` (default, the full run), `functional` (what `-Tier fast` passes: no timing assertion, no timing-only work) or `timing`
(what `-Tier timing` passes). regress.ps1 hands it to the script as a parameter, never as an environment variable. A unit
that takes `-Parts` is listed in `$timingUnits` with what it times; the script stops at start-up if the list and the units
that pass `-Parts` differ. To add a timing assertion, wrap it in `if ($Parts -ne 'functional')`.

Units that share something run at most N at a time (`-Group`): `browser` (3: headless Edge or Chrome and a local port),
`hkcu` (1: a throwaway registry key), `launch` (1: fake Service Studio processes). The reasons are in the header of
`regress.ps1`.

### Pick the units for a change

```powershell
pwsh -NoProfile -File tests/affected.ps1            # the plan for your branch against the merge-base
pwsh -NoProfile -File tests/affected.ps1 -Run       # run it (regress.ps1 -Only <units>)
pwsh -NoProfile -File tests/affected.ps1 -Json      # the plan with the rule behind each unit
```

It reads [tests/affected-map.json](../../tests/affected-map.json). The first rule that matches a changed file wins. A
file that no rule covers selects the full suite and the output names the file. A changed block in `regress.ps1` selects
that unit; a change outside the blocks selects everything. Before a release run the full suite anyway.

## Add a unit

See [CONTRIBUTING.md](../../CONTRIBUTING.md#adding-a-regression-check). Short form: `tests/<name>-check.ps1`, a `Unit`
block in `regress.ps1`, a unit name in the map if the map does not reach it, work only inside `$Tmp`.

## Measure

Rule for the project: every claim about speed, size or memory comes with a number from before and after, from the same
machine and a release build, as medians of several runs.

- **Startup and size:** [tests/golden/measure-baseline.ps1](../../tests/golden/measure-baseline.ps1) compares builds. It
  runs `oml version`, `oml doc --search aggregate` and `oml inspect <fixture> --own`, one fresh process per run, the builds
  and commands interleaved, one untimed round first, warm pool off, own state folders. It prints sizes of every shipped
  DLL and medians and minimums in ms. Build the ReadyToRun version as `release.ps1` does (`dotnet publish ... -r win-x64
  --self-contained false -p:PublishReadyToRun=true`). Compare both builds in the same run with identical build options.
- **Memory engine:** `memory-check` measures 1,000 and 10,000 synthetic records. Use `tests/memory-check.ps1 -Speed`
  to include 100,000 records. See [project memory](project-memory.md) for recall and storage checks.
- **Architecture page:** `architecture-page-check` times rendering of 100 and 300 modules (limit 10 s) and stores crossings.
- **Agent benchmarks:** [tests/bench/](../../tests/bench) uses real API usage and is not part of the suite.
- **Self-time of a command:** `--timings` adds milliseconds per phase to the output of commands that load a module.

Never compare against a number from another day or another load. Run both builds in one script, interleaved.

## Debug

- `--debug` prints the full stack and failure details on stderr. Without it a crash is one JSON line and exit 4.
- `oml doctor` checks the setup. `oml doctor --selftest --show` prints the self-test report.
- A Debug build serves the dashboard's `web/` files from the folder; edit and reload.
- `regress.ps1 -KeepTmp` keeps each check's work folder (screenshots, reports) for a look.
- A killed `regress.ps1` leaves its job hosts and their `oml.exe` children running. Each run records its job hosts (pid and start
  time) in `.regress-jobs.json` at the repository root; the next run stops those that still run, with their child trees, and says so.
- `oml warm status` and `oml warm stop` show and stop warm workers. Stop them after you rebuild.
- `oml commands` prints the command table as JSON, `oml commands --check` validates it.

## Failing checks: cause and fix

| Symptom | Cause | Fix |
|---|---|---|
| `regress.ps1`: "A project profile applies to every unit: ..." | A `.oml/oml-config.json` in the repository or a folder above it (a worktree below the repository counts) | Run from a clone outside the repository and delete the clone's `.oml/` |
| `golden-check` shows a diff | The output changed | [Change output safely](adding-features.md#change-output-safely). Do not re-record to hide it |
| `golden-check` differs on `query` or `review` ordering | A module made by `oml new` has a random key; goldens use the committed fixtures | Use `tests/golden/fixtures`; do not rebuild them without re-recording everything |
| `culture-check` fails | A culture-dependent call reached the output | Use ordinal or invariant comparison and formatting; the analyzers at CA1304, CA1305, CA1310 and CA1862 are warnings in `src/` |
| `gate-check` names a file | A file reads a profile switch itself, or an allowed file moved | Route the read through `ProjectConfig.Concern`, or update `$holders` or `$readers` in the script with a reason |
| `crash-check`: "CrashGuard is not the first UnhandledException subscriber" | The class was renamed or moved, or something subscribes earlier | Keep `CrashGuard.Install()` first in `Main`; update the name in `tests/crash-check.ps1` |
| `timings-check` cannot find a `Before(...)` body | A wrapped signature the script's regex does not match | Keep the regexes tolerant of whitespace inside signatures |
| `structure-check` fails on a namespace | A file's namespace is not its folder | Fix the file; `src/` root files and `src/Dashboard/` are the only exceptions |
| `affected-map-check`: a file matches no rule | New file or folder | Add a rule to the map |
| `format-check` fails | Whitespace or style | `dotnet format whitespace oml-cli.slnx`, then `style`. Run it on the solution: `src/OmlCli.csproj` does not compile `Core` or `Shared` |
| A change does not show in a command | A warm worker from the old build is still running | `oml warm stop`, rebuild in Release |
| `doc-check` fails on a size | A skill file or the usage text grew past its token budget | Shorten it; budgets are at the top of `tests/doc-check.ps1` |
| A dashboard check cannot find Edge or Chrome | No browser | The screenshot part is skipped with a message; the rest runs |
