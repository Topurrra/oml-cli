# Saving Tokens with AI Agents

[Back to User Guide](README.md)

AI coding agents spend most of their tokens reading large files and making repeated tool calls. `oml` is built to cut both down dramatically.

## 1. Read Only What You Need

| Instead of... | Use... | Why it saves tokens |
|---|---|---|
| Dumping a whole module | `oml inspect App.oml --own --only entities,actions` | Skips referenced system/vendor elements and unrelated sections. |
| Reading full details of 50 items | `oml describe App.oml SaveOrder` | Returns a short, focused view of one element. |
| Returning huge JSON payloads | `--select <fields>` or `--out <file>` | Filters fields at the CLI boundary or writes large output to a file. |
| Re-reading the same project facts | `oml context` | Builds a compact project summary sized to a token budget. |

## 2. Batch Many Calls into One with `oml code`

If an agent needs to check 10 modules or inspect 20 actions, running 20 separate shell/MCP calls wastes 20 turns of prompt context. Instead, use `oml code` to run one small Python script that calls `oml` in parallel and returns only the final summary:

```python
mods = ["Orders.oml", "Orders_CS.oml", "Customers_CS.oml"]
found = parallel([("oml.read", {"args": ["check", m]}) for m in mods])
[helpers.oml.out(r)["summary"] for r in found]
```

See [Code Mode](code-mode.md) for details.

## 3. Use Specialist Agents & Minimal Skills

- `oml create` installs the `skill/` folder (~3.3k tokens for the default skill; reference files are loaded only when needed).
- `oml agents` generates focused specialist agent prompts (`data`, `logic`, `ui`, `review`) so each agent only loads instructions for its task.

## 4. Replay Browser Flows Without an AI Model

When testing your running app with `oml browser run`, `act` steps are recorded once into `.oml/browser-cache/`. Subsequent runs replay those actions deterministically with **zero** LLM calls. Use `oml browser cache` to list or manage recordings.

## 5. Spot Expensive Prompt Habits

Run `oml upskill collect` locally to analyze your own agent prompt logs (nothing leaves your PC) and see which repeated instructions or habits are costing the most tokens.

## Next Steps

- [When to Use CLI vs. MCP vs. Code Mode](mcp-vs-cli.md)
- [Code Mode](code-mode.md)
