# Everything oml does

Find a task below, then run `oml <command> --help` for options. The [user guide](user/README.md) has step-by-step examples. See the [command reference](../skill/reference/commands.md) and [spec keys](../skill/reference/spec.md) for details.

**Contents:** [I want to...](#i-want-to) · [Start a project](#start-a-project) · [Read a module](#read-a-module) · [Change a module](#change-a-module) · [Check and review](#check-and-review) · [Service Studio](#service-studio) · [Migrate to Reactive](#migrate-traditional-web-to-reactive) · [Running app](#look-at-the-running-app) · [Tests, data and mocks](#tests-test-data-and-mocks) · [Whole applications](#whole-applications) · [AI agents](#ai-agents) · [For people](#for-people) · [Packages and assets](#packages-and-assets) · [Setup](#setup-and-diagnostics) · [Safety](#safety) · [Not supported](#not-supported)

## I want to...

| Job | Command |
|---|---|
| Start working on an application | `oml create <project> --in <folder or .oap>` |
| See what a module holds | `oml inspect M.oml --own` |
| Know what an action or screen does | `oml describe M.oml <Element>` |
| Find which module owns an element | `oml find <Name> --in modules` |
| Add entities, actions, screens, REST APIs | `oml apply M.oml spec.json staged.oml` |
| Check a module before install | `oml check M.oml` |
| See what changed between two versions | `oml review before.oml after.oml` |
| Download every application of an environment | `oml studio start`, then `oml studio pull --all --out modules` |
| Who references a module across the environment | `oml studio consumers <Module>` |
| Get a module without opening Service Studio | `oml studio pull <Module>` |
| Fix a Service Studio error | `oml doc warning <id>` |
| Move a Traditional Web module to Reactive | `oml migrate plan old.oml --name NewModule` |
| See a screen the way users see it | `oml browser page <url>` |
| Find why a widget looks wrong | `oml browser look <url> <widget>` |
| Know what to test after a change | `oml test scenarios before.oml after.oml` |
| Publish after review | `oml publish <Module>` (asks first) |
| Run many oml calls in one step | `oml code run -f program.py` |
| Map who calls what across apps | `oml map build <project>` then `oml map impact <element>` |

## Start a project

| Command | What it does |
|---|---|
| `create` | A project folder: `modules/`, `staged/`, `specs/`, `browser/`, `mocks/`, `scenarios/`, the skill, settings, project memory, the OutSystems docs and a setup check. With `--in`, the modules are copied in and the application map is built. |
| `config` | Project settings in `.oml/oml-config.json`: which steps run without a yes, which commands may run, which screen widths and themes to check, the author name. `oml config show` lists every setting and where it comes from. Settings are per project: the file holds every setting with a comment. |
| `project refresh` | Brings a project up to date with this oml: `skill/`, `AGENTS.md`, the config file (rewritten with every value kept; changed defaults listed) and the agent files and hooks already installed. `--dry-run` lists what would change. |
| `hooks install` | Optional agent guards (see [AI agents](#ai-agents)). |

```powershell
oml config set ui.targets desktop    # no phone or tablet checks
oml config set testing.browser off    # no browser runs
oml config set author "Your Name"    # the name Service Studio shows on changes
```

Agents ask before install, publish, deletes and data risks unless the profile turns that off (`autoApprove.*`). Entity data is never deleted.

## Read a module

All reads return compact JSON, sized for agents.

| Command | What it does |
|---|---|
| `inspect` | What a module holds: entities, actions, screens, blocks, references, timers, roles, processes, REST, site properties. `--in <folder>` reads many modules in one process. `--history` and `--changed-since` show who changed what and when. |
| `describe` | What one element does, in a few lines. `--css` gives styles, `--sql` the SQL. |
| `find` | Which module owns an element (own, referenced, producer). `--text "<words>"` ranks a module's elements by name, description and contents. |
| `query` | Read-only ModelQL questions, such as `"Root { Entities { Name } }"`. `--live` asks the module open in Service Studio. |
| `flow`, `tree`, `export` | One action as a graph, the object tree of one element, an element as JSON for tools. |
| `inspect --stats`, `inspect --header`, `spec expr` | Counts of each element kind, the module header without loading the model, parse an expression. |
| `openapi` | Exposed REST APIs as OpenAPI 3.0.3, with placeholders to fill in. |

## Change a module

You describe the change in a JSON spec. `apply` writes a new staged file; the source never changes.

```powershell
oml spec check specs/change.json --module M.oml   # typos and bad names, in milliseconds
oml apply M.oml specs/change.json staged/M.oml
oml validate staged/M.oml --warnings
oml install staged/M.oml M.oml                     # only with zero errors; keeps a backup
```

What a spec can build:

| Area | Spec covers |
|---|---|
| Data | Entities, static entities, indexes, structures, CRUD wrapper actions, aggregates with joins and group by, SQL |
| Logic | Server, service and client actions, flows laid out the way Service Studio does it, timers, processes, roles, site properties |
| UI | Screens and blocks for Reactive, Mobile and Traditional Web; CSS for screens, blocks, emails and themes; `replaceWidgets` to change part of a screen |
| Integrations | Consume and expose REST APIs |
| Other | Translations, resources, long CSS or JavaScript from a file (`{ "file": "code/chart.js" }`); comments are removed, license notices stay |

More:

- `oml spec <key>` prints one spec key (15-60 lines). `oml spec --search "<words>"` finds the right key. `oml spec schema` gives VS Code autocomplete.
- 20 recipes in `skill/recipes/`: entity with CRUD, list and detail screens, search and paging, forms with validation, REST client, exposed API, email, BDD screen and more.
- `oml new` makes a new module, also from a template. `oml new --templates` lists the samples.
- `oml apply --batch` and `oml install --batch` handle many modules in one process.
- `oml translations export` writes Excel or ResX translation files.

## Check and review

| Command | What it does |
|---|---|
| `check` | 91 Code Quality-like rules, some off by default (`--all-rules` turns them on), in seconds: queries in loops, screen queries without a row limit, server calls from client loops, inline SQL fed by input, `GetUserId()` from the client, secret-looking site properties, long or duplicated flows and more. On a module, a folder, an `.oap` or an application. HTML and JSON reports. |
| `check --init-rules` | A team rules file (`"allRules": true` keeps the optional rules on): turn rules on or off, set severities to match your AI Mentor, list ignored elements with a reason. |
| `check --baseline` | Marks findings `new` or `existing`; with `--fail-on`, only new findings fail CI. |
| `check --by-rule` | The findings grouped by rule: `rules[f.rule]` holds the title, the fix and the detail once, so a long report costs fewer tokens. Also on `check --diff`. |
| `check --diff` | Findings fixed and introduced by a change. |
| `review` | Two versions of a module, matched by the model's keys, so a rename stays a rename. What changed in plain words, production-rule risks, new findings. JSON, Markdown for a pull request, HTML, or release notes for testers. |
| `review --prepare` | A packet for a blind logic review by a reviewer agent; `--import` checks its findings. |
| `architecture` | One zoomable HTML page of applications, modules, layers, dependencies and findings. `--publish-order` gives the order to publish in. |

`check` is a subset of AI Mentor from the module file alone, not a replacement. `review` does not find logic bugs; 0 findings does not mean the code is correct.

## Service Studio

| Command | What it does |
|---|---|
| `pull` | Saves the module open in Service Studio to a file. |
| `publish` | 1-Click Publish through Service Studio's MCP server; `--in` with `--order` publishes many in order. Asks first. |
| `references` | Refresh All through Service Studio. Asks first. |
| `studio` | Is Service Studio reachable, which modules are open, and is oml running inside it; focus or close a tab. |
| `studio start`, `studio setup` | Start Service Studio with oml inside it (for that one process; no user or machine setting changes), or add a "Service Studio (oml)" Start-menu shortcut that does it. |
| `studio permit` | The person lets their own agent start Service Studio and open files in it on one environment until a time (at most 24 hours; logged; revocable). Only a person at a terminal makes or revokes it; anyone reads it. |
| `studio apps`, `studio modules`, `studio versions`, `studio consumers`, `studio search`, `studio deps` | The whole environment through Service Studio's own sign-in: applications, modules, versions, who references a module or element (several in one call), public elements, application dependencies. Cached for 5 minutes; `--refresh` reads again. |
| `watch` | One run, no scheduler: downloads what changed since the last run, reviews each changed module, and lists new findings, broken references and the change feed. The report is in `.oml/watch`; no module changes. Needs `oml studio`; `--app`, `--since`. |
| `studio pull` | One module, or `--app A,B` / `--all` into `<folder>\<App>\<Module>.oml`, four at a time, with a manifest so the next run downloads only what changed. OutSystems' own applications are left out of `--all` unless you name them. |

## Migrate Traditional Web to Reactive

| Command | What it does |
|---|---|
| `migrate plan` | Plan and specs for the old and the new module; screens translated or listed for manual work. Changes no module. |
| `migrate status` | By name: done, still to do, only in new, duplicates. |
| `migrate check` | Is the new module a correct copy: validation, action signatures, screen inputs and roles, block inputs, TODO stubs left. |

## Look at the running app

After you publish to DEV, agents can see what users see. Before a publish there is no visual check, so the agent reports "pending visual check".

| Command | What it does |
|---|---|
| `browser page` | Opens a screen, takes a screenshot and reports actions, inputs, tables, messages, layout, OutSystems calls (and slow ones), errors and accessibility. |
| `browser look` | One element: which block it is in, its box, computed styles, the CSS rule that wins and what it beats, what hides or covers it. Also hover, focus and dark theme. |
| `browser sweep` | The page at each supported width: overflow and the elements that cause it. |
| `browser try` | Preview planned CSS, HTML or JavaScript in the running page; nothing is saved. |
| `browser run`, `record` | Run steps like a manual tester (open, click, fill, expect, hand off to a person); record a script from your own clicks and typing, also inside iframes. |
| Locators | A target is a widget Name, `text:`, `css:`, `role:button[name="Save"]`, `label:`, `placeholder:`, `testid:`, `xpath:`, or `frame:#pay >> ...` for an iframe of any origin (same origin, same site, another site). `has:(...)`, `and:(...)`, `or:(...)`, `nth:`, `first` filter and combine them. |
| Checks and evidence | `expect` with `not`, `enabled`, `checked`, `attribute`; `"soft": true` keeps going and fails once at the end; `expect screenshot` compares with a saved image (`--update-snapshots` replaces it; mask, clip, thresholds); `--trace` writes `trace.md` (what each step hit, console, failed requests); `--retries N`; `--junit <file>` for CI. |
| `act` steps, `browser do`, `recorder`, `cache` | `{ "act": "add a todo called milk" }` is a step the agent does once: in the session with `oml browser do <click\|fill\|select\|check\|uncheck\|press> <target>`, or in its own browser with the snippet `oml browser recorder` prints. oml records it in `.oml/browser-cache/` and replays it with no model; exit 3 means a step waits for the agent, `--strict-cache` (CI) never waits and exits 5 on a missing or stale recording. `browser cache list`, `show`, `clear`, `save` manage the recordings. |
| `browser diff` | What changed between two page snapshots. |
| `browser start`, `stop`, `raw` | Keep one browser open with its login; any DevTools call. |

## Tests, test data and mocks

| Command | What it does |
|---|---|
| `test scenarios` | What to test after a change: BDD per changed public action, scenarios and a browser script per screen. |
| `test bdd` | A spec for BDDFramework test screens of public server actions, in a separate test module. |
| `test data module` | The spec of a dev-only module that reaches your data through your own wrapper actions. |
| `test data create`, `update`, `check`, `cleanup` | Test data on DEV, BDD style; cleanup deletes exactly what the run created. |
| `mock` | Mock responses for every consumed API, for a mock server such as Castlemock. One persona keeps the same values across APIs. |

## Whole applications

`oml map build <project> --in <folder>` maps every module of a project once; rebuilds read only changed files. Then agents ask short questions without loading modules:

| Command | Answers |
|---|---|
| `map overview` | Applications, modules, sizes |
| `map uses <element>`, `map impact <element>` | Who uses it, what breaks if it changes |
| `map impact ... --html <file.html>` | The plain impact report for people, one offline page: the verdict, what to test, who is affected, what changed. Elements by name, or `--change` with a review or diff file. |
| `map data <Entity>` | Who writes and reads it, which processes it starts, which APIs fill it |
| `map api <Api.Method>` | Who calls it, where its outputs go, what runs after it |

## AI agents

### Install the skill

The `skill/` folder holds instructions, rules, recipes and references. Keep it at the project root (`oml create` does it).

| Harness | Install |
|---|---|
| Codex, Cursor, Windsurf, Zed, VS Code (Copilot), Copilot coding agent, Jules, Aider, Junie, Amp, opencode, Warp | Copy `skill/AGENTS.md` to `AGENTS.md` at the project root. |
| GitHub Copilot (also Visual Studio) | Copy `skill/AGENTS.md` to `.github/copilot-instructions.md`. |
| Gemini CLI | Copy `skill/AGENTS.md` to `AGENTS.md` and set `"contextFileName": "AGENTS.md"` in `.gemini/settings.json`. |
| Claude Code | Copy `skill/` to `%USERPROFILE%\.claude\skills\outsystems-oml\`, or put `@AGENTS.md` in the project's `CLAUDE.md`. |
| Other agents | Give them `skill/AGENTS.md` or `skill/SKILL.md` as instructions. |

The default load (`SKILL.md` and `rules.md`) is about 3k tokens. Per area, load a domain skill: `oml doc oml-data`, `oml-logic` or `oml-ui`.

### Fewer calls, fewer tokens

| Command | What it does |
|---|---|
| `code` | Code mode: one Python program runs many oml calls in parallel and returns only the answer. Reads and staged writes run at once; install, publish, references and pull calls pause until a person runs `oml code approve <id>`. Needs Python 3.9+. `.oml/codemode.json` adds other MCP servers, such as a task board. |
| `mcp` | An MCP server on stdio with three tools: `read`, `write` and `gated`. Service Studio's model loads once for all calls. |
| `batch` | Several commands in one process. |
| `--timings` | Milliseconds per phase on any command that loads a module. |

### Knowledge

| Command | What it does |
|---|---|
| `doc` | Short OutSystems rules by topic, written for small models (0.7k-2.3k tokens each): Reactive UI, OutSystems UI patterns, data, logic, security, REST, processes, architecture, warnings, migration, troubleshooting. |
| `doc --search` | The 3 most likely sections, spec keys, recipes, warnings or commands for any words. Local search, no network: words first, and a small bundled model only when the words find little (`search.semantic`). |
| `doc library fetch` | Downloads the OutSystems 11 docs (Markdown, about 15 MB); `doc --search --library` then answers platform questions. |
| `doc warning` | Cause and fix of a validation message. `apply` already adds the fix to each new error. |
| `skills add` | Your company's own rules (naming, layers, Confluence pages as Markdown). They override oml's best practices, never the production rules. `skills sync <git-url\|folder>` pulls them from shared repositories, several at once. |

### Memory and learning

| Command | What it does |
|---|---|
| `memory` | Project memory: decisions, answers, traps, one fact per record in `.oml/memory/memory.wal` (a `memory.log` of 2.2.2 is read in once), with a hash chain. Agents recall the best 3 records in their first read. Secrets are refused. `memory handoff` briefs the next agent; `memory pack` packs the best records into a token budget (lossy, and it says what it leaves out); `memory dream` tidies at the end of the day. |
| `learn` | Where agents fail and retry, from the local usage log. `learn propose` turns it into trap records and draft company skills; a person accepts each, and can undo it. |
| `learn usage` | Per command: count, failures, median time. The log stays on your machine; `oml config set usage.log off` turns it off. |

### Hooks

`oml hooks install` (optional) stops agents from reading the large references whole, from editing `.oml` files and from calling the test-data API around oml, and gives each new session the project settings. Works in Claude Code, GitHub Copilot, Cursor, Codex and Gemini CLI. Costs no tokens.

### Give a good task

Say four things: the module file, what to build or change, which elements of other modules to use (`Module.Element`), and what the agent may not do.

```text
Module: C:\Work\Orders.oml. Add an entity Invoice (Number Text 20 mandatory,
Amount Decimal, IssuedOn Date) with Invoice_CreateOrUpdate and Invoice_Delete
server actions, and a Reactive list screen InvoiceList using the module's layout.
Stage the result and validate it. Do not install or publish.
```

```text
In C:\Work\Orders.oml, change Order_Save: before saving, call
Customers_CS.Customer_Validate with the order's CustomerId. The producer is
C:\Work\Customers_CS.oml. Show me the changed flow before you install anything.
```

One task per message works best. Split big features: data model, then logic, then screens.

### Skill checks

Before each release, `tests/skill-scan.ps1` scans `skill/` with [NVIDIA SkillSpector](https://github.com/NVIDIA/skillspector) (static rules, offline). `tests/skill-evals/` holds trigger and task evals.

## For people

| Command | What it does |
|---|---|
| `menu` | Run `oml menu`: everyday tasks in groups, each showing the command it runs, so you learn as you go. Agents never see it. |
| `dashboard` | A local web page with the same tools: today at a glance (setup, commands run, programs waiting for approval), module explorer, check and review reports, code-mode programs, what agents ran and learned, developer tools. Listens on 127.0.0.1 with a random key; it never installs, publishes or approves; its Settings page saves project settings. |
| `dashboard --change` | An agent's change walkthrough on the dashboard: call stacks, flows, element links, the review, and comments to send back. Idea from [diffmap](https://github.com/tanishqkancharla/diffmap) (MIT). |
| `menu explorer` | Right-click entries in Windows Explorer: fonts to WOFF2, optimize images, convert to ICO, trace to SVG, OpenAPI and dashboard for `.oml` files, architecture report for folders. No admin rights. |

![The oml dashboard home page](dashboard.png)

## Packages and assets

| Command | What it does |
|---|---|
| `app list`, `extract`, `pack`, `check` | `.oap` and `.osp` packages; `check` finds missing producers. |
| `extension inspect`, `new` | `.xif` extensions. |
| `font woff2`, `font batch` | Fonts to WOFF2. |
| `image` | Convert, resize and shrink images; multi-size ICO; trace a logo to real SVG paths; optimize SVG with a pixel check. |

### Specialist agents, upskill and afk

| Command | What it does |
|---|---|
| `agents` | `agents status`, `install`, `remove`: the review agent (`oml-review`) as a file for each harness; the agent that works loads the skills `oml-data`, `oml-logic` and `oml-ui` with `oml doc` (`--agent claude\|copilot\|codex\|gemini\|qwen\|cursor\|all`). Files you edited stay. `--model cheap=<id>` sets the model of a tier. Off with `commands.agents`. |
| `upskill collect` | What you typed to your coding agents on this project (every harness on this machine) and oml's usage log: counts per costly pattern and redacted examples. `--write` saves the redacted prompts to `.upskill/`. Local, only when asked; off with `commands.upskill`. |
| `afk` | The end of a session. `afk plan` lists what it touched and what the project says, ranked, into `.afk/<date>/`; `afk idea` keeps one idea; `afk verify` runs review, `check --diff` and test scenarios for each built idea; `afk report` writes one HTML file. It changes no module and runs no install command. |

## Setup and diagnostics

| Command | What it does |
|---|---|
| `doctor` | Checks the setup and says what to fix. |
| `version`, `selftest` | The build and its check; the self-test runs by itself on a new Service Studio build. |
| `spec model-types`, `spec widget-types` | OutSystems API members on the installed build. |

Output is compact JSON on stdout. Exit codes: 0 ok, 1 model or validation failure, 2 usage or environment.

## Safety

What leaves your PC, command by command, and how to report a vulnerability: [SECURITY.md](../SECURITY.md).

Agents must assume everything in a module is already in production, with data and other modules using it. `apply` always refuses, with any flag or setting, and prints the manual step instead:

- deleting an existing entity or attribute, changing an attribute's data type, renaming an attribute;
- an entity deleted and created again, or copied from another module (a new, empty table).

`apply` stops with `needsApproval` and saves nothing until you say yes (the agent then applies again with `--user-approved`; in `oml mcp` and `oml code` that call is gated):

- deleting any other existing element: actions, screens, blocks, structures, static records, parameters, roles and the like;
- a shorter length, fewer decimals, a new mandatory setting or an auto number change on an existing attribute; a new identifier or multi-tenant setting;
- SQL that changes data (`DELETE`, `UPDATE`, `TRUNCATE`, `DROP`, `ALTER`, `MERGE`).

The project profile can save these without the question: `autoApprove.deletes` and `autoApprove.dataDeletion`. Everything else saves: renames, edits, restructures and public signature changes. The report lists what changed in existing elements (`changed`, `approved`) and, in `breaking`, each change that breaks the modules using a public element, with what they must do (refresh references, fix callers). A server action that becomes public gets a warning, and the agent asks you. All 11 rules: [skill/rules.md](../skill/rules.md).

OutSystems' own applications are read only: System Components, Service Center, Users, LifeTime, OutSystems UI, Charts, Templates, Sample Data and the rest. oml recognises them with Service Studio's own checks (read from the installed Service Studio, even with Studio closed) and a key list it ships, and refuses with exit 2 to apply or tidy in place, install over, publish, or refresh references on them. A staged copy is fine; a change you need goes into your own application or a new one. Independent Modules is yours.

| Step | Who |
|---|---|
| Read, write specs, apply, validate, check, review, browser | Agent |
| Install a staged file | Agent, after you confirm |
| Publish and Refresh All | Agent, after you confirm |
| Delete existing elements, change data at risk | Agent, after you confirm |
| Delete entities or attributes, retype or rename attributes | You, in Service Studio |
| Final design touches, logic review | You |

## Not supported

Debugging, SOAP, downloading OutSystems UI, Traditional Web screen templates, and ODC (use OutSystems' ODC MCP server for ODC).
