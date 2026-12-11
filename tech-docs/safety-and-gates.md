# Safety, Gates & Crash Handling

[Back to Tech Docs](README.md)

`oml` is designed so AI agents cannot accidentally corrupt production modules, leak secrets, or hang Service Studio.

## 1. Config Gates (`ProjectConfig.Concern` & `Cli.Gate`)

- Every project-level switch (`commands.*`, `checks.*`, `ui.targets`, `ui.themes`, `hooks.*`) is evaluated in `src/Project/ProjectConfig.Concern.cs`.
- **Fail-closed:** If an `oml-config.json` anywhere above the working directory or `--dir` target is unreadable or invalid, gated commands are refused.
- **No scattered config reads:** `tests/gate-check.ps1` statically scans `src/` to verify that **no source file** reads `oml-config.json` switches outside `ProjectConfig.Concern` unless explicitly allowlisted in `gate-check.ps1` with a justification (e.g., `Docs\DocNotes.cs` for `docs.folders`, `Skills\AgentFiles.cs` for `agents.models.*`).
  - *If you move or rename an allowlisted file, update `tests/gate-check.ps1`!*

## 2. Service Studio Launch Guard (`StudioLaunch` & `StudioPermit`)

Located in `src/Shared/Studio/`:
1. **Presence / Permit:** Requires an interactive user or an explicit `oml studio permit` (valid up to 24h on one environment, created only from an interactive terminal).
2. **Concurrency:** Allows only one Service Studio launch at a time.
3. **Rate limit:** Caps new Service Studio launches at 3 within 10 minutes.

## 3. `SelfTest` Compatibility Probe

Located in `src/Core/Commands/SelfTest.cs`:
- Runs once per `(oml build, Service Studio build)` pair and caches the result in `%LOCALAPPDATA%\oml-cli`.
- Probes the installed Service Studio Model API so incompatible Service Studio upgrades fail fast with a clear message.
- `SelfTest.LimitSeconds` is a reflection/test contract — do not rename it.

## 4. `CrashGuard` (`src/Cli/CrashGuard.cs`)

- Installed at the very top of `Program.Main` before Service Studio's own crash handler can subscribe.
- Unhandled exceptions emit a single JSON error line on stderr and exit with code **4** (usage/path errors exit **2**, findings exit **1**).
- `tests/crash-check.ps1` asserts `OmlCli.Cli.CrashGuard::*` is the first `UnhandledException` subscriber.

## 5. `apply` Production Rules & Read-Only Apps

- `src/Core/Checks/ProductionRules*.cs` enforces the 11 production rules (`skill/rules.md`).
- `src/Data/platform-apps.json` + Studio's own predicates mark OutSystems system/vendor applications (System Components, Users, OutSystems UI, Charts, Templates, etc.) as strictly read-only.
