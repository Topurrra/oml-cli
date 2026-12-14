# Playbooks

[Back to the map](README.md). Each playbook lists the steps in order, then the check that proves it. Paths are from the
repository root. Run checks in a clone outside the repository ([testing-and-debugging.md](testing-and-debugging.md)).

## Add a launcher command (no Service Studio)

1. Write the handler in `src/<Feature>/`, namespace `OmlCli.<Feature>`. Take `string[]`, return the exit code. Throw
   `CommandException` ([src/Cli/CommandRunner.cs](../../src/Cli/CommandRunner.cs)) for a usage or path problem; read
   options with `OptionReader` ([src/Cli/OptionReader.cs](../../src/Cli/OptionReader.cs)).
2. Add one `new Cmd(...)` entry to `CommandTable.All` in [src/Cli/CommandTable.cs](../../src/Cli/CommandTable.cs). Fields:
   `NoTimings`, `OwnHelp`, `Hidden`, `Mcp`, `Warm` ([architecture.md](architecture.md#5-how-a-command-is-classified)). If
   your folder is named like your class, alias the class at the top of that file (as `Migrate` is).
3. Add the usage lines to `Text` in [src/Shared/CliUsage.Text.cs](../../src/Shared/CliUsage.Text.cs), and the command to
   the overview in the same file. Run `oml commands --check`: it lists every mismatch.
4. MCP: set `Mcp` on the entry. If a subcommand or option writes or reaches Service Studio, add a rule to
   `McpToolsOfLine`. If a read command writes a file, either it takes a `WriteOptions` option or it goes in
   `WritesByDefault`.
5. Any project switch goes through `ProjectConfig.Concern`, never `oml-config.json` directly
   ([safety-and-gates.md](safety-and-gates.md)).
6. Document it in [skill/reference/commands.md](../../skill/reference/commands.md) under its own `##` section. `oml doc
   commands#<section>` serves it, and `doc-check` budgets its size.
7. Dashboard cookbook: `dashboard-check` requires `src/Dashboard/web/data/cookbook.js` to list every command of
   `oml help --all`.
8. Goldens: add `tests/golden/<command>.json` with `--help`, one argument error and one success path (format below).
9. Add a regress unit for behavior: `tests/<name>-check.ps1` and a `Unit` block in `tests/regress.ps1`
   ([CONTRIBUTING.md](../../CONTRIBUTING.md#adding-a-regression-check)).
10. Add a rule for new paths to `tests/affected-map.json`.

Proof: `commands-check`, `golden-check`, `doc-check`, `affected-map-check`, your unit.

## Add a Core command

1. Write `static int? CmdX(List<string> args)` in a partial of `Cli` under `src/Core/Commands/` (`Commands.Read.cs`,
   `Commands.Change.cs`, `Commands.Studio.cs`, `Commands.Assets.cs`, ...).
2. Register it in the `Dispatch` dictionary in [src/Core/Commands/Cli.cs](../../src/Core/Commands/Cli.cs).
3. Add a `CommandTable` entry with `Run: null` (the table lists it for MCP and warm rules) and the usage lines, as above.
4. `Cli.Run` asks `Cli.Gate` for every route; you add nothing. If the command may run from the dashboard, add it to
   `DashboardAllowed` in `Commands.Run.cs`, but only a read command.
5. If it needs a Model API member that older or newer Service Studio builds may lack, add a probe to
   [src/Core/Commands/SelfTest.cs](../../src/Core/Commands/SelfTest.cs), and use `Reflect` for the call.
6. Fixture and unit: apply a fixture that exercises it, check the saved module after reopening, and add refusal cases.

Proof: as above, plus `selftest`.

## Add a spec key

1. Add the property to its record: root keys in `Spec` ([src/Core/Specs/Apply.cs](../../src/Core/Specs/Apply.cs)),
   screens in `ScreenSpec` (`src/Core/Authoring/Builder.cs`), or another record in `src/Core/Specs/` or
   `src/Core/Authoring/`.
2. Implement the apply logic in `src/Core/Authoring/` (`Builder` is one partial class: add a file, do not split it by
   topic into another class). Create elements and references before binding expressions. Bind arguments by name.
   `Authoring` sits below `Specs`: `Apply` passes a root key's value to the `Builder`, which never names `Spec`.
3. Keep the production rules: [src/Core/Authoring/ProductionRules.cs](../../src/Core/Authoring/ProductionRules.cs)
   decides what needs `--user-approved` or is refused.
4. Make `oml spec check` know it: `src/Specs/SpecCheck*.cs` and `src/Core/Authoring/SpecHelp.cs`. If `SpecShapes` names a
   new record type, add it to `CoreEntry.SpecRecord`.
5. Document it in [skill/reference/spec.md](../../skill/reference/spec.md) with limits and an example, and in the
   "Spec keys" index of that file. The file is embedded as `OmlCli.spec.md`.
6. Add a fixture `tests/<name>.json` and the unit that applies it (see `tests/logic.json`, `tests/edits.json`).

Proof: `spec-check`, `model-ops-check`, your fixture unit, `selftest`, `doc-check`.

## Add a check rule (`oml check`)

1. Add a `Rule` to the list in [src/Shared/Checks/CheckCatalog.cs](../../src/Shared/Checks/CheckCatalog.cs): id, category,
   severity, title, detail, fix, the Code Quality pattern name (empty if none; never a guess), options with defaults.
2. A rule that is not in the `Classic` set is off by default, whatever `Enabled` says. That is the contract: the 36
   rules of oml 2.2.2 keep their defaults and every later rule is opt-in (`--all-rules`, or `"allRules": true` in the
   rules file). Do not add a new rule to `Classic`.
3. Implement it in `src/Core/Checks/CheckRules*.cs`, in the file for its category (`CheckRules.Module.cs`,
   `CheckRulesArchitecture2.cs`, `CheckRulesCodeQuality.cs`, `CheckRulesMobile.cs`, `CheckRulesPractice.cs`,
   `CheckRulesStudio.cs`). Report with `s.Add("<id>", element, message)`; read options with `s.Option(id, name)`.
4. Add a failing case to a `tests/check-*-bad.json` fixture and a clean case to the matching `-clean.json`, and assert
   both in `tests/check-check.ps1`.
5. Do not edit `check-golden-check.ps1`'s list of 36 ids; that test fails if a new rule changes a default.

Proof: `check-check`, `check-golden-check`, `check-page-check`, `doc-check`.

## Add an MCP tool

`oml mcp` has three tools and no more: `read`, `write`, `gated`. A new capability is a command that one of them runs,
so use the command playbook and step 4 there. Rules of thumb:

- A command that only reads is `read`. One that writes a file is `write`. One that changes a person's environment, or
  needs a person's yes, is `gated`.
- `tests/mcp-check.ps1` and `tests/gate-check.ps1` exercise all three tools. The tool list in the server's
  description is built from the table; do not edit it by hand.

The studio add-on is a second MCP server, inside Service Studio. To add a tool there:

1. Add the tool (schema and handler) in `studio/src/Tools.Read.cs` for a read, or `Tools.Actions.cs` for a change.
2. Put the Service Studio access in `studio/src/Studio.*.cs`, found by name through `Reflect`; no compile-time
   reference to a Service Studio assembly. A tool that changes something goes through the guard in `Studio.Guard.cs`.
3. If it is a verb of `oml studio`, add the launcher side in `src/Studio/` and the verb in `CliUsage`.
4. `studio/tests/smoke.ps1` asserts the tool count and names: update it, and add a fake-host case in
   `studio/tests/fake-host/` for new behavior.

## Add a dashboard page

The dashboard is for looking. It must not run `install`, `publish`, `references`, `apply` or `batch`.

1. If the page needs data from the server, add a handler in `src/Dashboard/DashboardApi*.cs` and a case in the route
   `switch` of `DashboardApi.Api`. Check input with `ModuleFile`, `UserPath`, `ElementName`; run commands only through
   `Oml(...)` ([src/Dashboard/Dashboard.Exec.cs](../../src/Dashboard/Dashboard.Exec.cs)). Files a person keeps go to
   `NewWorkFolder(...)`.
2. Add `src/Dashboard/web/pages/<id>.js` exporting `render(main, ctx)`. Register it in `pages/index.js` with
   `{ id, group, title, description, icon, load }`; `load` is a dynamic import.
3. Put its id in a group in `web/nav.js` (the only place that sets the sidebar), and add an icon path under the same
   name to `ICONS` in `web/core/dom.js`.
4. A new `web/` sub-folder needs an `EmbeddedResource` line in `src/OmlCli.csproj`; files in the existing ones are
   picked up. Rebuild after any change: the files are embedded (a Debug build serves them from the folder).
5. Use the shared widgets in `web/core/` (`table.js`, `popup.js`, `picker.js`, `ui.js`) so pages look alike. No
   framework, no dependency, no inline script (the page's content-security policy is `script-src 'self'`). Keep files
   under 400 lines (convention in `web/readme.md`).
6. Add a check to `tests/dashboard-check.ps1` and run it with `-KeepTmp` (or `regress.ps1 -Only dashboard-check -KeepTmp`) to keep the screenshots
   in `tmp/dashboard-<id>/`. Look at them in light and dark.

Proof: `dashboard-check`. It also compares the sidebar with `nav.js` and the served files with the embedded ones.

## Change output safely

Every command's `--help`, one argument error and one success path are recorded in `tests/golden/<command>.json`
(stdout, stderr, exit code) and compared byte for byte by `golden-check`. A normaliser
([tests/golden-lib.ps1](../../tests/golden-lib.ps1)) masks only what varies: paths, version, times, sizes, hashes, GUIDs,
the machine name. Its rules are listed in the header of [tests/golden-check.ps1](../../tests/golden-check.ps1).

When `golden-check` fails:

1. Read the diff it prints. Decide: is the new output what you meant?
2. If it is not, fix the code. Never re-record to make a red check green.
3. If it is, re-record only that command: `pwsh -NoProfile -File tests/golden-check.ps1 -Update -Only <command>`.
   Then read `git diff tests/golden` line by line before you commit. The commit message says why the output changed.
4. Run `culture-check`. It runs the same commands under tr-TR, de-DE and ar-SA and fails on a difference that is not
   in [tests/golden/culture-known.txt](../../tests/golden/culture-known.txt). Fix the code (ordinal or invariant
   comparison and formatting) rather than adding to that file.
5. A change to JSON key names or order, or to an exit code, is a change to a contract that agents read. Say so in
   `CHANGELOG.md`.

The fixture modules are committed in `tests/golden/fixtures`, because a module made by `oml new` has a random key and
some outputs depend on it. `-RebuildFixtures` remakes them (after a Service Studio update); then re-record everything
once and review the diff.

## Change the Spec Kit extension

1. Keep `speckit/extension.yml` at `schema_version: "1.0"` with `extension.version` equal to the oml version in
   `src/Directory.Build.props`.
2. Rules enforced by `tests/speckit-check.ps1` on `speckit/commands/*.md`: at most 600 tokens a file (characters / 4),
   plain ASCII, no all-caps emphasis words (`NEVER`, `ALWAYS`, `MUST`, `IMPORTANT`), every `oml` command word and
   `--flag` exists in `oml help --all`, and the JSON payload is called "oml change files", never "oml spec file".
3. Proof: `speckit-check`. To try it live: `specify extension add --dev ./speckit`.
