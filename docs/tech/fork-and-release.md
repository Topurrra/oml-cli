# Fork Maintenance & Releases

[Back to Tech Docs](README.md)

This repository is structured to be cleanly cloned and maintained independently by an internal engineering team alongside the upstream repository.

## 1. Maintaining Two Repositories Cleanly

- **Keep local configuration untracked:** `.oml/`, `.codemode/`, `.codemode-work/`, `GEMINI.md`, `CLAUDE.md`, `corpus.txt`, and `SERVICE-STUDIO-RESEARCH.md` are gitignored so personal paths and local agent state never enter git history.
- **Keep company-specific customizations isolated:** Put internal environment URLs, company skills, or custom `oml-config.json` defaults in your project repos or internal docs rather than hardcoding them into `src/`.
- **Syncing upstream changes:** When pulling updates between forks, run `pwsh -NoProfile -File scripts/ci-check.ps1` and `pwsh -NoProfile -File tests/golden-check.ps1` immediately after merging, then run `tests/regress.ps1` in a clean clone.

## 2. Vendored Libraries

The following directories are vendored from upstream projects (each contains a `VENDORED.md` with its source commit):
- `src/OmlDoc/`
- `src/OmlSearch/` and `src/OmlSearch.Adapters.OutSystems/`
- `src/OmlMemory/` and `src/OmlMemory.Adapters.OutSystems/`
- `src/OmlCodeMode/` (maintained here to the repo's standard; `src/CodeHost/` holds oml-specific glue)

When updating a vendored library, update its `VENDORED.md` and run `tests/affected.ps1 -Run` plus `tests/golden-check.ps1`.

## 3. Cutting a Release (`release.ps1`)

1. Bump the version in `src/Directory.Build.props` and update `CHANGELOG.md`.
2. Ensure a clean working tree on the release branch and a recorded passing `tests/regress.ps1` run on that commit.
3. Run `release.ps1` (publishes a ReadyToRun `win-x64` build, bundles `ServiceStudioBridge`, creates `oml-<version>-win-x64.zip` + SHA-256 checksum).
4. `-Publish` prompts for confirmation before pushing tags or publishing release artifacts.

## 4. Packaging as a .NET Global Tool (`tools/pack-test.ps1`)

To build a `.NET` global tool package (`dist/oml.<version>.nupkg`) alongside an offline test bundle (`dist/oml-<version>-test.zip`):

```powershell
pwsh -NoProfile -File tools/pack-test.ps1
```

`src/OmlCli.csproj` uses `-p:PackTestTool=true` to bundle `skill/`, `codemode/`, `prompts/`, `speckit/`, `models/`, and `studio/` inside `tools/net10.0/any/`. Teams can host the `.nupkg` on an internal NuGet feed or shared folder and install/update with `dotnet tool install --global oml --add-source <source>` (or `dotnet tool update`).
