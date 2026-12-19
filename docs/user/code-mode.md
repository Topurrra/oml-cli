# Code mode

[Back to the guide](README.md)

Use a short Python program to check several modules and return just the summaries. This keeps individual command responses out of the agent’s conversation.

## You need

Python 3.9 or newer. `oml code doctor` checks this and the rest of the setup.

## Check two modules together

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

## Read the result

Check `status` first. A completed run returns `result`, the printed lines in `logs`, and `stats` with tool calls and elapsed time. Use the `executionId` to check a run again.

```powershell
oml code wait <id> --timeout 10 --json
oml code wait <id> --until-done --json
oml code get <id> --select result.detail --full --json
```

The first command waits up to ten seconds. If the status is still `running` (exit 6), you can wait again. The second waits until the run stops or pauses for approval. The third reads a field named `detail` from a saved result.

- `resultTruncated` means the output is a preview. Use `get --full` or select a smaller field if the result was saved.
- Preview shapes sample up to eight keys per object and two levels of detail. A field missing from the preview may still be in the saved result.
- `resultOmitted` means the result exceeded `max_value_bytes`. Only the live response can include the value. Later lookups of `result` and its fields return `NotFound`. Return fewer fields or aggregate the data in the program.
- A saved JSON `null` has no `resultOmitted` notice. You can still select it.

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

Exit code 3 means the run is waiting for approval. Inspect the pending operation in your terminal.

```powershell
oml code get --json <executionId>
```

Choose **one** action. Run `oml code approve <executionId>` to continue or `oml code reject <executionId>` to stop.

Approval is for a person at a terminal. An agent cannot approve its own call, unless you turn off `code.requireTerminal` yourself (see [Config and gates](config-and-gates.md)). Every run is recorded in an execution log under `.oml`. The dashboard lists programs waiting for you on its home page.

## Troubleshooting

- `python` not found: install Python 3.9 or newer. On Windows use the `py` launcher. `oml code doctor` says what it found.
- Exit 3: a gated call waits for you. Inspect the call and approve or reject it.
- Other servers (such as a task board) can be added in `.oml/codemode.json`. That file can only tighten the policy, never loosen it.

Continue with [Agents, MCP and code mode](mcp-vs-cli.md) for when to use it, or [Saving tokens](saving-tokens.md).
