# Conventions

[Back to the map](README.md). What the code follows after the C# cleanup, and what a reviewer should expect. Items
marked "enforced" fail a check; the rest are review rules.

## Build and analyzers

- net10.0, nullable on, implicit usings, `LangVersion` latest ([Directory.Build.props](../../Directory.Build.props)).
- `AnalysisMode` is `Recommended` and `TreatWarningsAsErrors` is true: the build is at 0 warnings. Enforced by the build.
  `NU1900` (the NuGet vulnerability feed is unreachable) is a warning, so an offline build works; a real advisory fails.
- A rule is turned off only in [.editorconfig](../../.editorconfig), for named files, with a comment that gives the
  reason (generated interop, a public API of a vendored library, a test that throws on purpose). Never turn a rule off
  for the whole repository to get a build through. The only global exception is CA1716 ("Shared" is a Visual Basic
  keyword). The test projects use `AnalysisMode` Default and keep the culture rules at suggestion.
- Culture rules (CA1304, CA1305, CA1310, CA1862) are warnings in the product. Use `StringComparison.Ordinal`,
  `CultureInfo.InvariantCulture` and `RegexOptions.CultureInvariant` for anything that reaches output or a file.
  `culture-check` proves it.
- Formatting is `dotnet format` on `oml-cli.slnx` (enforced by `format-check`). Lines wrap at 120 characters.
  File-scoped namespaces. `var` everywhere. One-line `if`, `for` and `foreach` without braces are house style.

## Structure

- Namespace equals folder ([ARCHITECTURE.md](../ARCHITECTURE.md#folder-map)). Enforced by `structure-check`.
- A file holds one type or one cohesive piece. A big class is a `partial` class in files named `<Type>.<Part>.cs`, in
  the same folder and namespace (`Cli` over `Commands.*.cs`, `Builder` over `Builder*.cs` and the files next to it,
  `ProjectConfig.*.cs`). Targets, not enforced: files under about 600 lines, methods under about 80 unless they are a
  flat table or switch.
- Shared code changes are additive. A new option defaults to the old behavior, so every other caller prints and behaves
  as before.
- No dependency injection container. No new runtime dependency without the owner's yes; xUnit v3 is allowed in the
  test project only.
- The launcher never names a Core type, and Shared never names a Service Studio type.
- Use `Reflect` for interface members, setters and deferred expressions, and `Refs` for element names and references.
  Do not write a second lookup rule.

## Errors

- Never swallow a model error or a reflection failure. Report the failed operation and its context.
- An empty `catch` is not allowed. Catch the exceptions that can happen there (`IOException`,
  `UnauthorizedAccessException`, `JsonException`, `Win32Exception`) and say in a short comment why ignoring is right.
  `BestEffort` ([src/Shared/BestEffort.cs](../../src/Shared/BestEffort.cs)) does this for cleanup that must not fail a
  command.
- A command reports a problem the way its neighbors do: `CommandException` (usage and path problems, exit 2), a
  `warning` field in its JSON, or stderr for diagnostics. A crash is exit 4 and one JSON line.
- Where a caller cannot tell "not found" from "failed", return something that can.
- Exit codes: 0 ok, 1 model or validation failure, 2 usage or environment, 4 crash. Do not add a code.

## Output

- Result on stdout, diagnostics on stderr, JSON by default, `--human` for the terminal view. Key names, key order,
  texts and exit codes are a contract; a change goes through [Change output safely](adding-features.md#change-output-safely).
- Output is UTF-8 on a pipe and a file, UTF-16 to a console. Write through `Console` and `TerminalOutput`; do not open
  your own streams.
- Every error says the one exact thing to do next.

## Comments

- A comment says why, never what the next line does: a Service Studio quirk, a measured choice, a trap, an ordering rule.
- No release history ("added in 2.2"), no owner or private-note references, no banners or `// ---` dividers.
- XML doc comments only where they help at the seam and in shared APIs.
- Measured choices carry the number in the comment (`TieredPGO` in `OmlCli.csproj` is the model).

## Editing rules

- Edit source with an editor or the Edit and Write tools, not with `sed`, a heredoc or a script: shells change
  backslashes, and a string such as `"\x1b"` or `"\n"` breaks without a message. A big mechanical change may use
  `dotnet format` or a Roslyn code fix; say which in the commit.
- Moving a large block: `git mv` the file first when the type keeps its main file, copy exact line ranges, build, and
  check with `git diff --color-moved`.
- Do not rename a string that a resource lookup, a test or the warm and MCP path depends on without changing every
  reference in the same commit: the embedded resource logical names (`OmlCli.web.*`, `OmlCli.frontend.*`,
  `OmlCli.spec.md`, `OmlCli.recipes.*`), the assembly names `OmlCli.Core` and `OmlCli.Shared`, the path
  `src/bin/Release/net10.0/oml.exe`, `CrashGuard`'s name in `crash-check`, and the `Gate`, `Isolate` and `LauncherRun`
  members of `CoreHost`.

## Model-editing rules

These come from how Service Studio's Model API behaves ([skill/reference/model-api.md](../../skill/reference/model-api.md)).

- Never edit OML XML. Use the typed model API.
- Use generic interface and descriptor discovery, not hard-coded concrete classes or descriptor GUIDs.
- Create elements and references before binding expressions. Bind arguments by parameter name, never by position.
- Refuse silent renames. Reuse existing elements without changing unrelated content.
- Validate before saving and after reopening. Keep the source file; `apply` writes a staged copy.
- One model-edit job per process: model providers and plugin registries are global singletons.
- Do not redistribute Service Studio assemblies, and do not bypass its licensing checks.
- Keep credentials out of fixtures, logs and reports.

## Commits

- Small, one topic each, with a message that says what changed and why. No AI attribution lines.
- Push, publish and release only when the owner says so.
