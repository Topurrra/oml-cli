# OmlCodeMode (vendored)

oml code's host runtime: policy engine, approvals, the hash-chained execution log and the parallel batch.

- Source: `C:/Users/user/Desktop/ForOmlCli/codemode/src/OmlCodeMode` (the owner's C# code-mode gateway)
- Commit: 0add4d1
- Copied: 2026-12-04 (sources and OmlCodeMode.csproj only: no bin, obj, tests, CLI or the repo's sandbox/sandbox_runner.py)

Never edit these files: update by a fresh copy of `src/OmlCodeMode` (`git archive <commit> src/OmlCodeMode`), then change
the commit and date above. Build settings it takes from its own repository's Directory.Build.props (LangVersion,
Nullable, ImplicitUsings) are in `src/Directory.Build.props`, for this project only.

The glue is `src/CodeHost/`: the Python guest stays `codemode/codemode_runtime/sandbox_runner.py` (codemode-runtime
0.5.0). OmlCodeMode's own executors speak "OmlCodeMode NDJSON v1" (the repo's smaller `sandbox/sandbox_runner.py`: no
init/ready handshake, no state, steps, helpers or arguments), not the 0.5.0 runner protocol, so `CodeHost/Gateway.cs`
implements `ISandboxExecutor` for it. What oml takes from 0add4d1 and what it keeps of its own is listed at the top of
`CodeHost/Host.cs`.
