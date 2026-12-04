# OmlCodeMode (vendored)

oml code's host runtime: policy engine, approvals, the hash-chained execution log and the parallel batch.

- Source: `C:/Users/user/Desktop/ForOmlCli/codemode/src/OmlCodeMode` (the owner's C# code-mode gateway)
- Commit: 7c6a70a
- Copied: 2026-12-04 (sources and OmlCodeMode.csproj only: no bin, obj, tests, CLI or the repo's sandbox/sandbox_runner.py)

Never edit these files: update by a fresh copy of `src/OmlCodeMode`, then change the commit and date above. Build
settings it takes from its own repository's Directory.Build.props (LangVersion, Nullable, ImplicitUsings) are in
`src/Directory.Build.props`, for this project only.

The glue is `src/CodeHost/`: the Python guest stays `codemode/codemode_runtime/sandbox_runner.py` (codemode-runtime
0.5.0), whose protocol (init/ready handshake, one run job with state, args, helpers and project root, call frames that
always carry a `calls` list, search, describe, catalog, snippet, step, step_set, state_get) neither
`SubprocessSandboxExecutor` nor `WarmSandboxPool` speaks, so `CodeHost/Gateway.cs` implements `ISandboxExecutor` for it.
The repo's own `sandbox/sandbox_runner.py` (7c6a70a) is a smaller runner with another protocol (no handshake, a single
`call` with tool and args, `call_batch`, no state, steps, helpers or arguments) and is not used.
