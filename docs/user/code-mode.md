# Code mode

[Back to the guide](README.md)

Run one small Python program that calls oml many times, in parallel, and gives back only the answer. One step instead of dozens of tool calls.

## You need

Python 3.9 or newer. `oml code doctor` checks this and the rest of the setup.

## The common case

Write the program with your editor, for example as `.codemode-work\check_all.py`:

```python
mods = ["modules/Orders.oml", "modules/Customers.oml"]
res = parallel([("oml.read", {"args": ["check", m]}) for m in mods])
for m, r in zip(mods, res):
    print(m, helpers.oml.out(r)["summary"])
```

Run it:

```powershell
oml code run --json -f .codemode-work\check_all.py
```

## What you see

JSON with `status` (`completed`), an `executionId`, the program's printed lines in `logs`, and `stats` (tool calls and milliseconds).

## What a program can call

| Call | Does | Needs approval |
|---|---|---|
| `oml.read` | Read-only oml commands: `inspect`, `describe`, `find`, `check`, `doc`, `memory recall` and more. Runs in parallel. | No |
| `oml.write` | Staged writes: `apply`, `new`. | No |
| `oml.gated` | `install`, `publish`, `pull`, `references`. | Yes |
| `helpers.oml.out(result)` | The parsed JSON of one call. | |
| `parallel([...])` | Runs independent calls at once. | |

Use forward slashes in paths inside programs.

## Approving a gated call

When a program calls `oml.gated`, the run stops with exit code 3 and an `executionId`. You look at it and decide, in your own terminal:

```powershell
oml code get --json <executionId>
oml code approve <executionId>
oml code reject <executionId>
```

Approval is for a person at a terminal. An agent cannot approve its own call, unless you turn off `code.requireTerminal` yourself (see [Config and gates](config-and-gates.md)). Every run is recorded in an execution log under `.oml`. The dashboard lists programs waiting for you on its home page.

## If it fails

- `python` not found: install Python 3.9 or newer. On Windows use the `py` launcher. `oml code doctor` says what it found.
- Exit 3: a gated call waits for you. Use `oml code get` and `oml code approve`.
- Other servers (such as a task board) can be added in `.oml/codemode.json`. That file can only tighten the policy, never loosen it.

Next: [Agents, MCP and code mode](mcp-vs-cli.md) for when to use it, or [Saving tokens](saving-tokens.md).
