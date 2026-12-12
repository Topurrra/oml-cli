# Testing & Debugging Runbook

[Back to Tech Docs](README.md)

## 1. Fast PR Checks (`scripts/ci-check.ps1`)

Run before every commit or PR (takes ~30–40 seconds):

```powershell
pwsh -NoProfile -File scripts/ci-check.ps1
```

This runs in order:
1. `dotnet build src/OmlCli.csproj -c Release` (0 warnings, 0 errors)
2. `dotnet build studio/src/ServiceStudioBridge.csproj -c Release` (0 warnings, 0 errors)
3. `dotnet test tests/OmlCli.Tests -c Release` (xUnit v3; `WithStudio` tests skip if Studio isn't installed)
4. `pwsh -NoProfile -File studio/tests/smoke.ps1` (fake host + `layout-check` on 736 flows)
5. `pwsh -NoProfile -File tests/format-check.ps1` (`.editorconfig` whitespace & style)
6. `pwsh -NoProfile -File tests/structure-check.ps1` (assemblies, namespaces, `ICoreEntry`)
7. `pwsh -NoProfile -File tests/affected-map-check.ps1` (every tracked file mapped, no dead rules)

## 2. Golden Output Check (`tests/golden-check.ps1`)

Verifies 354 recorded CLI outputs (stdout, stderr, exit codes) byte-for-byte after normalizing paths, timestamps, versions, and GUIDs:

```powershell
pwsh -NoProfile -File tests/golden-check.ps1
```

Only update goldens intentionally (`-Update -Only <command>`), and always inspect the git diff.

## 3. Targeted & Full Regression (`tests/regress.ps1`)

- **Run only units affected by your branch:**
  ```powershell
  pwsh -NoProfile -File tests/affected.ps1 -Run
  ```
- **Run full regression (~15–17 minutes):**
  `tests/regress.ps1` **refuses to run inside a worktree or under a directory containing `.oml/oml-config.json`**. Always clone to a fresh directory outside the repo:
  ```powershell
  git clone C:\path\to\oml-cli C:\Temp\oml-regress
  cd C:\Temp\oml-regress
  pwsh -NoProfile -File tests/regress.ps1
  ```
  You can run individual units with `-Only <unit1>,<unit2>`.

## 4. Troubleshooting Common Issues

| Symptom | Cause | Fix |
|---|---|---|
| `golden-check` fails on `query/*` with `exit -2147450720` in a deep worktree | `oml-tool.exe` temp extraction path exceeds Windows `MAX_PATH`. | Run `golden-check.ps1` from a shorter path (e.g., `C:\src\oml-cli`). |
| `gate-check` fails naming a moved file | `tests/gate-check.ps1` allowlists `ProjectConfig.Load/Values` callers by relative path under `src/`. | Update `$holders` or `$readers` in `tests/gate-check.ps1`. |
| `crash-check` fails on `CrashGuard` subscriber name | `CrashGuard` namespace changed. | Update `OmlCli.Cli.CrashGuard::*` in `tests/crash-check.ps1`. |
| `timings-check` fails to find `Before(...)` body | Multi-line wrapped signature not matched. | Keep regexes in `tests/timings-check.ps1` tolerant of `\s*` inside signatures. |
| `WarmPool` runs stale code after local edit | A warm worker is still alive from an earlier build, or self-test cache is stale. | Run `oml warm stop` and rebuild `Release`. |
| `dotnet format whitespace src/OmlCli.csproj` misses `Core`/`Shared` files | `OmlCli.csproj` references `Core` and `Shared` rather than compiling them directly. | Run `dotnet format whitespace oml-cli.slnx --include <relative-paths>`. |
