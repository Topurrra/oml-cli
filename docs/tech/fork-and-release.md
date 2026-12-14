# Vendored libraries, forks and releases

[Back to the map](README.md).

## Keep local state out of git

[.gitignore](../../.gitignore) lists what stays on one machine: `bin/`, `obj/`, `tmp/`, `dist/`, `.oml/`,
`.codemode/`, `.codemode-work/`, `codemode.json`, `corpus.txt` (paths of your own real applications),
`CLAUDE.md`, `GEMINI.md`, `SERVICE-STUDIO-RESEARCH.md` and `codemode/VENDORED.md`. Personal paths and agent state must
never reach history. Company URLs, skills and `oml-config.json` defaults belong in your own project repositories, not
in `src/`.

`.github/CODEOWNERS` names one default owner. Change it when ownership moves.

## Vendored libraries

| Folder | Origin note | Under the shared build settings? |
|---|---|---|
| `src/OmlDoc/` | [VENDORED.md](../../src/OmlDoc/VENDORED.md) | Yes |
| `src/OmlSearch/` | [VENDORED.md](../../src/OmlSearch/VENDORED.md) | Yes |
| `src/OmlMemory/` | [VENDORED.md](../../src/OmlMemory/VENDORED.md) | Yes |
| `src/OmlSearch.Adapters.OutSystems/`, `src/OmlMemory.Adapters.OutSystems/` | none; part of oml | Yes |
| `src/OmlCodeMode/` | [VENDORED.md](../../src/OmlCodeMode/VENDORED.md) | No |
| `src/Qa/E2e/` | [VENDORED.md](../../src/Qa/E2e/VENDORED.md) (generated JavaScript) | Not C# |
| `codemode/engine/sandbox_runner*.py` | in `src/OmlCodeMode/VENDORED.md` | Not C#; copy only, never edit |

"Shared build settings" means [Directory.Build.props](../../Directory.Build.props): analyzers at `Recommended`,
warnings as errors, `.editorconfig`, and `format-check`. `OmlCodeMode` is excluded from all of that: the props file
skips it by project name, it keeps its own `Directory.Build.props` section in `src/Directory.Build.props`, and
`format-check` passes `--exclude src/OmlCodeMode/`. Its VENDORED.md says the repository's `.editorconfig` and line
wrap were applied once and that the C# is maintained here now.

To update a vendored library:

1. Copy the new upstream sources over a clean branch. For `OmlCodeMode`, merge the upstream copy
   (`git archive <commit> src/OmlCodeMode`) with the local changes listed in its VENDORED.md; do not paste over it.
   Keep the local csproj condition that adds `net11.0` only on an SDK 11, until upstream has it.
2. Change the commit and date in that library's VENDORED.md.
3. Fix whatever the shared analyzers now report in the libraries that are under them. Do not turn a rule off for a whole
   library; `.editorconfig` has per-file entries with a reason, and new ones need a reason too.
4. Run `pwsh -NoProfile -File tests/affected.ps1 -Run`, `tests/golden-check.ps1` and `dotnet test tests/OmlCli.Tests`.
   The map sends `src/OmlSearch/**`, `src/OmlMemory/**`, `src/OmlDoc/**` and `src/OmlCodeMode/**` to their own units.
5. Keep every licence notice that is already there ([THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md),
   [licenses/](../../licenses)). Do not copy GPL, LGPL or unlicensed code.

## Release

Build releases locally on Windows with PowerShell 7, Service Studio 11 and the .NET SDK. There is no hosted CI.

1. Raise `<Version>` in [src/Directory.Build.props](../../src/Directory.Build.props). It is the one version for the
   launcher, Core, the studio add-on and the Spec Kit extension (`speckit/extension.yml` must match;
   `speckit-check` fails otherwise).
2. Add a `## <version>` section to [CHANGELOG.md](../../CHANGELOG.md). `release.ps1` refuses without it and uses it as the
   release notes.
3. Commit, on a branch, with a clean tree. `origin` must be configured: the script checks local and remote tags.
4. Run the full suite on that exact commit, in a clone outside the repository: `pwsh -NoProfile -File tests/regress.ps1`.
   A pass on a clean tree is recorded in `%LOCALAPPDATA%\oml-cli\regress-passed.json` with the commit. A run with
   `-Only`, `-Warm` or `-Smoke`, or on a dirty tree, records nothing.
5. Run the by-hand checks of [tests/live-pass.md](../../tests/live-pass.md) that your change touches.
6. `pwsh -NoProfile -File ./release.ps1`. In order it checks:
   - a clean tree on a branch (no detached HEAD), the version equals `src/Directory.Build.props`, the tag is absent
     locally and on `origin`, `CHANGELOG.md` has the section;
   - Service Studio 11 is installed in its standard folder;
   - real applications are listed in an ignored `corpus.txt` or `OML_CORPUS` (`-NoCorpus` to release without);
   - the recorded full-suite pass is for `HEAD` (`-FullSuite` runs the suite here instead);
   - `tests/skill-scan.ps1` on `skill/` (SkillSpector, offline; skipped with a message when `OML_SKILLSPECTOR` is
     not set; fails above a score of 20 after the reviewed findings in `tests/skill-scan-baseline.yaml`);
   - clean, then `tests/regress.ps1 -Smoke` on a fresh build;
   - `dotnet publish` of `src/OmlCli.csproj`: win-x64, framework-dependent, ReadyToRun, with an app host. It checks
     the expected files are there, including `studio/ServiceStudioBridge.dll` with oml's version, and that no Service
     Studio file is included;
   - the zip `oml-<version>-win-x64.zip` with `bin/`, `skill/`, `prompts/`, `speckit/`, `codemode/` (without tests,
     caches and `VENDORED.md`), `licenses/` and the docs it names, then a SHA-256 file and `release-notes.md`, in `dist/`
     (or `-OutDir`);
   - it extracts the zip and runs `bin/oml.exe version` and `--help`.
7. It prints the exact `git tag`, `git push origin <tag>` and `gh release create` commands. Run them yourself, or use
   `-Publish`, which shows the repository, tag and files and asks you to type the tag to confirm. Never use `-Publish`
   in tests. Push and publish only when the owner says so, every time.
8. If publishing stops partway, check the local tag, the remote tag and the GitHub release before you try again.

`release.ps1` lists the docs it copies into the zip (`docs/oml-full.md`, `docs/BENCHMARKS.md`, `docs/INSTRUCTION.md`).
Renaming or moving one breaks the release.

## The test package (.NET global tool)

```powershell
pwsh -NoProfile -File tools/pack-test.ps1
```

Builds `dist/oml.<version>.nupkg` and an offline test bundle `dist/oml-<version>-test.zip`. It uses
`-p:PackTestTool=true`, which makes `src/OmlCli.csproj` pack `skill/`, `codemode/`, `prompts/`, `speckit/`, `models/`,
`licenses/` and notices beside the tool. A team can host the `.nupkg` on an internal feed and install it with
`dotnet tool install --global oml --add-source <source>`. Without that property the normal build and release are
unchanged. [tools/README-install.md](../../tools/README-install.md) is the install note.
