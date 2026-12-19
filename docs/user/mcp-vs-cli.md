# Agents, MCP and code mode

[Back to the guide](README.md)

Use the CLI for individual commands, MCP for an agent that calls tools, or Code Mode to filter and combine several answers.

**MCP** (Model Context Protocol) is a standard way for an agent to call tools. A **tool** is a named call the agent can make.

## Set up an agent in a new project

Most agents just run `oml` in a shell. Set that up once:

```powershell
oml create orders --in C:\Exports\Orders.oml
Set-Location orders
oml hooks install
oml hooks status
```

`oml create` writes `AGENTS.md` and `CLAUDE.md`, which tell agents to use oml and follow the rules. `oml hooks install` adds optional guards (see below). Then start your agent in the project folder.

## Try a read-only task in VS Code

Open the project folder in VS Code and start a Copilot agent session. Ask it to do the following.

> Use oml to inspect modules\Orders.oml. List the server actions that belong to Orders and show the inputs of SaveOrder if it exists. Leave the module unchanged.

Check the commands or MCP calls in the session. If the agent cannot run a command, enable its terminal tools or set up the MCP server.

## Choose how to call oml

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

Use `--select` with a path such as `hits[0].title`. Omit the option to request the whole answer. An empty path is an error.

For example, `oml doc --search entity --select hits --out doc.json` saves the hits array. The summary's `next` commands repeat the search. Use `hits.length` to count the results or `hits[0]` to read the first one. Open the saved file if you need the original results after the documentation changes.

To add oml to an agent's MCP list, `oml doctor --install` prints the exact entry for GitHub Copilot and for Claude Code. For GitHub Copilot and Claude Code there is also `oml plugin export --out <dir>`, which writes oml as a plugin with the skill and read-only helper agents.

## Which agents get the guards

Hooks run locally. Depending on your agent, they can block direct edits to `.oml` files, limit unnecessary reference reads and remind you to save project decisions.

| Agent | Guards |
|---|---|
| Claude Code, Cursor | Yes |
| GitHub Copilot (VS Code, the app, the CLI) | Yes. If they seem off, turn on agent hooks in Copilot's settings. |
| Codex | Yes, after you trust the project in Codex |
| Gemini CLI | Yes |
| Copilot cloud agent on github.com, Windsurf, Cline, Kiro | Check that the client loads `AGENTS.md`. These hooks do not run there. |

`oml hooks status` shows what is installed. Run `oml hooks install` again after you move oml.

## Specialist agents

`oml agents install --agent claude` writes a review agent file for your tool. The agent that does the work loads the OutSystems rules it needs with `oml doc oml-data`, `oml-logic` or `oml-ui`. Files you edited stay.

## Check approval settings

The default instructions use staged copies and require approval for sensitive operations. Check [configuration and approvals](config-and-gates.md) for project overrides.

## Troubleshooting

- The agent cannot find `oml`: put its folder on PATH for the agent's shell, or call it by full path.
- An MCP tool says a command "is not a command of oml mcp": it is a person-only command, or it needs another tool. The message says which.
- A gated call hangs: it is waiting for approval (see [Code mode](code-mode.md)).
- More: [Troubleshooting](troubleshooting.md).

Continue with [Code mode](code-mode.md).
