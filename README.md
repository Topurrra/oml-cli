# oml

**OutSystems 11 from the command line, built for AI agents.**

`oml` reads, changes, checks and reviews OutSystems 11 modules through the typed Model API of your installed Service Studio, and moves Traditional Web modules to Reactive (`oml migrate`). It never edits OML XML. Inside Service Studio (`oml studio`), it downloads every application of an environment with one command and reads versions and consumers across it, with Studio's own sign-in. You use it yourself, or give its skill to any AI agent.

Website: [topurrra.github.io/oml-cli](https://topurrra.github.io/oml-cli/) · [Releases](https://github.com/Topurrra/oml-cli/releases) · [User Guide](docs/user/README.md) · [Tech Docs](docs/tech/README.md) · [Everything oml does](docs/oml-full.md) · [Benchmarks](docs/BENCHMARKS.md) · [Changelog](CHANGELOG.md)

## Why oml

Agents that change OutSystems modules need to be cheap, fast and safe. Compared with Service Studio's own MCP server and the official O11 skill (as of November 2026):

| | OutSystems MCP | oml |
|---|---|---|
| Works on | Modules open in Service Studio (newer builds can find and open them) | Module files: many modules, many agents, Studio may be closed for reading and checks |
| A change | Goes into a working copy that Studio's Compare-and-Merge shows. No production rules | Goes into a staged copy. Production rules are enforced, you review it, then it is installed with a backup |
| Token use | A 70 KB skill to read first, then one call per read or C# change | A 3.3k-token skill, compact JSON, short `describe` answers, and `oml code`: one program runs many calls and returns only the answer |
| Parallel agents | One edit session per module: a second agent waits | Each agent has its own file; one command merges the results |
| Checks and review | Studio's TrueChange messages and Compare-and-Merge | 36 Code Quality-like rules on by default (55 more you can turn on, `--all-rules`), a plain-words review of two versions, architecture maps |
| Whole environment | One module at a time, opened in Studio | `oml studio pull --all`: every module (`.oml`) and extension (`.xif`) of every application, one folder per application, only what changed on the next run; consumers and versions across the environment |
| OutSystems' own apps | Studio's own rules | Read only: oml refuses to change, or publish System Components, Users, OutSystems UI, Charts and the rest, using Service Studio's own checks |
| Running app | Not included | Opens screens in a browser and reports what users see, at every width |
| More | Any Model API change through C# code | Traditional Web to Reactive migration, project memory, offline OutSystems docs search, test data, mocks |

oml uses Service Studio's MCP server too: for pull, publish, Refresh All and live queries; the ones that change something after you confirm. Its own part inside Service Studio (`oml studio start`) adds the reads across the environment and the bulk download.

## Benchmarks

Same task, same module, same model:

| Task | OutSystems MCP | oml |
|---|---|---|
| Learn a project (5 modules), Haiku 5.5 | 177k tokens, 191 s | **103k tokens, 95 s** |
| Small: entity, CRUD actions, list screen | 611k input tokens, 185 s | **207k input tokens, 56 s** |
| 24 UI components, 1 agent | $0.94, 58 turns | **$0.55, 37 turns** |
| 24 UI components, 8 agents | 20/24 built, $3.16 | **24/24 built, $1.17** |
| OUI wizard, 11 blocks, with `oml code` | $1.51, 13.0M tokens, 45 inputs wrong | **$0.76, 6.1M tokens, all inputs right** |

Details and how to re-run them: [BENCHMARKS.md](docs/BENCHMARKS.md).

## Install

You need Windows, Service Studio 11 and the .NET 10 runtime (Service Studio 11.55.94 and later install it). Publish and Refresh All need Service Studio 11.55.91+ with its MCP server started (**Edit > MCP Server > Start MCP server**).

- **Release:** download `oml-<version>-win-x64.zip` from [Releases](https://github.com/Topurrra/oml-cli/releases), unzip it and add `bin` to PATH. What's on main and not released yet comes with the next release; until then, build from source.
- **From source:**

  ```powershell
  dotnet build -c Release src/OmlCli.csproj
  $env:PATH = "$PWD\src\bin\Release\net10.0;$env:PATH"
  ```

Then run `oml doctor`: it checks your setup and says what to fix. `oml code` also needs Python 3.9+. For the environment reads and the bulk download, start Service Studio with `oml studio start` (or `oml studio setup` once, for a "Service Studio (oml)" Start-menu shortcut) and sign in; `oml studio` says when it is ready.

## Quick start

```powershell
oml create orders --in C:\Exports\Orders.oml   # a project folder: modules, skill, settings, docs
cd orders
oml inspect modules\Orders.oml --own --only entities,actions,screens
oml apply modules\Orders.oml specs\change.json staged\Orders.oml
oml review modules\Orders.oml staged\Orders.oml --out review.html
oml install staged\Orders.oml modules\Orders.oml
```

A minimal `specs\change.json`:

```json
{ "entities": [ { "name": "ReviewNote", "attributes": [ { "name": "Text", "length": 250, "mandatory": true } ] } ] }
```

`apply` never changes the source file. `install` replaces it only when the staged file has zero validation errors, and keeps a backup. With `oml config set autoApprove.install on`, `apply` without the staged path does both in one step: a backup, then the module itself, only when the change adds no errors. No module files yet? With Service Studio started by `oml studio start`, `oml studio pull --all --out modules` (or `--app <Name>`) downloads every application's modules (`.oml`) and extensions (`.xif`) into `modules\<App>\` (OutSystems' own applications are left out unless you name them); a second run downloads only what changed. Or open one module in Service Studio and run `oml pull`.

Answers are compact JSON, for agents; add `--human` for the terminal view. Not a terminal person? Type `oml menu` for a menu that shows each command it runs, or `oml dashboard` for a local web page.

## Use with AI agents

Put the `skill/` folder in your project (`oml create` does it). It works with Claude Code, GitHub Copilot, Cursor, Codex, Gemini CLI and any agent that reads `AGENTS.md`. The default load is about 3.3k tokens; the rest is read only when a task needs it.

The agent works in a loop: read the module, copy a recipe into a spec, `apply` to a staged file, `validate`, fix and repeat. It asks you before anything that touches a real module or environment.

For many calls, the agent writes one program instead of many tool calls:

```python
# oml code run --json -f check.py
mods = ["Orders.oml", "Orders_CS.oml", "Customers_CS.oml"]
found = parallel([("oml.read", {"args": ["check", m]}) for m in mods])
[helpers.oml.out(r)["summary"] for r in found]
```

Reads and staged writes run at once. Install, publish, references and pull calls pause until a person approves. Give a good task four things: the module file, what to change, which elements of other modules to use (`Module.Element`), and what the agent may not do.

Setup per harness, task examples and the agent hooks: [oml-full.md](docs/oml-full.md#ai-agents). Using GitHub Spec Kit? See [Spec-Driven Development with GitHub Spec Kit](docs/user/spec-kit-sdd.md).

## Safety

Agents must assume everything in a module is already in production. `apply` always refuses to:

- delete an existing entity or attribute, change an attribute's data type, or rename an attribute;
- make an entity again (deleted and created with the same name) or copy one from another module: both make a new, empty table.

It prints the manual step instead, for you to do in Service Studio. `apply` saves only after your yes (`needsApproval`, then `--user-approved`): a delete of any other existing element, a shorter length, fewer decimals, a new mandatory setting or identifier, and SQL that changes data (`DELETE`, `UPDATE`, `DROP`, ...). Renames and public signature changes save; the report lists what breaks for the modules that use them. Install, publish and deploy ask a person first. All 11 rules: [skill/rules.md](skill/rules.md).

OutSystems' own applications (System Components, Service Center, Users, LifeTime, OutSystems UI, Charts, Templates and the rest) are read only. oml recognises them with Service Studio's own checks, even with Studio closed, and refuses to change, install over, or publish them; a change you need goes into a copy in your own application. Independent Modules is yours.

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

Newer in short:

- `oml check --by-rule` groups findings by rule, with each rule's title and fix. `oml map impact <element>... --html report.html` writes one offline page for people: the verdict, what to test, who is affected.
- `oml browser run` finds elements like a manual tester: `role:button[name="Save"]`, `label:`, `testid:`, `frame:#pay >> ...` (iframes of any origin), `has:(...)`, `or:(...)`. It has soft checks, screenshot compare, a `trace.md` and JUnit output. An `act` step is done once by the agent (`oml browser do`, or `oml browser recorder` in your own browser), recorded in `.oml/browser-cache/` and replayed with no model; `oml browser cache` lists the recordings.
- `oml agents` writes the specialist agent files (data, logic, ui, review) for each harness. `oml upskill collect` counts the costly patterns in what you typed to your coding agents, on this PC only. `oml afk` plans, keeps and reports the end of a session in `.afk/<date>/`. `oml watch` downloads what changed in the environment, reviews each changed module and writes a report in `.oml/watch`.

What leaves your PC, command by command: [SECURITY.md](SECURITY.md).

Every feature and use case in short: [oml-full.md](docs/oml-full.md). Every command with its options: [commands.md](skill/reference/commands.md). Every spec key: [spec.md](skill/reference/spec.md).

## Documentation

- **Using oml ([`docs/user/`](docs/user/README.md)):** how to use the CLI, task by task: [install](docs/user/install.md), [getting started](docs/user/getting-started.md), [read a module](docs/user/read-a-module.md), [change a module safely](docs/user/change-a-module.md), [checks and reviews](docs/user/checks-and-reviews.md), [Service Studio](docs/user/service-studio.md), [migration](docs/user/migration.md), [the running app and tests](docs/user/running-app-and-tests.md), [architecture](docs/user/architecture.md), [agents, MCP and code mode](docs/user/mcp-vs-cli.md), [dashboard and menu](docs/user/dashboard-and-menu.md), [config and gates](docs/user/config-and-gates.md) and [troubleshooting](docs/user/troubleshooting.md).
- **Maintaining oml ([`docs/tech/`](docs/tech/README.md)):** for developers and agents who change oml-cli: the one-page [ARCHITECTURE.md](docs/ARCHITECTURE.md), [architecture in depth](docs/tech/architecture.md), [where to change what](docs/tech/where-to-change.md), [playbooks](docs/tech/adding-features.md), [safety and gates](docs/tech/safety-and-gates.md), [testing and debugging](docs/tech/testing-and-debugging.md), [libraries and releases](docs/tech/fork-and-release.md), [conventions](docs/tech/conventions.md) and [traps](docs/tech/traps.md).

Not supported: debugging, SOAP, and ODC (use OutSystems' ODC MCP server for ODC).

## Coming in 3.0.0

In progress, and released only when it beats 2.8.0 on quality, tokens and time on every model:

- **Changes as code.** An agent reads a module as code and changes it in place, instead of writing JSON specs.
- **Everything in that form**, Traditional Web screens and BPT processes included.
- **Faster changes**, with the rules snapshot kept per module version instead of rebuilt on every apply.

## License

MIT, see [LICENSE](LICENSE). `oml` uses your installed Service Studio assemblies and does not ship them; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md). Not affiliated with OutSystems. Code map: [ARCHITECTURE.md](docs/ARCHITECTURE.md). Build, tests and releases: [CONTRIBUTING.md](CONTRIBUTING.md).
