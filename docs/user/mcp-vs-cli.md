# Agents, MCP and code mode

[Back to the guide](README.md)

Choose how an AI agent talks to oml: the command line, an MCP server, or code mode. All three run the same commands and the same safety rules.

**MCP** (Model Context Protocol) is a standard way for an agent to call tools. A **tool** is a named call the agent can make.

## The common case

Most agents just run `oml` in a shell. Set that up once:

```powershell
oml create orders --in C:\Exports\Orders.oml
oml hooks install
```

`oml create` writes `AGENTS.md` and `CLAUDE.md`, which tell agents to use oml and follow the rules. `oml hooks install` adds optional guards (see below). Then start your agent in the project folder.

## Pick a way

| Way | Use it when | How |
|---|---|---|
| The `oml` command line | You, scripts, CI, one or two commands | Runs one command and exits. JSON by default, `--human` for tables. |
| `oml mcp` | The agent prefers MCP tools to a shell | A server with three tools: `read`, `write`, `gated`. Each takes the oml command line as a list: `{"args": ["inspect", "Orders.oml", "--own"]}`. |
| `oml code` | Three or more calls, loops over modules, or filtering big answers | One Python program makes many calls and returns only the result. See [Code mode](code-mode.md). |
| Service Studio's own MCP server | You want Service Studio itself to publish or refresh | Started in Service Studio under Edit, then MCP Server. oml uses it for `pull`, `publish` and `references`. |

The three `oml mcp` tools:

- `read`: commands that only read, such as `inspect`, `describe`, `find`, `check`, `doc`, `memory recall`.
- `write`: commands that write new files, such as `apply` and `new`.
- `gated`: `install`, `publish`, `pull`, `references`. A person approves each call.

Three tools keep the agent's context small. Calling a command with the wrong tool returns a message that names the right one.

To add oml to an agent's MCP list, `oml doctor --install` prints the exact entry for GitHub Copilot and for Claude Code. For GitHub Copilot and Claude Code there is also `oml plugin export --out <dir>`, which writes oml as a plugin with the skill and read-only helper agents.

## Which agents get the guards

`oml hooks install` adds guards that cost no tokens: no reading huge references whole, no editing `.oml` files by hand, no calling the test-data API around oml, and a one-time reminder to save memory at the end of a session that changed something.

| Agent | Guards |
|---|---|
| Claude Code, Cursor | Yes |
| GitHub Copilot (VS Code, the app, the CLI) | Yes. If they seem off, turn on agent hooks in Copilot's settings. |
| Codex | Yes, after you trust the project in Codex |
| Gemini CLI | Yes |
| Copilot cloud agent on github.com, Windsurf, Cline, Kiro | No guard. The agent still follows `AGENTS.md`. |

`oml hooks status` shows what is installed. Run `oml hooks install` again after you move oml.

## Specialist agents

`oml agents install --agent claude` writes a review agent file for your tool. The agent that does the work loads the OutSystems rules it needs with `oml doc oml-data`, `oml-logic` or `oml-ui`. Files you edited stay.

## What agents never do on their own

They work on staged copies, and they ask before `install`, `publish`, `references` and deletes. [Config and gates](config-and-gates.md) says how to change that for yourself. More for agents and for you: [INSTRUCTION.md](../INSTRUCTION.md).

## If it fails

- The agent cannot find `oml`: put its folder on PATH for the agent's shell, or call it by full path.
- An MCP tool says a command "is not a command of oml mcp": it is a person-only command, or it needs another tool. The message says which.
- A gated call hangs: it is waiting for approval (see [Code mode](code-mode.md)).
- More: [Troubleshooting](troubleshooting.md).

Next: [Code mode](code-mode.md).
