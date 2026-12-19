# Safety, gates and crashes

[Maintainer guide](README.md)

Trace each operation from its configuration check to the code that performs it. When changing an approval, file access or process boundary, run the corresponding checks on every affected route.

## Config gates: `ProjectConfig.Concern`

- Project switches (`commands.*`, `checks.*`, `ui.*`, `hooks.*`, `autoApprove.*`, `memory.*`, `performance.*` and
  others) live in `.oml/oml-config.json`. The code is in [src/Project/ProjectConfig.Gate.cs](../../src/Project/ProjectConfig.Gate.cs)
  and the other `ProjectConfig.*.cs` files.
- A decision reads every project the command line could concern (`GateFolders`: the folder oml started in, plus any
  `--dir` or file argument) through `ProjectConfig.Concern`. A command is refused if any of them turns it off.
- The gate fails closed. A profile that cannot be read refuses the gated commands.
- A switch that turns something on is absolute: only a person turns it on. An agent cannot do it with `oml config
  set`, `--ask`, a preset or a made-up dashboard proof. Turning one off is allowed.
- The refusal is JSON with `error`, `setting` and `next`, exit 2.
- Where the gate runs: the CLI (`ProjectConfig.Adjust` in `Program.DispatchCommand`), and for Core commands `Cli.Gate`
  (the launcher's `ProjectConfig.GateJson`, handed over in `CoreHost`). `oml batch`, `oml mcp`, warm workers and the
  dashboard all pass `Cli.Run`, so the gate is in one place. The dashboard also has `DashboardAllowed`
  (`src/Core/Commands/Commands.Run.cs`), a second lock on the same door.
- `--no-profile` skips the profile for the commands that allow it, but never the `commands.*` gate.

[tests/gate-check.ps1](../../tests/gate-check.ps1) does two things:

1. It switches each `commands.*` setting off in a temporary project and proves that the command is refused through the
   CLI, `--no-profile`, `oml batch`, `oml mcp` (all three tools), `oml code` and the dashboard.
2. It scans `src/` and fails if a source file reads a profile switch outside `ProjectConfig.Concern`. A read that
   decides nothing (a folder list, a default size) is allowed per file, with a reason, in `$holders` and `$readers`
   in that script. If you move or rename a listed file, update the script in the same commit. If you add a new read of
   a setting, route it through `Concern`; add to the lists only when the value decides nothing.

## Service Studio launch guard

[src/Shared/Studio/](../../src/Shared/Studio) (`StudioLaunch*.cs`, `StudioPermit.cs`). A launch of Service Studio by oml
must pass three rules:

1. A person is present, or a permit exists. `oml studio permit` makes a permit for one environment, for at most 24
   hours, and only from an interactive terminal.
2. One launch at a time.
3. At most 3 new launches in 10 minutes (`StudioLaunch.LaunchLimit`, `LaunchWindow`).

Every launch is logged. Tests never touch the real record: regress gives each unit its own `TEMP` and
`LOCALAPPDATA`, and at the end compares the machine's launch record, permit and permit log before and after. The claims
that need a real Service Studio are in [tests/live-pass.md](../../tests/live-pass.md); run them by hand before a release that touches the guard.

## Self-test

[src/Core/Commands/SelfTest.cs](../../src/Core/Commands/SelfTest.cs). It probes the installed Service Studio's Model
API once per (oml build, Service Studio build) and records the result in `selftest-passed.txt` under oml's state
folder (`Locations.SelfTestRecord`). `Cli.Run` runs it before `new`, `inspect`, `validate`, `apply`, `tidy` and
`install`. A Service Studio update that breaks something fails here with a message, not halfway through an edit.
A warm worker serves nothing until the record holds its build; on a fresh state folder it runs the self-test itself
first, and a build that fails gets no worker. The hidden `--selftest-limit` bounds the run in tests, and a self-test that passes its
limit fails the call, not the server. `oml doctor --selftest --show` prints the report.

## Crash guard

[src/Cli/CrashGuard.cs](../../src/Cli/CrashGuard.cs), installed first in `Program.Main`, before any Service Studio
assembly can install its own handler. An unhandled exception becomes one JSON line on stderr and exit code 4
(`CrashGuard.ExitCode`). Exit 1 means findings, and 2 a usage or path problem, so a crash never looks like a finding.
`--debug` prints the stack. `tests/crash-check.ps1` runs the hidden `oml crash-test` and asserts that the first
`UnhandledException` subscriber is `OmlCli.Cli.CrashGuard::*`: rename the class or namespace and update that string.

## Production rules in `apply`

[skill/rules.md](../../skill/rules.md) has 11 rules. `oml apply` enforces those marked `(enforced)` in
[src/Core/Authoring/ProductionRules.cs](../../src/Core/Authoring/ProductionRules.cs):

- Rule 2: deleting an entity or attribute, retyping or renaming an attribute, or making an entity again is always refused.
- Rule 3: deleting any other element needs `--user-approved` (`needsApproval` otherwise).
- Rules 5 and 6: a change that can lose data (shorter length, new mandatory setting) and SQL that changes data need
  `--user-approved`.
- Rule 4 (breaking public signatures) and 7 (security) are reported, not refused.

`--user-approved` is a `gated` call for `oml mcp`: a person says yes. `install`, `publish` and `references` need a
person's yes too, unless `autoApprove.*` gives it in advance. `skill/AGENTS.md` repeats the rules for agents and
`doc-check` compares the two; edit both.

## Read-only platform applications

OutSystems' own applications (System Components, Users, OutSystems UI, Charts, Templates and others) are never changed
by oml. The list is [src/Data/platform-apps.json](../../src/Data/platform-apps.json), read by
`src/Shared/PlatformApps.cs`, plus Service Studio's own ownership predicates (`src/Core/StudioLink/StudioPredicates.cs`).
`src/Core/Models/PlatformGuard.cs` refuses the change. Checks: `platform-guard-check`, `oap-check`.

## Agent hooks

`oml hooks check|session|stop` run before and after an agent's tool calls. They are taken at the top of `Program.Run`
and write no usage-log line, so a hook costs no file write or lock. Their installation is `src/Skills/AgentHooks*.cs`
(checks: `hooks-check`, `agents-check`).
