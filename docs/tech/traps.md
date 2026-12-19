# Traps

[Maintainer guide](README.md)

Check these failure modes when changing model access, builds or command routing. Each entry names a regression test where one exists.

## Code and build

1. **A namespace named like a class hides the class.** `OmlCli.Migrate` hides the class `Migrate` from code outside the
   namespace, and `OmlCli.Cli` hides Core's `Cli`. Fixes in use: an alias (`using Migrate = OmlCli.Migrate.Migrate;`
   in `CommandTable.cs`; tests write `using Cli = OmlCli.Core.Commands.Cli;`). And one folder breaks the rule on
   purpose: every file in `src/Dashboard/` is `partial class Dashboard` in namespace `OmlCli`, so the class stays
   visible. `structure-check` knows this exception. Do not "correct" it.
2. **`Builder` is one partial class over about 24 files** in `src/Core/Authoring/`, and `Cli` over 11 files in
   `src/Core/Commands/`. A partial class stays in one folder and one namespace, so you cannot split it by topic into
   other folders. Add a part file; do not start a second class to dodge the size.
3. **Core and Shared are not compiled by `src/OmlCli.csproj`.** It excludes `Core\`, `Shared\` and the library folders
   (`DefaultItemExcludes`). A new project folder under `src/` is compiled into the launcher unless you add it there.
4. **Shared must load without Service Studio.** One Service Studio type in `src/Shared/` breaks every command that needs
   no model, and `structure-check` fails. Keep such code in Core.
5. **Never name a Core type in the launcher.** It would load a second Core into the default context. Go through
   `ICoreEntry`. A string such as `GetType("OmlCli.Core...")` fails `structure-check` too.
6. **Core builds only with Service Studio installed.** `$(SS)` points to its folder; a missing folder gives errors about
   `OutSystems.Model.V1.dll`. `-p:SS=<folder>` fixes it. There is no hosted CI because of this.
7. **`RollForward` is Major in the product and LatestMajor in the test projects and `global.json`.** On a newer runtime
   than the build, ReadyToRun code is unused and commands start slower. Measure on the runtime users have.
8. **Embedded resources have fixed names.** Code reads `OmlCli.web.core.dom.js` by that name. A new `web/` sub-folder
   needs its own `EmbeddedResource` line, and a file that is not embedded works from the source tree but not from a
   release zip. Rebuild after editing any embedded file.
9. **`OmlCodeMode` is outside the analyzers, the warnings-as-errors setting and `format-check`.** Do not copy its style
   into the rest. If you bring it under those settings, do it as its own commit and run `format-check` and the build.
10. **`dotnet format` must run on `oml-cli.slnx`.** On `src/OmlCli.csproj` alone it misses Core and Shared files.
11. **Shell edits break backslashes.** `sed`, heredocs and one-off scripts turn `"\x1b"`, `"\n"` and `\U` into other
    characters without an error. Use an editor tool. PowerShell scripts are CRLF by `.gitattributes`; keep them so.

## Output and tests

12. **Never re-record goldens to make a red check green.** A diff in `tests/golden` is a change in a contract agents
    read. Fix the code, or prove the new output is intended and say why in the commit.
13. **Do not rebuild `tests/golden/fixtures` casually.** A module made by `oml new` has a random key, and some lists
    (`query`, `review`) depend on it. The fixtures are committed so the output is stable.
14. **A culture difference is a bug.** `culture-check` fails on anything not in `tests/golden/culture-known.txt`. Fix the
    code; do not grow the list.
15. **The architecture layout exists twice.** C# in `ArchitectureLayout.cs` and JavaScript in `architecture-template.html`
    must agree on `layout.crossings`. Change both in one commit, run `architecture-page-check`, and lower
    `tests/architecture-baseline.json` by hand if crossings drop. The comment at the top of `ArchitectureLayout.cs`
    still says `Architecture/template.html`; the file is `architecture-template.html`.
16. **`regress.ps1` will not run in a worktree under the repository, or anywhere with a `.oml/oml-config.json` above
    it.** Use a clone outside. Delete the clone's `.oml/`.
17. **A partial run is never a release pass.** Only a default `regress.ps1` on a clean tree writes
    `regress-passed.json`. `-Only`, `-Warm` and `-Smoke` do not.
18. **A new unit must be reachable by `affected-map.json`.** A test file that nothing runs and no rule covers sends every
    future change to the full suite and fails `affected-map-check`.
19. **A new regress unit must stay inside `$Tmp`** and use `New-TestFolder`/`Remove-TestFolder`. A bare
    `Remove-Item -Recurse` on a tree with a junction deletes through the link.
20. **Tests never touch the developer's machine.** No real registry keys, no real `%LOCALAPPDATA%\oml-cli`, no real
    Service Studio launch, no sound or window, 127.0.0.1 only. regress redirects the folders per unit and checks the
    launch record before and after.
21. **The studio smoke test counts tools.** Adding or removing an add-on tool without updating `studio/tests/smoke.ps1`
    fails it (it asserts the number of tools).

## Behavior

22. **A new default output of a read command must go to the write tool.** Add it to `CommandTable.WritesByDefault`, or
    `oml mcp`'s read tool would write files. `commands --check` and `mcp-check` cover the known forms.
23. **Config switches are absolute.** A setting turned off never runs by any route and says so in a clear message. Only
    a person turns a `commands.*` switch on. Reading a switch outside `ProjectConfig.Concern` fails `gate-check`.
24. **Every route into Core passes `Cli.Run`.** Do not add a second entry that skips it; the gate and the self-test
    live there.
25. **A warm worker runs an old build until stopped.** After a rebuild run `oml warm stop`. A fresh-process behavior
    (timing phases, self-test record) cannot be tested warm; add the unit to `$coldUnits` only for that reason.
26. **Output encoding.** A pipe or file gets UTF-8, a console gets UTF-16. Do not set a console code page or open
    your own `Console.OpenStandardOutput` stream except in `SetUpConsole`.
27. **The launcher starts the hook, not the other way.** `DOTNET_STARTUP_HOOKS` is set for one Service Studio process
    only, never with `setx`. The hook must stay netstandard2.0 and must do nothing in any process that is not Service
    Studio.
28. **OutSystems platform applications are read-only.** Do not add a command that changes or rebuilds one.
29. **`oml code` keeps two things on its own side:** the engine refuses `approval.requireTerminal: false` and a
    non-empty `sandbox.envPassthrough` (see `src/CodeHost/Host.cs`). Never approve a paused program or change the policy
    to get past a block.
30. **The docs are tested too.** `doc-check` budgets the skill files and the usage text in tokens, and `prompts-check`
    checks that relative links in several files resolve and that a prompt file is never named without its
    `prompts/` folder (`prompts/FirstPrompt.md`). A broken link in these docs is yours to fix.
31. **`oml model-coverage` is keyed by source file name** (`FileKeys` in `src/Core/Inspection/ModelCoverage.cs`).
    Moving a method into a new file silently changes its output unless the new file gets a row. Diff
    `oml model-coverage --out` before and after any move.
32. **Core's layers run one way: Authoring, then Checks, then Specs.** A lower folder never names a type of a higher
    one; `structure-check` rule 8 fails with the file and the type. Move a shared type down, never a call up.
