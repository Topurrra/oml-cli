# oml user guide

oml reads, changes, checks and migrates OutSystems 11 modules from the command line. This guide is for people who use it. How oml is built is in [docs/tech](../tech/README.md).

## Start here

1. [Install oml](install.md) and run `oml doctor`.
2. [Make a project and run it the first time](getting-started.md).
3. [Read a module](read-a-module.md).
4. [Change it safely](change-a-module.md): stage, check, apply, install with your approval.

Prefer clicking to typing? Run `oml dashboard` or `oml menu` ([dashboard and menu](dashboard-and-menu.md)).

Two terms you will see everywhere:

- **Module**: one `.oml` file, a single OutSystems module.
- **Staged copy**: a new `.oml` file in `staged/` that holds a change. Your real module stays as it was until you install the staged copy.

## The pages, in the order you need them

| Page | What it is for |
|---|---|
| [Install](install.md) | Get oml on your PC and check that it works. |
| [Getting started](getting-started.md) | Create a project, bring in modules, do the first read. |
| [Read a module](read-a-module.md) | See what a module holds without opening Service Studio. |
| [Change a module](change-a-module.md) | Stage a change, review it, install it with a backup. |
| [Checks and reviews](checks-and-reviews.md) | Find rule problems, and see what a change did. |
| [Service Studio](service-studio.md) | Download modules, publish, refresh references, read the whole environment. |
| [Migration](migration.md) | Move a Traditional Web module to Reactive. |
| [The running app and tests](running-app-and-tests.md) | Look at the live app, drive it like a tester, plan tests, mock APIs. |
| [Architecture](architecture.md) | See modules, layers and dependencies, compare with an earlier run, find who is affected by a change. |
| [Agents, MCP and code mode](mcp-vs-cli.md) | Choose how an AI agent talks to oml. |
| [Code mode](code-mode.md) | Run many oml calls in one Python program. |
| [Project memory](memory.md) | Keep decisions and traps between sessions. |
| [Search and document parser](search-and-parser.md) | Read documents and search the OutSystems docs offline. |
| [Saving tokens](saving-tokens.md) | Keep agent costs low. |
| [Spec-driven development](spec-kit-sdd.md) | Use GitHub Spec Kit with oml. |
| [Dashboard and menu](dashboard-and-menu.md) | The web page and the terminal menu. |
| [Config and gates](config-and-gates.md) | Settings, what needs your yes, what is always refused. |
| [Troubleshooting](troubleshooting.md) | Exit codes and fixes for the common failures. |

## More

- Every command and option: `oml --help`, `oml <command> --help`, or [commands.md](../../skill/reference/commands.md).
- Every key of a change spec: [spec.md](../../skill/reference/spec.md).
- The production rules: [rules.md](../../skill/rules.md).
- Working with AI agents, in one page: [INSTRUCTION.md](../INSTRUCTION.md).
- One table of every feature: [oml-full.md](../oml-full.md).
- What leaves your PC: [SECURITY.md](../../SECURITY.md).
