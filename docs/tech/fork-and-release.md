# The libraries, local state and releases

[Maintainer guide](README.md)

Check the project dependencies, local files and release contents before handing the repository to another team.

## Keep local state out of git

[.gitignore](../../.gitignore) lists what stays on one machine: `bin/`, `obj/`, `tmp/`, `dist/`, `.oml/`,
`.codemode/`, `.codemode-work/`, `codemode.json`, `corpus.txt` (paths of your own real applications),
`CLAUDE.md`, `GEMINI.md`, `SERVICE-STUDIO-RESEARCH.md` and a local notes file in `codemode/`. Personal paths and agent state must
never reach history. Company URLs, skills and `oml-config.json` defaults belong in your own project repositories, not
in `src/`.

`.github/CODEOWNERS` names one default owner. Change it when ownership moves.

## The libraries

The four engines live under `src/`. Each builds from this checkout. Keep OutSystems-specific behavior in the host or the appropriate adapter. Port a change with a regression test and verify compatibility with existing project data. Do not introduce a dependency on another checkout.

| Folder | What it does | Under the shared build settings? |
|---|---|---|
| `src/OmlDoc/` | The document parser: Word, Excel, PowerPoint, PDF and more to Markdown. Used by `oml doc`. | Yes |
| `src/OmlSearch/`, `src/OmlSearch.Adapters.OutSystems/` | Search: memory-mapped segments, ranked and semantic search, and the OutSystems domain pack. Used by `oml doc` and `find`. | Yes |
| `src/OmlMemory/`, `src/OmlMemory.Adapters.OutSystems/` | Memory: the record store, its search index, the entity graph. Used by `oml memory`. | Yes |
| `src/OmlCodeMode/` | Code mode: the C# host of `oml code` (policy, approvals, execution log). Its Python guest is in `codemode/`, including `engine/sandbox_runner*.py`. | Yes |

All four libraries follow [Directory.Build.props](../../Directory.Build.props), [the editor settings](../../.editorconfig)
and [the formatting check](../../tests/format-check.ps1). Some projects also target .NET 11 when an appropriate SDK is available.
Keep the SDK conditions so a .NET 10 build can restore the solution.

### Changing a library

1. Build with zero warnings. Fix analyzer findings in the implementation. Document any file-specific exception in `.editorconfig`.
2. Keep the Python guest files and the C# host of code mode in step: `tests/CodeHostTests` compares the C# policy table
   with the Python runtime's `policy.py`.
3. Run `pwsh -NoProfile -File tests/affected.ps1 -Run`, `tests/golden-check.ps1` and `dotnet test tests/OmlCli.Tests`.
   The map sends `src/OmlSearch/**`, `src/OmlMemory/**`, `src/OmlDoc/**` and `src/OmlCodeMode/**` to their own units.
4. Keep every licence notice that is already there ([THIRD-PARTY-NOTICES.md](../../THIRD-PARTY-NOTICES.md),
   [licenses/](../../licenses)). Do not copy GPL, LGPL or unlicensed code.

## Release

Build releases locally on Windows with PowerShell 7, Service Studio 11 and the .NET SDK. There is no hosted CI.

1. Raise `<Version>` in [src/Directory.Build.props](../../src/Directory.Build.props). It is the one version for the
   launcher, Core, the studio add-on and the Spec Kit extension (`speckit/extension.yml` must match;
   `speckit-check` fails otherwise). Add a matching section to
   [PromptAfterUpdate.md](../../prompts/PromptAfterUpdate.md) and run `prompts-check`.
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
   - the recorded full-suite pass is for `HEAD` (`-FullSuite` runs the suite here instead; `-SkipFullSuite` is the
     owner's explicit choice to release without it, with a warning, and the smoke tier still runs);
   - `tests/skill-scan.ps1` on `skill/` (SkillSpector, offline; skipped with a message when `OML_SKILLSPECTOR` is
     not set; fails above a score of 20 after the reviewed findings in `tests/skill-scan-baseline.yaml`);
   - clean, then `tests/regress.ps1 -Smoke` on a fresh build;
   - `dotnet publish` of `src/OmlCli.csproj`: win-x64, framework-dependent, ReadyToRun, with an app host. It checks
     the expected files are there, including `studio/ServiceStudioBridge.dll` with oml's version, and that no Service
     Studio file is included;
   - the zip `oml-<version>-win-x64.zip` with `bin/`, `skill/`, `prompts/`, `speckit/`, `codemode/` (without tests,
     caches and the local notes file), `licenses/` and the docs it names, then a SHA-256 file and `release-notes.md`, in `dist/`
     (or `-OutDir`);
   - it extracts the zip and runs `bin/oml.exe version` and `--help`.
7. It prints the exact `git tag`, `git push origin <tag>` and `gh release create` commands. Run them yourself, or use
   `-Publish`, which shows the repository, tag and files and asks you to type the tag to confirm. Never use `-Publish`
   in tests. Push and publish only when the owner says so, every time.
8. If publishing stops partway, check the local tag, the remote tag and the GitHub release before you try again.

Both ZIP builders use [copy-guides.ps1](../../tools/copy-guides.ps1). Add new public guides to its list.
It keeps the offline links under `docs/user/`, preserves the original top-level filenames and points source-only
links at the release tag. When transferring ownership, update that repository URL along with the download links.

Test packaging from a fresh checkout before a regular build can leave a copy of the Studio startup hook behind.
Run `pwsh -NoProfile -File tools/pack-test.ps1`. After building the launcher, run
`pwsh -NoProfile -File tests/plugin-check.ps1 -Oml (Resolve-Path src/bin/Release/net10.0/oml.exe).Path -Tmp $env:TEMP -Pack`
to exercise a dry run, a repeated installation into a scratch folder and the offline .NET tool.
Check the binaries and symbols for local checkout paths. Both package builds use the same source path prefix.

## The test package (.NET global tool)

```powershell
pwsh -NoProfile -File tools/pack-test.ps1
```

Builds `dist/oml.<version>.nupkg` and an offline test bundle `dist/oml-<version>-test.zip`. It uses
`-p:PackTestTool=true`, which makes `src/OmlCli.csproj` pack `skill/`, `codemode/`, `prompts/`, `speckit/`, `models/`,
`licenses/` and notices beside the tool. A team can host the `.nupkg` on an internal feed and install it with
`dotnet tool install --global oml --add-source <source>`. Without that property the normal build and release are
unchanged. [tools/README-install.md](../../tools/README-install.md) is the install note.

## Before transferring ownership

- Build and test a fresh clone on a supported Windows machine. Confirm the build succeeds without the previous maintainer’s local files.
- Check the owner list, repository links, release credentials and package destinations. Verify that the receiving team can reproduce a release.
- Inspect the ZIP for private modules, local caches, session logs and credentials. Keep license texts and third-party notices with their components.
- Follow the [installation guide](../user/install.md) on a clean account. Inspect a copy of a test module and validate a staged change before using a team project.
