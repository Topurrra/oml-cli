# When to Use CLI vs. MCP vs. Code Mode

[Back to User Guide](README.md)

`oml` supports four ways to work with OutSystems 11. Picking the right one keeps things fast, safe, and cheap.

| Mode | Best For | How It Works |
|---|---|---|
| **`oml` CLI** | Humans in a terminal, scripts, CI checks, single quick commands | Runs one command and exits (`--human` for tables, default for compact JSON). Background workers accelerate repeated commands automatically. |
| **`oml mcp`** | AI agents that prefer MCP tools over shell commands, or long interactive sessions | Runs a stdio JSON-RPC 2.0 server with 3 tools: `read`, `write`, and `gated`. Keeps read-only `.oml` models open in memory between calls (`Model.Borrow`). |
| **`oml code`** | Multi-step workflows, checking/editing multiple modules at once | Runs a sandboxed Python script that calls `oml mcp` in parallel and returns only the final result to the AI model. |
| **Service Studio MCP** | Publishing, Refresh All, or live environment queries inside an open Studio window | OutSystems' built-in MCP server (**Edit > MCP Server > Start MCP server**). `oml` delegates `pull`, `publish`, and `references` to it when you confirm. |

## How `oml mcp` Organizes Tools

Instead of exposing 50+ separate tool schemas (which bloat an AI agent's context window), `oml mcp` exposes just **three** tools:
1. **`read`** — Read-only commands (`inspect`, `describe`, `find`, `check`, `doc`, `memory recall`, etc.). Runs in parallel on warm workers.
2. **`write`** — Staged edits (`apply`, `new`, `memory add`, etc.). Runs serialized after pending reads.
3. **`gated`** — Sensitive operations (`install`, `publish`, `pull`, `references`). Controlled by project config and requires human approval.

## Rule of Thumb

- **1–2 simple reads or a single `apply`:** Use `oml` CLI or `oml mcp` (`read` / `write`).
- **3+ reads, looping over modules, or filtering large outputs:** Use `oml code`.
- **Whole-environment download or cross-module consumer search:** Start Studio with `oml studio start` and use `oml studio pull --all` / `oml studio consumers`.
- **Publishing to your server:** Use `oml publish` (which goes through Service Studio's MCP server after approval).

## Next Steps

- [Code Mode](code-mode.md)
- [Saving Tokens with AI Agents](saving-tokens.md)
