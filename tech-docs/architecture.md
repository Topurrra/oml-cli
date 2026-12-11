# Architecture Deep Dive

[Back to Tech Docs](README.md)

## 1. Two Load Contexts, One Process

`oml.exe` runs in the default `AssemblyLoadContext`. Because Service Studio 11 ships its own versions of third-party assemblies, loading Service Studio's Model API directly into the default context would risk version conflicts and slow down every short CLI call.

Instead, `src/Program.cs` isolates `OmlCli.Core` and Service Studio's assemblies inside a dedicated `ServiceStudioContext` (`AssemblyLoadContext`):
- **Default context:** `oml.exe` / `oml.dll`, `OmlCli.Shared`, `OmlDoc`, `OmlSearch`, `OmlMemory`, `OmlCodeMode`. Starts in ~85 ms (`TieredPGO=false`, `RollForward=LatestMajor`).
- **Isolated context (`ServiceStudioContext`):** `OmlCli.Core` and Service Studio's assemblies from `$(SS)` (referenced at compile time with `Private=false`, resolved from the installed Service Studio directory at runtime).
- **Shared bridge (`OmlCli.Shared`):** Resolved from the default context by both sides so `ICoreEntry` and `CoreHost` share identical types across the boundary.

`tests/structure-check.ps1` enforces this boundary on every build/PR.

## 2. The `ICoreEntry` + `CoreHost` Seam

1. `Program.EntryOf` loads `OmlCli.Core.dll` into `ServiceStudioContext` and reads `[assembly: CoreEntry]` (`src/Shared/ICoreEntry.cs`).
2. `Connect(CoreHost)` passes launcher-side delegates and settings into Core:
   - `Gate` — `ProjectConfig.Gate` (enforces `commands.*` refusals)
   - `Isolate` — prevents `SelfTest` from reading a user's project profile
   - `LauncherRun` — lets `oml batch` inside Core invoke launcher commands (`spec`, `doc`, `memory`, `map`, `explain-warning`)
   - `SelfTestLimitSeconds` and `RefuseLoadsContaining` — test hooks
3. Every route into Core (`cli`, `batch`, `mcp`, `warm`, `dashboard`) passes through `Cli.Run` in `src/Core/Commands/Cli.cs`, which checks `Cli.Gate` before dispatching.

## 3. Feature Folder Map

- **`src/` root:** Only `Program.cs` and `GlobalUsings.cs`.
- **Launcher feature folders (`OmlCli.<Folder>`):**
  - `Cli/` — `CommandTable.cs`, `CommandRunner.cs`, `OptionReader.cs`, `CodeMode.cs`, `CrashGuard.cs`, `Doctor.cs`, `Setup.cs`, `FontAssets.cs`
  - `Docs/`, `Mcp/`, `Migrate/`, `Skills/`, `Specs/`, `Studio/`
  - `Afk/`, `CodeHost/`, `Context/`, `Dashboard/` (note: `Dashboard` keeps namespace `OmlCli` to avoid colliding with class names), `Evolve/`, `Map/`, `Memory/`, `Menu/`, `Plugin/`, `Project/`, `Qa/`, `TestData/`, `Upskill/`, `Warm/`
- **`src/Shared/` (`OmlCli.Shared`):** Cross-boundary utilities (`BestEffort.cs`, `JsonText.cs`, `CliUsage.cs`, `JsonOutput.cs`, `ICoreEntry.cs`, `Terminal/`, `Studio/`, `Search/`, `Checks/CheckCatalog.cs`).
- **`src/Core/` (`OmlCli.Core`):** `Authoring/`, `Checks/`, `Commands/`, `Data/`, `Inspection/`, `Models/`, `Packaging/`, `Reviews/`, `Specs/`, `StudioLink/`, `Visuals/`.
- **`studio/src/` (`ServiceStudioBridge` + `Hook`):** Standalone .NET 8/framework-compatible add-on loaded into Service Studio via `DOTNET_STARTUP_HOOKS` (`StartupHook.cs`). Uses reflection (`Reflect.cs`) with zero compile-time references to Service Studio assemblies. `oml studio pull` uses a hybrid model: `downloadModules` (`DownloadESpace`) for `.oml` modules and `downloadApplication` (`DownloadService.DownloadApplication`) for `.xif` extensions (extracted safely by entry name from `.oap`, probed by `AppDownload` in `Capabilities()` / `StudioCanary.cs`).
- **Vendored libraries:** `src/OmlDoc/`, `src/OmlSearch/`, `src/OmlSearch.Adapters.OutSystems/`, `src/OmlMemory/`, `src/OmlMemory.Adapters.OutSystems/`, `src/OmlCodeMode/`. Each has a `VENDORED.md` recording its upstream commit; all are maintained here to the repo's cleanliness standard.
- **GitHub Spec Kit extension (`speckit/`):** `extension.yml` + 5 Markdown slash commands (`ground`, `plan-check`, `tasks`, `implement`, `verify`) and lifecycle hooks (`before_plan`, `after_plan`, `after_tasks`, `before_implement`, `after_implement`). Bundled into release zips by `release.ps1` and `tools/pack-test.ps1`.

## 4. `WarmPool` Architecture

Model commands incur a 2–5 second Service Studio cold-load penalty. `WarmPool` (`src/Warm/`) keeps background worker processes (`oml warm serve`) alive, running from a hash-keyed copy of the binaries (`bin-<key>`) so local rebuilds never lock running workers. Any failure on the warm path falls back to cold execution transparently.
