# oml

Work with OutSystems 11 modules from PowerShell, your editor or an AI agent. Inspect a module, trace its callers, review a proposed change and validate a staged copy before replacing a file.

[Download a release](https://github.com/Topurrra/oml-cli/releases) · [User guide](docs/user/README.md) · [Maintainer guide](docs/tech/README.md) · [Changelog](CHANGELOG.md) · [Website](https://topurrra.github.io/oml-cli/)

Working on a story, a design review or a test plan? [Use the read-only analyst edition](docs/user/analyst.md) to check it against the application.

## Why oml

In [local benchmarks](docs/BENCHMARKS.md), search returned **98.8% less text** than reading all 19 guides, and the parser reduced the homepage by **59.1%** when converting HTML to Markdown.

Code Mode combined three memory checks into **one agent call**, cutting reply tokens by **86%** and median time by **65%**. Sampling 256 characters of a saved 32 KiB field used **98.6% fewer reply tokens** than fetching it all.

| Task | Where to start |
|---|---|
| Understand a module without opening it in Studio | [List its elements and follow an action](docs/user/read-a-module.md) |
| Plan a change across applications | [Trace dependencies and export an impact report](docs/user/architecture.md) |
| Review a change with developers and QA | [Compare two versions, check rules and prepare test notes](docs/user/checks-and-reviews.md) |
| Work on an environment | [Download modules, check versions and refresh references](docs/user/service-studio.md) |
| Repeat a browser test | [Record and replay a test against a running app](docs/user/running-app-and-tests.md) |
| Move from Traditional Web to Reactive | [Plan the migration and review manual work](docs/user/migration.md) |

## Install

For Apple silicon, follow the [macOS build and setup guide](docs/tech/macos.md).

Use Windows x64 with Service Studio 11 and the .NET 10 runtime. Extract the [release ZIP](https://github.com/Topurrra/oml-cli/releases), add its `bin` directory to your user `PATH` and open a new PowerShell window.

```powershell
oml version
oml doctor --install --text
```

[Installation](docs/user/install.md) covers prerequisites and troubleshooting. To build from source, follow [CONTRIBUTING.md](CONTRIBUTING.md).

## Quick start

Replace the example path with an exported module. These commands create a project, show the elements owned by the module and check it for common issues.

```powershell
oml create orders --in C:\Exports\Orders.oml
Set-Location orders
oml inspect modules\Orders.oml --own --only entities,actions,screens --human
oml check modules\Orders.oml --human
```

Omit `--human` for JSON. Run `oml dashboard` for the local web interface or `oml menu` for an interactive terminal.

### Review a first change

For a module that does not already contain `ReviewNote`, save this example as `changes\note.json`.

```json
{
  "entities": [{
    "name": "ReviewNote",
    "attributes": [{ "name": "Text", "type": "Text", "length": 250, "mandatory": true }]
  }]
}
```

Run each command after the previous step succeeds.

```powershell
oml spec check changes\note.json --module modules\Orders.oml
oml apply modules\Orders.oml changes\note.json staged\Orders.oml
oml validate staged\Orders.oml --warnings
oml review modules\Orders.oml staged\Orders.oml --out review.html
```

Open `review.html` and check the new entity, validation messages and any affected consumers. The original file is still in `modules`. Follow [Change a module safely](docs/user/change-a-module.md) when you are ready to install the staged copy. Publishing to an environment is a separate step.

## Use with AI agents

`oml create` prepares the project instructions and skills. Start your agent in the project folder. Give it the module, expected result, elements it can reuse and anything it must leave untouched.

> In Orders.oml, find the action that saves an order. List the checks before the first write, identify callers and suggest regression cases. Leave all files unchanged.

- [CLI, MCP and hooks](docs/user/mcp-vs-cli.md) covers Copilot, Claude Code, Cursor, Codex and other clients.
- [Code Mode](docs/user/code-mode.md) runs several calls in one Python program and returns a smaller result. It requires Python 3.9 or later.
- [Project memory](docs/user/memory.md) keeps decisions and known issues available between sessions.
- [Spec Kit](docs/user/spec-kit-sdd.md) connects planned work to module checks.

## Safety

Review [project settings](docs/user/config-and-gates.md) before granting approvals. The default workflow stages edits. `install` replaces a local file and keeps a backup. Projects can opt into automatic approvals.

`apply` refuses operations that can discard existing data, such as deleting an entity, renaming an attribute or changing its data type. Some changes, including shortening a field, require explicit approval. Review the [production rules](skill/rules.md) and [what leaves your PC](SECURITY.md). Platform applications are read-only.

## What it covers

| Area | Commands |
|---|---|
| Read a module | `inspect`, `describe`, `find`, `query`, `flow`, `tree`, `export` |
| Change a module | `apply`, `validate`, `install`, `new`, `spec`, `translations` |
| Check and review | `check` (`--by-rule`), `review`, `architecture`, `map impact --html` (a plain impact report), `watch` (what changed in the environment) |
| Whole environment | `studio start`, `studio apps`, `studio modules`, `studio pull --all`, `studio versions`, `studio consumers`, `studio search`, `studio deps` |
| Service Studio | `pull`, `publish`, `references`, `studio` |
| Migration | `migrate plan`, `migrate status`, `migrate check` |
| Running app | `browser page`, `look`, `sweep`, `run`, `record`, `diff`, `do`, `recorder`, `cache` |
| Tests | `test bdd`, `test scenarios`, `test data` |
| Whole applications | `map`, `mock` |
| Agents | `code`, `mcp`, `batch`, `memory`, `learn`, `hooks`, `doc`, `agents`, `upskill`, `afk` |
| For people | `menu`, `dashboard`, `menu explorer`, `dashboard --change` |
| Packages and assets | `app`, `extension`, `font`, `image` |

This project targets OutSystems 11. Debugging, SOAP and ODC are outside its scope.

## Documentation

- [User guide](docs/user/README.md) · [Feature list](docs/oml-full.md) · [Command reference](skill/reference/commands.md) · [Change spec](skill/reference/spec.md)
- [Maintainer guide](docs/tech/README.md) · [Code map](docs/ARCHITECTURE.md) · [Build and tests](CONTRIBUTING.md)

## Benchmarks

The [benchmark report](docs/BENCHMARKS.md) records tasks, models, token counts, timings and reproduction steps. Results depend on the task, model and project.

## Coming in 3.0.0

The 3.0 roadmap includes source-style editing, Traditional Web and BPT support in that representation, and reuse of rule snapshots across changes. The examples above use the current JSON spec workflow.

## License

[MIT](LICENSE). The distribution uses your local Service Studio assemblies and does not bundle them. See [third-party notices](THIRD-PARTY-NOTICES.md). This project is independent of OutSystems.
