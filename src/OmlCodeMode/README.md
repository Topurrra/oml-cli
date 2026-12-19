# OmlCodeMode

The engine under `oml code`: it runs a short Python program in a sandboxed guest, decides every tool call the program
makes against a policy, pauses on approval, and writes a hash-chained execution log that can be replayed and verified.

## Public entry points

- `CodeModeRuntime`: `ExecuteAsync`, `ApproveAsync` / reject, `VerifyAsync`, `Get`, the run's catalog helpers.
  Built from a data folder, a `PolicyEngine`, an `ISandboxExecutor` and the host's connectors.
- `PolicyEngine` (deny, then ask, then allow, with standing approvals) and `CredentialResolver`.
- `ISandboxExecutor` with `SubprocessSandboxExecutor` and `WarmSandboxPool`: the guest is
  `codemode/engine/sandbox_runner.py` (plus `sandbox_runner_lib.py` next to it), spoken to over NDJSON v1.
  On Windows the guest runs in an AppContainer or a low-integrity job (`GuestIsolation`, `WindowsGuestIsolation`).
- `IConnector` and `IHostGateway`: what a host implements to give the program tools.
- `ExecutionLog`: the append-only, hash-chained record of a run.

## What oml uses it for

`src/CodeHost` builds the policy from oml's config, serves the program's tool calls through its own
gateway and connectors, and prints the outcome. The Python side of `oml code` (`codemode/oml_code.py`) is the fallback
and the source of the guest helpers (`codemode/engine/oml_guest.py`).

## How it is tested

- `dotnet run --project tests/CodeHostTests -c Release -- --unit`: policy table, config translation, replay.
- `tests/code-check.ps1`: end to end through `oml code`, plus the Python unit tests in `codemode/tests`.
- The project builds with the repo's analyzers at warning level and warnings as errors, and `tests/format-check.ps1`
  covers it like every other library.

## Durability

A checkpoint flushes all pending entries to disk. Closing a log only requests another disk sync if an entry was appended after the last successful checkpoint. This rule applies to execution logs. The separate CLI usage log has different readers and retention rules.
