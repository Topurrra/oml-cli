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

### Sample a large saved value

Use the full `executionId` in the original project. For example, to read the first 256 characters of a saved field, run

```powershell
oml code get <executionId> --select result.detail --slice 0:256 --json
```

The first number is a zero-based character offset. The second requests 1 to 4096 characters, subject to `max_result_chars`. Omit `--select` for the whole result. If `hasMore` is true, start the next slice at `nextOffset`. Join the `content` fields in order. For `format: json`, parse the joined text once. For `format: text`, use it directly.

The saved value lasts until its execution log is pruned. A slice reduces reply size but still loads the log. Use `--full` when you need the entire value.

## Check a program before running it

```powershell
oml code run --check --json -f .codemode-work/check_all.py
```

The check can contact servers to list tools. It does not run the program or invoke those tools. Review `result.plan` for the configured guest and limits. For direct Python calls such as `tools.oml.read(args=["inspect", "Orders.oml"])`, the check can flag a missing argument list or an invalid literal value. Helpers, dynamic values and approval decisions still need runtime checks.

For an error, start with `error.type`, `error.message` and any `error.tool` or `error.line`. Check what already ran before retrying a write.

## Check a memory decision

Replace `15` with a record ID from this project. This program keeps the full replies inside the guest and returns the evidence status and a version for the next check.

```python
note, evidence = helpers.oml.many([
    ("read", ["memory", "inspect", "15"]),
    ("read", ["memory", "why", "15"]),
])
return {"revision": note["record"]["revision"], "status": evidence["status"],
        "version": evidence["version"], "truncated": evidence["truncated"]}
```

To check for later changes, run `memory why 15 --version <version>` with the same filters and limit. Check `stale` and `truncated` before relying on the result. Use a fresh run for current evidence. Saved results and replayed calls describe the earlier run.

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
