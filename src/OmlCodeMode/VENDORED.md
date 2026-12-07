# OmlCodeMode (vendored)

oml code's host runtime: policy engine, approvals, the hash-chained execution log and the parallel batch.

- Source: `C:/Users/user/Desktop/ForOmlCli/codemode/src/OmlCodeMode` (the owner's C# code-mode gateway)
- Commit: 7825a34 (on top of 224bd7d: guest helper modules `sandbox.helpers [{name, path}]` / `GuestHelper`, program
  arguments (`ExecuteOptions.ArgsJson`, `ProgramArgs`), `step(name, fn)` and `state` surviving approve and verify,
  `parallel(return_errors=)`, `repeat`/`head`/`tail`/`grep`, `McpStdioOptions` (InheritEnvPatterns, MaskSecrets,
  UnwrapSingleText, StructuredReplies, StartupTimeoutMs, MaxConcurrency), the `mcp_stdio` connector type in
  `codemode.json`, `approval {standing, ttlMs}` -> `ApproveOptions` (MaxStanding, StandingTtl, MaxPausedAge,
  AllowStale), `agent` and `retention`). The engine refuses `approval.requireTerminal: false` and a non-empty
  `sandbox.envPassthrough`: oml keeps both on its own side (CodeHost/Host.cs).
- Differences from upstream: none (sources only, see below).
- Copied: 2026-12-07 (sources and OmlCodeMode.csproj only: no bin, obj, tests, CLI or pocketpy.dll)

## The engine's Python runner

- `codemode/engine/sandbox_runner.py` is the repo's `sandbox/sandbox_runner.py` at the same commit (7825a34), unchanged
  (MIT, the engine's own licence). It speaks "OmlCodeMode NDJSON v1" and is the guest the engine's
  `SubprocessSandboxExecutor` and `WarmSandboxPool` start. It ships inside `codemode/` (release.ps1 copies the folder
  whole). Never edit it: copy it again with `git show <commit>:sandbox/sandbox_runner.py`.

Never edit these files: update by a fresh copy of `src/OmlCodeMode` (`git archive <commit> src/OmlCodeMode`), then change
the commit and date above. Build settings it takes from its own repository's Directory.Build.props (LangVersion,
Nullable, ImplicitUsings) are in `src/Directory.Build.props`, for this project only.

The glue is `src/CodeHost/`: programs run in this engine's sandbox (`WarmSandboxPool`, job isolation, the runner
above) through oml's guest helper `codemode/engine/oml_guest.py` (oml's own file, not vendored). What oml takes from the engine and what it keeps of its own is listed at the top of
`CodeHost/Host.cs`.
