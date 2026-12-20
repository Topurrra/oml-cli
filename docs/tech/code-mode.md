# Code mode

See the [command examples](../user/code-mode.md) for preflight, memory inspection and saved values.

## Tool resolution

The [launcher](../../src/Cli/CodeMode.cs) selects the project, composes its configuration and tries the native host. The Python CLI handles options outside the native command set, including `run --check` and `get --slice`.

Preflight uses tool discovery and the configured policy. The [Python integration](../../codemode/oml_code.py) also examines direct calls to the three OML tools when using the default guest. The reported limits describe configuration. Dynamic arguments, connectors and approvals can change the outcome at execution.

The native [MCP connector](../../src/CodeHost/McpConnector.cs) indexes tool descriptions once per connection after listing all pages. The [catalog](../../src/CodeHost/Catalog.cs) and dispatch use the same mapping. If two original names normalize to one alias, the native host omits that alias. Give the tools distinct names to make both available. Policy checks still use the current arguments and the original name.

## Live reads and saved data

An ordinary read calls its server again. Command arguments alone cannot establish whether a module, memory record or permission changed. For a consistent snapshot within a program, keep the first reply in a variable. For independent calls, use `parallel` or `helpers.oml.many`. Separate reads can observe different revisions.

The existing project execution log supplies saved results for both hosts. The [slice reader](../../codemode/codemode_runtime/cli.py) requires an exact execution ID and a single result path. It loads the selected value before taking a window. Offsets count Unicode code points in a string or characters in compact ASCII JSON for other values. A negative preview budget disables slices. An omitted value cannot be recovered from the log.

Run [code-check.ps1](../../tests/code-check.ps1) for host parity, policy, cancellation and replay. Its [contract checks](../../tests/code-contracts.ps1) also cover stale evidence, cross-project reads and JSON transport.
