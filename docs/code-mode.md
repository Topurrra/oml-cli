# Code Mode (`oml code`)

[Back to User Guide](README.md)

**Code Mode** (`oml code`, powered by `OmlCodeMode` + `src/CodeHost/`) lets an agent or developer write a single Python script that executes multiple `oml` calls, filters or aggregates the results in Python, and returns only the final answer.

## Prerequisites

- Python 3.9+ installed on PATH.
- Project initialized (`oml code init` creates `.oml/codemode/config.json` and `.codemode-work/`).

## Writing and Running a Program

Write a `.py` file (e.g., `.codemode-work/check_all.py`):

```python
modules = ["Orders.oml", "Orders_CS.oml", "Customers_CS.oml"]
results = parallel([("oml.read", {"args": ["check", m]}) for m in modules])

for m, r in zip(modules, results):
    out = helpers.oml.out(r)
    print(m, out["summary"])
```

Run it with:

```powershell
oml code run --json -f .codemode-work/check_all.py
```

## Available Helpers

- `helpers.oml.read(args)` / `oml.read` — Runs read-only `oml` commands. Allowed automatically.
- `helpers.oml.write(args)` / `oml.write` — Runs staged `oml` writes (`apply`, `new`). Allowed automatically.
- `helpers.oml.gated(args)` / `oml.gated` — Runs sensitive commands (`install`, `publish`, `pull`, `references`). **Pauses for human approval.**
- `helpers.oml.out(result)` — Extracts the parsed JSON output from a tool call.
- `parallel([...])` — Runs independent `oml.read` calls concurrently.

## Approvals & Audit Log

When a script calls `oml.gated`, execution pauses and returns an `<executionId>`. A human can inspect and approve it:

```powershell
oml code get --json <executionId>
oml code approve <executionId>
```

Every execution is recorded in a hash-chained execution log under `.oml/`.

## Next Steps

- [Saving Tokens with AI Agents](saving-tokens.md)
- [When to Use CLI vs. MCP vs. Code Mode](mcp-vs-cli.md)
