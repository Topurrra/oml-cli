# Adding & Modifying Features

[Back to Tech Docs](README.md)

Use these checklists whenever you add or extend functionality in `oml-cli`.

## 1. Add a Launcher Command (No Service Studio Needed)

1. Implement the handler in its feature folder under `src/<Feature>/` (namespace `OmlCli.<Feature>`).
2. Register the command in `src/Cli/CommandTable.cs` (`Run`, `When`, `NoTimings`, `OwnHelp`, `Hidden`, `Mcp`, `Warm`).
3. Add its usage line(s) to `src/Shared/CliUsage.cs` (`Text` / `Overview`). Verify with `oml commands --check`.
4. Set MCP exposure via `CommandTable.Mcp` (`read`, `write`, `gated`, or `null`) and any subcommand rules in `src/Mcp/`.
5. Ensure any `commands.*` gate or profile read goes through `ProjectConfig.Concern` (`src/Project/`).
6. Add a golden file `tests/golden/<command>.json` (covering `--help`, an argument error, and a success path) and a regress script `tests/<name>-check.ps1` registered in `tests/regress.ps1`.
7. Add/update the file rule in `tests/affected-map.json` and run `pwsh -NoProfile -File tests/affected-map-check.ps1`.

## 2. Add a Core / Model API Command

1. Add the handler method to a partial of `Cli` in `src/Core/Commands/Commands.<Area>.cs` and register it in `Dispatch` (`src/Core/Commands/Cli.cs`).
2. `Cli.Run` enforces `Cli.Gate` automatically for every route.
3. Add usage lines in `src/Shared/CliUsage.cs` and MCP rules if exposed.
4. If the command relies on new Service Studio Model API properties/methods, add a probe step to `src/Core/Commands/SelfTest.cs`.
5. Add golden cases (`tests/golden/`) and a regress unit (`tests/`).

## 3. Add a New Spec Key (`oml apply` / `oml spec`)

1. Add the record/property in `src/Core/Specs/` (`Spec.cs` / related spec models).
2. Implement the apply logic in `src/Core/Authoring/` (`Apply.*.cs`) and respect production safety rules in `src/Core/Checks/ProductionRules*.cs`.
3. Update `src/Specs/SpecCheck*.cs` and `src/Core/Specs/SpecHelp.cs` so `oml spec check` validates the new key.
4. Document the key in `skill/reference/spec.md` (embedded resource `OmlCli.spec.md`).
5. Add test cases to `tests/spec-check.ps1` / `tests/model-ops-check.ps1`.

## 4. Add a Quality or Architecture Check Rule

1. Register the rule metadata (ID, title, severity, default on/off, fix hint) in `src/Shared/Checks/CheckCatalog.cs`.
2. Implement the rule evaluation in `src/Core/Checks/` (`CheckRules*.cs`).
3. Add unit/regress tests in `tests/check-check.ps1` (or `tests/OmlCli.Tests/`) and update `tests/golden/` if default `check` output changes.

## 5. Add a Service Studio Add-on MCP Tool (`studio/src/`)

1. Add the tool schema and handler in `studio/src/Tools.Read.cs` or `studio/src/Tools.Actions.cs` (and dispatcher in `studio/src/Tools.cs`).
2. Implement the Service Studio reflection logic in `studio/src/Studio.*.cs` (remember: zero compile-time references to Service Studio assemblies; keep lines <= 120 chars; mark read-only vs. mutating tools accurately).
3. Add a CLI wrapper in `src/Studio/StudioBridge*.cs` if exposed via `oml studio <verb>`.
4. Add a fake-host test case in `studio/tests/fake-host/` and an assertion in `studio/tests/smoke.ps1`.

## 6. Add a Dashboard Page or Endpoint (`src/Dashboard/`)

1. Add the HTTP handler in `src/Dashboard/` (never bypass `ProjectConfig.Gate` for gated commands like `pull`!).
2. Add or update ES modules in `src/Dashboard/web/` (embedded at build time as `OmlCli.web.*`).
3. Verify with `tests/dashboard-check.ps1` (`pwsh -NoProfile -File tests/regress.ps1 -Only dashboard-check` in a clean clone).

## 7. Modify the GitHub Spec Kit Extension (`speckit/`)

1. Keep `speckit/extension.yml` aligned with `schema_version: "1.0"` and `extension.version` matching `src/Directory.Build.props` (`oml version`).
2. Follow the rules enforced by `tests/speckit-check.ps1` in `speckit/commands/*.md`:
   - Maximum **600 tokens** per command file (`chars / 4`).
   - **Plain ASCII only** and no all-caps emphasis words (`NEVER`, `ALWAYS`, `MUST`, `IMPORTANT`).
   - Every `` `oml ...` `` command word and `--flag` must exist in `oml help --all`.
   - Call `oml` JSON payloads **"oml change files"** (never "oml spec file" — Spec Kit owns `spec`).
3. Verify with `pwsh -NoProfile -File tests/regress.ps1 -Only speckit-check` in a clean clone, and optionally test live with `specify extension add --dev ./speckit`.
