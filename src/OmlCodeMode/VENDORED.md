# OmlCodeMode (vendored)

oml code's host runtime: policy engine, approvals, the hash-chained execution log and the parallel batch.

- Source: the owner's codemode repository, `src/OmlCodeMode` (the C# code-mode gateway)
- Commit: f52b9a1 (on top of 3ad3a60: a guest tool error's kind is named once (883bc65), the runner leaves right after
  the done frame and the host waits up to 200 ms before it kills (404436a), with isolation off the guest sits in a
  kill-on-close job (f52b9a1), `sandbox.cleanEnvAllow` (a57a7e4), `ExecuteOptions.SessionName` (8f90055) and
  `ExecuteOptions.ExecRules` (49077da).
  3ad3a60 itself, on top of 7825a34: oml's program surface in the guest, so a host needs no program library of its
  own there: `call(on_error=)`, typed `--arg` text (`ExecuteOptions.ArgsTextJson`), summarize/shape/pick/table/diff,
  result repr (`ResultReprChars`), notes, the variables of a failed program (`VarsBudget`), describe_many/catalog/snippet,
  a session dict (`SessionJson`, `MaxSessionBytes`), a prepared namespace (`NamespaceJson`, `InjectHelper`), the run
  context (`IHostGateway.RunContextJson` -> the run frame's `ctx`, the done frame's `report` -> `SandboxRunResult.ReportJson`);
  guest values nested up to 1024 levels; `sandbox.cleanEnv`, `sandbox.replenish`, `sandbox.preloadHelpers`
  (`WarmSandboxPool(..., preloadHelpers:)`); a host exception's reason in `SandboxCrashed`; the runner split in two files.
  7825a34 itself, on top of 224bd7d: guest helper modules `sandbox.helpers [{name, path}]` / `GuestHelper`, program
  arguments (`ExecuteOptions.ArgsJson`, `ProgramArgs`), `step(name, fn)` and `state` surviving approve and verify,
  `parallel(return_errors=)`, `repeat`/`head`/`tail`/`grep`, `McpStdioOptions` (InheritEnvPatterns, MaskSecrets,
  UnwrapSingleText, StructuredReplies, StartupTimeoutMs, MaxConcurrency), the `mcp_stdio` connector type in
  `codemode.json`, `approval {standing, ttlMs}` -> `ApproveOptions` (MaxStanding, StandingTtl, MaxPausedAge,
  AllowStale), `agent` and `retention`). The engine refuses `approval.requireTerminal: false` and a non-empty
  `sandbox.envPassthrough`: oml keeps both on its own side (CodeHost/Host.cs).
- Differences from upstream: the Pass 2 cleanup lives here (typed best-effort catches, 120-char wraps, the
  oversized files split into partials, the repo `.editorconfig` applied); and one in `OmlCodeMode.csproj`: net11.0
  is added to the targets only on a .NET 11 SDK (the
  condition OmlDoc's own project uses). Upstream targets `net10.0;net11.0` always, so a PC with only the .NET 10 SDK
  failed restore with NETSDK1045 (2026-12-07, a work laptop on SDK 10.0.404). Keep this condition when copying again
  until upstream has it.
- Copied: 2026-12-07 (sources and OmlCodeMode.csproj only: no bin, obj, tests, CLI or pocketpy.dll)

## The engine's Python runner

- `codemode/engine/sandbox_runner.py` and `codemode/engine/sandbox_runner_lib.py` are the repo's
  `sandbox/sandbox_runner.py` and `sandbox/sandbox_runner_lib.py` at the same commit (f52b9a1), unchanged (MIT, the
  engine's own licence). The runner speaks "OmlCodeMode NDJSON v1" and is the guest the engine's
  `SubprocessSandboxExecutor` and `WarmSandboxPool` start; it reads the lib, which must sit next to it, on first use of
  a feature that lives there. Both ship inside `codemode/` (release.ps1 copies the folder whole). Never edit them: copy
  them again with `git archive <commit> sandbox/sandbox_runner.py sandbox/sandbox_runner_lib.py`.

The C# sources are maintained here now: merge a fresh upstream copy (`git archive <commit> src/OmlCodeMode`) with
the cleanup instead of pasting over it, and change the commit and date above when syncing. Build settings it takes from its own repository's Directory.Build.props (LangVersion,
Nullable, ImplicitUsings) are in `src/Directory.Build.props`, for this project only.

The glue is `src/CodeHost/`: programs run in this engine's sandbox (`WarmSandboxPool`, the runner above, on its guest
API) through oml's guest helper `codemode/engine/oml_guest.py` (oml's own file, not vendored). What oml takes from the engine and what it keeps of its own is listed at the top of
`CodeHost/Host.cs`.
