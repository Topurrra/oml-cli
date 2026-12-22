# oml user guide

Use `oml` with OutSystems 11 to inspect modules, trace dependencies, check proposed changes and test a running application. You can work from PowerShell, the [dashboard or terminal menu](dashboard-and-menu.md), or your coding agent.

## Start here

**Analysts, architects and QA** can [review a story, trace a change or plan tests](analyst.md) with the read-only analyst edition. The guide includes setup and questions you can paste into your agent.

### Developer edition

1. [Install oml](install.md) and check the setup with `oml doctor --install --text`.
2. [Create a project](getting-started.md) from an exported `.oml` module, an `.oap` package or a folder.
3. [Read a module](read-a-module.md) to find the elements you need.
4. [Stage a change](change-a-module.md). Review and validate the new file before installing it.

A **module** is one `.oml` file. A **staged copy** is the proposed version in `staged/`. Installing replaces the target file on disk. Publishing updates the environment.

## Choose a task

| I want to… | Guide |
|---|---|
| Find new issues, compare versions or prepare release notes | [Checks and reviews](checks-and-reviews.md) |
| See which modules call an action and who may need to retest | [Architecture and impact](architecture.md) |
| Download modules, check versions or publish changes | [Service Studio](service-studio.md) |
| Move Traditional Web screens and logic to Reactive | [Migration](migration.md) |
| Inspect a deployed app or replay browser tests | [Running apps and tests](running-app-and-tests.md) |
| Search local guidance or extract text from a document | [Search and documents](search-and-parser.md) |
| Set permissions and decide which steps need approval | [Configuration and approvals](config-and-gates.md) |
| Resolve a failed command or setup warning | [Troubleshooting](troubleshooting.md) |

## Work with an agent

| I want to… | Guide |
|---|---|
| Set up my editor, MCP server or hooks | [Agent setup](mcp-vs-cli.md) |
| Run several commands in one Python program | [Code Mode](code-mode.md) |
| Share decisions and known issues across sessions | [Project memory](memory.md) |
| Return just the information an agent needs | [Saving tokens](saving-tokens.md) |
| Check a written plan against the project | [GitHub Spec Kit](spec-kit-sdd.md) |
| Give an agent its first task | [Agent instructions](../INSTRUCTION.md) |

## Reference

Run `oml --help` or `oml <command> --help`. For details, see the [command reference](../../skill/reference/commands.md), [spec keys](../../skill/reference/spec.md), [production rules](../../skill/rules.md), [feature list](../oml-full.md) and [privacy guide](../../SECURITY.md).
