# oml Engineering & Agent Maintenance Docs

Start here if you are an engineer or AI coding agent modifying, debugging, or extending `oml-cli`.

For human end-user guides (Confluence-ready), see [docs/user/README.md](../user/README.md).
For the concise single-page overview, see [ARCHITECTURE.md](../../ARCHITECTURE.md).

## Documentation Map

| Document | Use it when you need to... |
|---|---|
| [Architecture Deep Dive](architecture.md) | Understand assemblies, the two `AssemblyLoadContext`s, `ICoreEntry` + `CoreHost`, feature folders, and vendored libraries. |
| [Adding & Modifying Features](adding-features.md) | Add a CLI command, Core Model API command, MCP tool, spec key, check rule, Studio add-on tool, or Dashboard route. |
| [Safety, Gates & Crash Handling](safety-and-gates.md) | Understand `ProjectConfig.Concern`, `Cli.Gate`, `StudioLaunch`/`StudioPermit`, `SelfTest`, `CrashGuard`, and `gate-check.ps1`. |
| [Testing & Debugging Runbook](testing-and-debugging.md) | Run `ci-check.ps1`, `golden-check.ps1`, `smoke.ps1`, `regress.ps1`, or troubleshoot common build/test failures. |
| [Fork Maintenance & Releases](fork-and-release.md) | Maintain independent forks, update vendored libraries, or cut a ReadyToRun release with `release.ps1`. |

## Non-Negotiable Repo Invariants

Before editing any C# file, verify your change respects every invariant below (enforced by automated checks):

1. **Zero warnings (`TreatWarningsAsErrors`):** Both `src/OmlCli.csproj` and `studio/src/ServiceStudioBridge.csproj` must build with 0 warnings in `Release`.
2. **Namespace = Folder:** Every file in `src/<Folder>/` must use `namespace OmlCli.<Folder>` (checked by `tests/structure-check.ps1`).
3. **Strict project boundaries:**
   - `OmlCli` (`oml.dll`) -> `OmlCli.Shared`
   - `OmlCli.Core` -> `OmlCli.Shared`
   - `OmlCli.Shared` references **neither** `OmlCli`, `OmlCli.Core`, nor any Service Studio assembly.
   - The launcher never names a Core type except the `[assembly: CoreEntry]` seam (`ICoreEntry`, `CoreHost`).
   - Do not rename reflection-bound contracts (`OmlCli.Core.Commands.Cli`, `OmlCli.ImageAssets`, `CoreHost.Gate/Isolate/LauncherRun`, `SelfTest.LimitSeconds`) without updating string references in the same commit.
4. **Gates on every route:** Every `commands.*` gate must be enforced across `cli`, `mcp`, `batch`, `dashboard`, and `warm`.
5. **CLI contracts never break silently:** Never change stdout/stderr text, JSON keys/order, or exit codes unintentionally (`tests/golden-check.ps1` verifies 354 cases byte-for-byte).
6. **Every tracked file must be mapped:** Update `tests/affected-map.json` when adding files outside existing globs (`tests/affected-map-check.ps1`).
7. **Formatting & `.editorconfig`:** Lines wrap at 120 chars; `tests/format-check.ps1` must pass cleanly.
8. **Vendored runtime:** `src/OmlCodeMode/` is maintained here to the same standard as the rest (its `VENDORED.md` records the upstream origin); the Python runner files in `codemode/engine/` stay copy-only.
