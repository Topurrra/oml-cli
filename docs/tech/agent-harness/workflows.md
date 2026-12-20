# How agents use oml

Choose a connection based on where the client runs and which commands it needs.

## Choose a connection

The agent application decides which tools the selected model can call. The model can change inside VS Code while the same local `oml` executable, project rules and staged files remain in use. A model API alone cannot run a local process. The client needs a shell, an MCP connection or a service you control that runs the tools.

| Client capability | How work happens | Limits |
| --- | --- | --- |
| Integrated terminal tools | The agent uses `oml` from the [project root](../../user/getting-started.md). It reads the project instructions and invokes a small command for each question. | Shell access has its own permissions. An MCP tool filter does not restrict the shell. |
| MCP over stdio | The client starts `oml mcp` and sends a tool name and an array of arguments. | The server can access files available to its process. Some commands are reserved for people. |
| Terminal plus Code Mode | For many reads the agent writes a short Python program and runs `oml code run`. The program can issue parallel reads, filter results and return a summary. | Requires [Code Mode prerequisites](../../user/code-mode.md). An MCP-only client cannot launch arbitrary Code Mode programs through the three tools. |
| Hosted or remote agent | Run supported commands where the checkout, runtime and inputs are available, or delegate to an existing authorized runner. | A remote session has no automatic access to a Windows workstation or its modules. The commands that load modules still need their usual dependencies. |
| CI without a model | A script runs known commands on fixed inputs and evaluates their outputs. | CI needs the appropriate runtime and evidence. It cannot infer a business requirement or mark an unexecuted scenario as passed. |

### Connect VS Code Copilot

1. Install oml on the machine where the agent tools will run. Open the generated application project folder containing `modules/`, `changes/` and `staged/`. From its terminal, run `oml doctor --install` and `oml hooks status`. Review the report. [Optional hooks](../../user/mcp-vs-cli.md#which-agents-get-the-guards) provide additional guidance where supported.
2. For a shell-capable agent, ask it to use the project instructions and run `oml check --help`. To use MCP, open **Chat: Open Customizations** in the Command Palette, select **MCP Servers** and add a **Command (stdio)** server named `oml`. Its launch command is `oml mcp`. Use the installed executable’s full path if VS Code cannot resolve it. Review the selected scope and any trust prompt. See the [VS Code connection guide](https://code.visualstudio.com/docs/agent-customization/mcp-servers).
3. For the native Copilot harness, a workspace-root `.mcp.json` can contain the following read-only tool selection. Merge the entry into any existing configuration. The user configuration is `~/.copilot/mcp-config.json`. Check the format for the active client in the [configuration reference](https://code.visualstudio.com/docs/agents/reference/mcp-configuration).

```json
{
  "mcpServers": {
    "oml": {
      "type": "stdio",
      "command": "oml",
      "args": ["mcp"],
      "tools": ["read"]
    }
  }
}
```

An existing editor-managed `.vscode/mcp.json` uses a different top-level key. Here is that format for reference. Choose the format for the active client. Avoid registering the same server twice.

```json
{
  "servers": {
    "oml": {
      "type": "stdio",
      "command": "oml",
      "args": ["mcp"]
    }
  }
}
```

4. Ask the client to make a read-only call. Check the tool invocation to verify that it used MCP.

> Use the oml MCP read tool to show the supported options for check. Do not use the terminal or change files.

The MCP call should select `read` with these arguments.

```json
{"args":["check","--help"]}
```

5. Confirm a second call can see the intended application, for example `map brief --module Orders` if the project map contains Orders. A help response proves the connection only. If the map is unavailable, verify the launch directory. For staging through MCP, make `write` available under the project’s policy. A client with only `read` can inspect and recommend changes. Keep `gated` subject to separate human approval. A tool’s availability grants no approval for a specific action.

### Connect another provider

- **Claude Code** can launch the same server. With `oml` on PATH, the [Claude Code command form](https://code.claude.com/docs/en/mcp) is `claude mcp add --transport stdio oml -- oml mcp`.
- **Codex, Cursor or another tool-enabled client** can use the shell with the project instructions or register the same executable and `mcp` argument in its own stdio configuration format. Check which instructions and [hooks](https://code.visualstudio.com/docs/agent-customization/hooks) are actually active. Hook support and model usage counters vary by client.
- **Switching clients** does not transfer private chat history. Run `oml memory handoff --explain` in the same project to check recent decisions and their sources.

### Review a staged change

Assume the project map exists, `Orders.oml` contains a public `SaveOrder` action and the agent has prepared an approved change spec at `changes/discount.json`. Run from the application project root. The agent should inspect each result before moving on. Use a new staging destination on each attempt.

```powershell
# Investigate before editing
oml map uses SaveOrder
oml describe modules/Orders.oml SaveOrder
oml spec check changes/discount.json --module modules/Orders.oml
```

Stop on a failed spec check or a policy refusal. With authority to stage the proposed change, the next commands compare a separate candidate with the original.

```powershell
oml apply modules/Orders.oml changes/discount.json staged/Orders-discount.oml
oml review modules/Orders.oml staged/Orders-discount.oml
oml check --diff modules/Orders.oml staged/Orders-discount.oml
oml test scenarios modules/Orders.oml staged/Orders-discount.oml
```

A nonzero result needs interpretation. For example, `check --diff` can report new findings. A failed `apply` gives no basis for reviewing an old staged file. The final command generates scenarios. Execution of those scenarios and any install or publish decision are separate work.
