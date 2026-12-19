# How agents use oml

Start with [setup and tools available today](#available-today). The [worked examples](#after-all-waves-ship) show the experience proposed in the [W0–W7 plan](implementation-plan.md). The [research report](research.md) documents the baseline and includes a repeatable MCP measurement.

## Available today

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

4. Test the connection with the following prompt. Inspect the tool invocation to confirm that the request actually used the MCP server. The [2.9.1 installation check](../../../src/Cli/DoctorInstall.cs#L251-L270) looks for Copilot settings in several locations but associates the workspace-root `.mcp.json` with Claude Code. Test the live call even if the configuration check is inconclusive.

> Use the oml MCP read tool to show the supported options for check. Do not use the terminal or change files.

The MCP call should select `read` with these arguments.

```json
{"args":["check","--help"]}
```

5. Confirm a second call can see the intended application, for example `map brief --module Orders` if the project map contains Orders. A help response proves the connection only. If the map is unavailable, verify the launch directory. For staging through MCP, make `write` available under the project’s policy. A client with only `read` can inspect and recommend changes. Keep `gated` subject to separate human approval. A tool’s availability grants no approval for a specific action.

### Connect another provider

- **Claude Code** can launch the same server. With `oml` on PATH, the [Claude Code command form](https://code.claude.com/docs/en/mcp) is `claude mcp add --transport stdio oml -- oml mcp`.
- **Codex, Cursor or another tool-enabled client** can use the shell with the project instructions or register the same executable and `mcp` argument in its own stdio configuration format. Check which instructions and [hooks](https://code.visualstudio.com/docs/agent-customization/hooks) are actually active. Hook support and model usage counters vary by client.
- **Switching clients** does not transfer a private chat. Today, `oml memory handoff` can provide project context. After W3, a second client with access to the same workspace can also open a saved change report by ID and verify the exact artifacts it describes.

### Example sequence with current commands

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

## After all waves ship

The examples below are desired behavior. They use illustrative module names and numbers. No benchmark or live deployment is implied.

### 1. A developer changes a public action in Copilot

> Cap manual discounts at 20% in SaveOrder. Show every affected caller, stage the change and give QA a test plan. Do not install or publish.

- **Copilot** reads the project rules and checks what “cap” means. If requirements leave open whether to reject or clamp a value over 20%, it asks the owner before changing behavior.
- **oml** resolves the target and looks up affected callers. The agent receives a compact summary and requests detail for a specific consumer. A stale map appears as a coverage gap.
- **The agent** prepares a spec and stages a separate file using an allowed route. W1 explains routing and W2 assists if a command stalls. W0 measures the actual responses.
- **QA** gets the W3 report with changed action, affected screens and integrations, rule findings and boundary cases such as 19.99%, 20% and 20.01%. A possible summary is “Two consumers affected. Three scenarios generated. None executed. Runtime validation pending.” No deployment is triggered.

### 2. QA continues the same change in another client

> Open the discount change report. Show which tests are missing and why each consumer is affected.

The agent reads the shared report and checks the staged digest. QA can inspect the path from a changed action to a checkout screen, run an approved regression suite in a disposable environment and attach its output. The report links results only to the tested revision. A different build remains an independent observation. A changed staged file requires a fresh check. QA owns exploratory cases such as currency rounding, permissions and overrides.

### 3. A large application needs a review

> Check the 80 modules in this project. Show new high-severity findings by application. Stop if the project map is incomplete.

A shell-capable agent can choose Code Mode to aggregate independent reads. An MCP client can request narrower calls. W1 provides progress, cancellation and selected details. If one module fails, the summary names it and preserves the completed work. A fresh run can reuse only evidence whose inputs and policy still match. W6 can recommend a previously effective route when sufficient comparable evidence exists.

### 4. Two developers or agents edit related features

> One worker changes the discount rule. A second updates the checkout screen. Have a reviewer check their combined change.

With W5, workers in a shared project claim the intended action and screen, write separate specs and publish short findings. Overlapping ownership or a changed public signature prompts coordination. The integrator combines compatible specs on the original revision and reruns the complete W3 review. If the client cannot spawn workers, one agent can run the steps in sequence.

### 5. A team improves its own agent instructions

> Our agents keep dumping full inventories to find callers. Test a better instruction before the next release.

W0 shows returned bytes, retries and actual cost where available. W6 identifies repeated behavior across comparable successful tasks. W4 compares existing instructions against a candidate that starts with `map uses`. It rejects a faster result that misses a caller. A maintainer reviews the evidence and can accept or undo the change. W7 reruns the cases on later versions, with paid trials kept separate from ordinary offline checks.

**Practical limit.** An agent still needs access to the project, tools and relevant evidence. No wave assumes that every model will select the best tool, report cost or support hooks. The repeatable parts stay available through the CLI so a person or CI job can inspect the same work.
