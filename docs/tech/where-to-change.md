# Where to change what

[Back to the map](README.md). Find the row for your change, touch those files, run those tests. The test names are
regress units (`pwsh -NoProfile -File tests/regress.ps1 -Only <unit>`) unless marked otherwise.
`tests/affected.ps1 -Run` picks units from [tests/affected-map.json](../../tests/affected-map.json) for you; this table
is the human version, and the map is the authority.

Every change also runs the units in the map's `always` list: `affected-map-check`, `structure-check`, `doc-check`,
`prompts-check`, `doc-read-check`, `spec-check`, `skills-check`, `format-check`, `golden-check`, `unit-tests`.

| I want to... | Files to touch | Tests that prove it |
|---|---|---|
| Add a launcher command | A handler in `src/<Feature>/`; one entry in [src/Cli/CommandTable.cs](../../src/Cli/CommandTable.cs); usage lines in [src/Shared/CliUsage.Text.cs](../../src/Shared/CliUsage.Text.cs); a section in [skill/reference/commands.md](../../skill/reference/commands.md); a golden file; a rule in `tests/affected-map.json` | `commands-check`, `golden-check`, `doc-check`, `affected-map-check`, a `*-check` unit of your own |
| Add a Core command (needs the model) | A `Cmd...` handler in a `Commands.*.cs` partial of `Cli`; its key in the `Dispatch` dictionary in [src/Core/Commands/Cli.cs](../../src/Core/Commands/Cli.cs); a `CommandTable` entry with `Run: null`; usage lines; a self-test step if it needs a new Model API member | as above, plus `selftest` |
| Change a command's output | The handler, then re-record only the golden of that command ([adding-features.md](adding-features.md#change-output-safely)) | `golden-check`, `culture-check`, the command's own unit |
| Change `--help` or a usage line | [src/Shared/CliUsage.Text.cs](../../src/Shared/CliUsage.Text.cs) (and `CliUsage.cs` for the logic) | `commands-check`, `golden-check` (the help case of every affected command), `doc-check` (help size budget) |
| Expose a command through `oml mcp` | `Mcp:` on its `CommandTable` entry; `McpToolsOfLine`, `WriteOptions`, `WritesByDefault` in the same file | `mcp-check`, `gate-check`, `select-check`, `out-check` |
| Let a command run in a warm worker | `Warm: true` on its entry; the exceptions in `CommandTable.Warms` | `warm-check` |
| Add a spec key | The record in `src/Core/Specs/Apply.cs` (or `Builder.cs` for screens); the apply code in `src/Core/Authoring/`; `src/Specs/SpecCheck*.cs`; `src/Core/Authoring/SpecHelp.cs`; [skill/reference/spec.md](../../skill/reference/spec.md); `CoreEntry.SpecRecord` if `oml spec check` reads the new record by name | `spec-check`, `model-ops-check`, a fixture (`tests/*.json`) applied by a regress unit, `selftest` |
| Add or change a check rule | [src/Shared/Checks/CheckCatalog.cs](../../src/Shared/Checks/CheckCatalog.cs) (id, severity, text, options); the rule in `src/Core/Checks/CheckRules*.cs`; fixtures `tests/check-*-bad.json` and `-clean.json` | `check-check`, `check-golden-check`, `check-page-check`, `doc-check` |
| Change production rules (what `apply` refuses) | `src/Core/Authoring/ProductionRules*.cs`; [skill/rules.md](../../skill/rules.md) and `skill/AGENTS.md` (they must say the same) | `rules-check-1` to `rules-check-4`, `sql-delete-check`, `doc-check` |
| Change a gate or a `commands.*` switch | `src/Project/ProjectConfig.Gate.cs`, `ProjectConfig.Settings.cs` | `gate-check`, `config-check`, `badinput-check` |
| Add a project setting | `src/Project/ProjectConfig.Settings.cs`; [docs/oml-config.example.jsonc](../oml-config.example.jsonc); `src/Project/config-defaults.json` if a default changes between versions | `config-check`, `doc-check`, `hooks-check` |
| Add a dashboard page | `src/Dashboard/DashboardApi*.cs` (if it needs the server); `src/Dashboard/web/pages/<id>.js`, `pages/index.js`, `nav.js`, `core/dom.js` (`ICONS`); `web/data/cookbook.js` for a new command | `dashboard-check` |
| Add a studio add-on tool | `studio/src/Tools.Read.cs` or `Tools.Actions.cs`; the logic in `studio/src/Studio.*.cs`; the CLI verb in `src/Studio/`; usage text | `studio-addin-smoke` (it counts tools), `studio-addin-check`, `studio-check`; `studio/tests/smoke.ps1` and `studio/tests/servicestudio-check.ps1` (the second needs Service Studio installed) |
| Change the architecture page or layout | `src/Core/Checks/ArchitectureLayout.cs` **and** the script in `architecture-template.html` | `architecture-page-check`, `architecture-check`, `describe-check` |
| Change the review page | `src/Core/Reviews/`, `review-template.html` | `review-check`, `review-page-check` |
| Use a type across `src/Core/Authoring`, `Checks` and `Specs` | Only downward (`Authoring` <- `Checks` <- `Specs`): move a shared type down to `Authoring`, or pass the values in as parameters | `structure-check` |
| Change the Traditional to Reactive migration | `src/Migrate/`, `src/Data/ui-library-map.json` | `migrate-check`, `traditional-check`, `ui-update-check` |
| Change `oml doc`, search or the document parser | `src/Docs/`, `src/Shared/Search/`, `src/OmlSearch/`, `src/OmlDoc/` | `doc-check`, `doc-read-check`, `search-check`, `parsers-check`, `library-check` |
| Change `oml memory` | `src/Memory/`, `src/OmlMemory/` | `memory-check` (also times 1k, 10k and 100k records) |
| Change `oml code` | `src/CodeHost/`, `src/Cli/CodeMode.cs`, `codemode/`, `src/OmlCodeMode/` | `code-check`, `gate-check`, `mcp-check` |
| Change `oml browser` | `src/Qa/` | `qa-check`, `qa-replay-check`, `qa-attach-check`, `browser-*-check` |
| Change the agent skill text | `skill/` (also embedded; sizes are budgeted) | `doc-check`, `agents-check`, `skills-check`, `prompts-check` |
| Change the Spec Kit extension | `speckit/` | `speckit-check` |
| Change the build, SDK or analyzers | `Directory.Build.props`, `src/Directory.Build.props`, `global.json`, `.editorconfig`, project files | The map sends these to the full suite (`*`) |
| Change a test or a fixture | The file | The unit that runs or reads it (the map selects it); a file nothing covers selects the full suite |
| Change these docs | `docs/tech/**`, `docs/ARCHITECTURE.md`, `CONTRIBUTING.md` | `doc-check`, `prompts-check` (relative links in the files it reads) |

## Reading the map

- Rules are checked in order; the first rule that matches a file is used.
- A rule has `paths` (globs, `**` crosses folders), `units`, `sets` (named groups of units), and `why`.
- An empty `units` list says on purpose that no unit covers the path.
- A new file under an existing glob needs no change. A new folder or file kind needs a rule, or
  `affected-map-check` fails and `affected.ps1` runs the full suite.
- A rule that matches no tracked file is dead, and `affected-map-check` fails on it.
