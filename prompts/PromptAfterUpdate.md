# PromptAfterUpdate

Open the project and run `oml project refresh --dry-run` to check for local edits or pending updates.
By default, the next normal project command updates unchanged bundled files. The dashboard lets you choose
automatic updates, notifications or manual refresh. Use `oml project refresh` to apply safe updates now.
Keep any reported customizations and review them with the project owner. Start a new agent session after updating.
From 2.2.2 to 2.4.0 or later, also run
`oml map build <project>` once where `oml doctor` names an older map. Then give your agent the prompt below
once. It learns what is new and saves it, so later sessions use it without reading the whole command reference. Each
version has its own section, newest first; the agent reads only the sections newer than the version it used before.
Copy everything below the line into your agent.

---

oml was updated. Do not change any module in this session.

1. Run `oml version`. Then find which oml versions this project already learned, in one `oml code` program:
   `import re; return sorted({re.match(r"^(?:Note: )?(oml \d+\.\d+\.\d+):", r["text"]).group(1) for r in helpers.oml.read("memory", "list", "--kind", "fact", "--top", "200").get("records", []) if re.match(r"^(Note: )?oml \d+\.\d+\.\d+:", r.get("text", ""))})`
   (each saved note starts with `oml <version>:`, or `Note: oml <version>:` in older records).
   Read only the sections below for newer versions, up to the installed one.
2. For each new command in those sections, run its `--help` once.
3. Save each "Note" line of those sections twice, in one `oml code` program (write it in `.oml/code/oml-update.py`):
   - in the project's oml memory: `helpers.oml.write("memory", "add", "<note>", "--kind", "fact", "--tags", "oml-update,<version>")`
     for each note, where `<note>` is the text after "Note: " (it starts with `oml <version>:`);
   - in your own memory too, if your tool keeps one.
4. Tell me in five lines or fewer what is new and when you will use it.

## 2.10.0

- Note: oml 2.10.0: use `memory recall --module <Name> --exact-module --explain` for a module-specific answer.
  Check `memory show <id>` before `memory revise`. Use `memory why <id>` for confirmed sources and `memory inspect <id>` for proposals.
- Note: oml 2.10.0: omit `--select` for the whole answer. Blank paths fail. When saving a selection with
  `--out`, use the summary's `next` commands to repeat the query for a smaller part.
- Note: oml 2.10.0: `oml context` can group omitted IDs as `#8..#6`. Read `leftOut` for individual IDs.
- Note: oml 2.10.0: Code Mode previews show only part of the structure. For a saved result, use
  `oml code get <id> --select result.<field>` or `--full`. If the result was omitted, rerun with a smaller return value.

## 2.9.1

- Note: oml 2.9.1: `oml map uses <Entity|Entity.Attribute|Structure>` lists every site inside the defining module
  (`usedIn`: assignments, entity actions, arguments, variables, sources); `tracked: false` means the answer is
  incomplete, never "unused". `oml find <Entity> <module.oml> --uses` gives the same for one file.
- Note: oml 2.9.1: publish, references and pull need a person to click Approve on Service Studio's 'oml-cli' dialog the
  first time; oml says so before it waits. Tell the user before running them.
- Note: oml 2.9.1: a secret site property's default is never printed (`[redacted]`); specs take `"secret": true` and
  `"module": {"userProvider": "Users"}`.
- Note: oml 2.9.1: `--select` takes `{key:path}` projections, e.g. `screens[*].{name,ids:actions[*].id}`.

## 2.9.0

- Note: oml 2.9.0: warm workers now run on the dotnet tool install and on a fresh install too (model commands take
  about 0.1 s after the first one or two); when commands stay slow, `oml warm` says why no worker runs and what to do.
- Note: oml 2.9.0: `oml doc read` refuses an almost empty sheet whose range is over 250,000 cells (it would print as a
  huge empty table); the error says how to shrink the range in Excel.
- Note: oml 2.9.0: `oml architecture --compare <earlier.json>` shows the modules and dependencies added and removed
  since an earlier `oml architecture --json`.

## 2.8.0

- Note: oml 2.8.0: `oml studio pull --app` and `--all` now pull extensions as `<App>/<Extension>.xif` from the application
  package (extension-only apps are no longer pulled empty); `oml extension inspect <file.xif>` works through `oml mcp`
  and `oml code` (`oml.read("extension", "inspect", ...)`).
- Note: oml 2.8.0: legacy/duplicate CLI aliases were removed: use canonical forms only (`doc library`/`warning`/`recipes`,
  `spec model-types`/`widget-types`/`expr`, `inspect --stats`/`--header`, `new --templates`, `doctor --selftest --show`,
  `learn usage`, `browser`, `test bdd`).
- Note: oml 2.8.0: GitHub Spec Kit integration lives in `speckit/` (`ground`, `plan-check`, `tasks`, `implement`,
  `verify`; `oml create --speckit <agent>` sets it up automatically, and `oml doc harnesses` has the manual install).

## 2.7.0

- Note: oml 2.7.0: `--select <path>` on any command that prints JSON returns just that part (`a.b`, `[n]`, `[*]`,
  `[?field=value]`, `{a,b}`, `keys`, `length`); use it instead of jq, on the command line, in `oml batch` and `oml mcp`.
- Note: oml 2.7.0: `--out <file>` saves the whole JSON answer to a file and prints a short summary; through `oml mcp`,
  an answer over `mcp.maxAnswerKb` (default 32) is saved to `.oml/out` on its own. Read the saved file with `--select`.
- Note: oml 2.7.0: `oml doc --search`, `memory recall` and `map brief` also search the folders in `docs.folders` (notes,
  an Obsidian vault); `oml doc open "[[Note#Heading]]"` opens one.
- Note: oml 2.7.0: `oml review` lists "possible row exclusion" first: a filter on the optional side of a "with or
  without" join (or a SQL LEFT JOIN) that drops the rows without a match.
- Note: oml 2.7.0: `oml find <name>` finds nested elements with their whole path; `oml inspect --only <part>` returns
  one part of `content` (themes, images, scripts, ...).
- Note: oml 2.7.0: turning a safety setting off with `oml config` (`code.requireTerminal`, `ask.*`, `hooks.*`, or on:
  `autoApprove.*`) needs a person at a terminal; hand the command to the user.
- Note: oml 2.7.0: `oml project refresh [--dry-run]` brings a project up to date with this oml (skill/, AGENTS.md, the
  config file with every value kept, installed agent files and hooks) and replaces `oml skill refresh`; it never
  changes a config value, it lists changed defaults with the `oml config set` command for each.

## 2.6.0

- Note: oml 2.6.0: search indexes are written in format v6; oml 2.5.0 and older rebuild their own copy when they meet
  one. Upgrade the whole team together so a shared `.oml/memory` is not rebuilt back and forth.
- Note: oml 2.6.0: `oml doc read` of a PDF gives real tables and drops running page headers and page numbers; office
  files read as before. Re-read a PDF you summarised with an older oml if its tables mattered.
- Note: oml 2.6.0: `memory recall` hides an older record only when a newer one really contradicts it; records that used
  to vanish under `overrides` now show. Treat them as current unless a newer record says otherwise.
- Note: oml 2.6.0: `oml code` programs work exactly as before (same helpers, answers and exit codes); its host runs on
  the newer code-mode engine.

## 2.5.0

- Note: oml 2.5.0: browser script targets can be locators: `role:button[name="Save"]`, `label:`, `placeholder:`,
  `testid:`, `shown:`, `xpath:`, `frame:#f >> ...`, `has:(..)`, `or:(..)`, nth; strict. Iframes of any origin work.
- Note: oml 2.5.0: browser steps `check`, `uncheck`, `upload`, `drag`; expect `not`, `soft`, `enabled`, `checked`,
  `attribute`, `screenshot`; `--retries`, `--trace`, `--junit`, `--update-snapshots`; `$unique:name`.
- Note: oml 2.5.0: an `{"act": "..."}` step stops `oml browser run` with exit 3: do it with `oml browser do <action>
  <target>` (or in your own browser with `oml browser recorder` + `oml browser cache save`), then run again: it replays
  with no agent. `--strict-cache` exits 5 on a miss.
- Note: oml 2.5.0: `inspect` no longer prints a script's JavaScript or a theme's style sheet over 8,192 characters: it
  gives size, SHA-256 and the command; `oml describe <module> <Name> --js` (or `--css`) returns the body byte for byte.
- Note: oml 2.5.0: `describe` and `find --text` answer from a read store when the module is unchanged (same output,
  much faster). `OML_STORE=live` reads live.
- Note: oml 2.5.0: in `oml batch`, a chained apply output that only the next apply reads is not written (only the last
  file of the chain is). `OML_NO_CHAIN=1` writes every file. A failed chain reports saved false for unwritten outputs.
- Note: oml 2.5.0: `oml check` default is 2.2.2's 36 rules; `--all-rules` adds the newer Code Quality-like rules.
- Note: oml 2.5.0: `oml context <Module> [--task "<words>"]` gives the module's facts and memory within a budget, with a
  LEFT OUT line. Ask for it before changing a module you do not know yet.

## 2.4.0

- Note: oml 2.4.0: `oml doc read` and `doc --search --in` use OmlDoc 3.3: also .pdf (text layer; scanned gives code
  needsOcr), .ppt, .html, .eml, .msg, .tsv, .txt. `--anydoc-compat` gives the 2.2.2 output. Cache is keyed by parser version.
- Note: oml 2.4.0: the doc output is richer: front matter, comments as notes, headers and footers, `[colspan=N]` markers,
  and a line for hidden or deleted content left out (`--hidden` includes hidden sheets, rows and slides).
- Note: oml 2.4.0: `oml afk plan`, `idea`, `verify`, `report` run the end-of-session improvements into .afk/<date>/; the
  afk skill uses them. Install commands are shown in the report, never run.
- Note: oml 2.4.0: `oml upskill collect` counts costly patterns in what you typed to coding agents on this project, with
  redacted examples. It reads agent history only when asked; `commands.upskill` off refuses it.
- Note: oml 2.4.0: the specialist agents are oml-data, oml-logic, oml-ui and oml-review. They are installed with
  `oml agents install --agent <harness>`. One agent does a task by default and loads `oml doc oml-data`, `oml-logic` or
  `oml-ui` when the work needs them.
- Note: oml 2.4.0: maps have schema 5. A map built by an older oml reads as stale (`oml doctor` says so) until
  `oml map build <project>` runs once. Upgrade the whole team together: 2.2.2 and 2.4.0 rebuild each other's maps in full.
- Note: oml 2.4.0: `oml map impact <A> <B>`, `--change <review.json>` or `--html <file>` gives the plain impact report
  for people (verdict, what to test, who is affected). One element alone still gives the JSON for agents.
- Note: oml 2.4.0: `oml watch` downloads what the team changed since the last run and reviews it; `oml studio uses`,
  `api`, `changes`, `layout`, `check` and `status` are new oml studio verbs.
- Note: oml 2.4.0: in `oml code`, `oml.read` refuses a command that writes a file (architecture without
  --publish-order, openapi, --out, --html, --md and the like; 2.2.2 ran architecture as a read). Call `oml.write` with the
  same args.
- Note: oml 2.4.0: `oml find <Name>` with no module searches the project's modules; an unknown option names the closest
  real one.
- Note: oml 2.4.0: oml never opens or starts Service Studio for an agent: publish or references of a .oml file and
  studio start refuse. Open the file in Service Studio, use the module name, or ask the person (own terminal or `oml mcp`'s
  gated tool). At most 3 new Service Studio starts in 10 minutes.
- Note: oml 2.4.0: `Kind[i]` paths under entity, role and process actions, static records, indexes, aggregates and block
  events follow a fixed order now: a path saved under 2.2.2 may name another element. Get it again with `oml tree`.
- Note: oml 2.4.0: `.oml/codemode.json` can only tighten approval while `code.requireTerminal` is on: its
  `approval.require_terminal false` is ignored, with a warning. Only the user turns that setting off.
- Note: oml 2.4.0: an unhandled crash ends oml with exit code 4 and one JSON line, and never starts Service Studio's
  crash handler. Scripts that branch on exit codes 1 and 2: 4 is a bug in oml, not findings.
- Note: oml 2.4.0: `oml check --by-rule` prints title, fix and category once per rule; without it findings are as before.
  Scripts that read `oml check` pass `--flat` from now on (3.0.0 makes by-rule the default); 2.2.2 refuses `--flat`:
  upgrade CI with the team first.
- Note: oml 2.4.0: a global config in `%APPDATA%\oml-cli\oml-config.json` applies to every project; the project's config
  overrides it per key. `oml config` shows each value's source. Only the user edits either file.
- Note: oml 2.4.0: `search.semantic` is `gated` by default: doc search ranks by words and uses the bundled model only
  for a weak result. Memory matching also works in Georgian, Greek and CJK text.
- Note: oml 2.4.0: `oml studio permit --until <time> --environment <host>` is the user's yes for you to start and open
  Service Studio on that environment until then. Without one, ask the person. Never create a permit yourself.

## 2.2.2

- Note: oml 2.2.2: oml never cuts what it returns: every list, description, expression and SQL statement comes back
  whole, in `oml code` too (a program's result and what it prints). Only a limit you ask for (`--top`, `--limit`,
  `--max-chars`) leaves something out, and it says what. Never assume a result was cut.
- Note: oml 2.2.2: `oml map brief` shows a whole project in one call (entry points, screens and their actions, who
  writes and reads each entity, names in several modules, `next` commands); `--module <Name>` narrows it. Start there
  before reading flows. `flow` on a screen names its flows, the OnReady/OnInitialize handler first.
- Note: oml 2.2.2: `oml doc warning <rule>` explains an `oml check` rule (query-in-loop) as well as a validation id.
- Note: oml 2.2.2: `oml tidy <module.oml> <staged.oml> [--flows A*,B]` redraws flows in the developers' style with no
  spec file. Use it when the user asks to clean or beautify flows. It replaces the drawing of the flows it names. Review,
  then install.
- Note: oml 2.2.2: edits keep the developer's drawing. New nodes take the place of the statement after them; only the
  rows below move. New flows and `oml tidy` are drawn whole, the same way every time. A Switch of 3 or more cases is a
  fan in a loop, a comb when each case ends in an End.
- Note: oml 2.2.2: `oml doc read <file>` turns a requirement document into Markdown (.docx, .doc, .xlsx, .xls, .xlsb,
  .odt, .ods, .rtf, .epub, .csv, .pptx). The text comes back whole; `--out
  <file.md>` also writes it to a file.
- Note: oml 2.2.2: `oml doc --search "<words>" --in <folder>` also searches the documents in the folder, not only .md
  files.
- Note: oml 2.2.2: `oml code` programs may end with `return value`; helpers take the command as separate arguments or as
  one list; a value inside a program may be up to 64 MB. `--arg n=40` is a number; use `--arg-text` to keep text.
- Note: oml 2.2.2: `oml.many()` takes commands without the tool, `[["map", "uses", "X"], ["inspect", "A.oml"]]`.
  `inspect A.oml` returns the sections at the top; `inspect --in <folder>` returns `{"modules": [{"file", ...}]}`.
  `oml code instructions` lists what each main read returns.
- Note: oml 2.2.2: `oml spec check` without `--module` now catches a wrong output name (`GetOrder` gives `Record`), an
  assignment to a call's output, and list or record literals (`[1, 2]`, `{...}`) that Service Studio refuses. Run it with
  `--module <source.oml>` to also see the warnings apply would report.
- Note: oml 2.2.2: an Excel To Record List node's records are the node's own name: For Each over `Parse`, then
  `Parse.Current.<Column>`. There is no `.Result`.
- Note: oml 2.2.2: a block instance's input is set with `setArgs` by its name, never `set` on `Argument[n]`. After a
  delete or insert in one spec, later widget paths may have moved: write them as the module is then.
- Note: oml 2.2.2: an `.oap` holds several modules; no module command reads it. Run
  `oml app extract modules/<App>.oap modules/<App>` once and work on the `.oml` files there (`oml create --in <App>.oap`
  already did it). A command given an `.oap` says the exact extract command.
- Note: oml 2.2.2: every oml command prints JSON, also in a console (`version`, `doctor`, `check` too), and never asks a
  question. Never add `--human` or `--ask`, and never run a bare `oml` or `oml menu`: those are for people.
- Note: oml 2.2.2: follow each command's `next`. When the project profile turns `autoApprove.install` (or publish,
  references) on, that is the user's yes in advance: run the step without asking and report it. `oml config` starts with
  a short summary of what runs without asking.
- Note: oml 2.2.2: `oml studio` reads the whole environment through Service Studio's own sign-in, once the user started
  Service Studio with `oml studio start`: `studio apps`, `studio modules --app <App>`, `studio versions <Module>`,
  `studio consumers A,B [--element X,Y]`, `studio search "<text>"`, `studio deps <App>`. `oml studio pull --all --out
  modules` downloads every application into `modules/<App>/`, and only what changed on the next run: ask the user first.
  When bare `oml studio` says it is not ready, ask the user to run `oml studio start`; never start or close Service
  Studio yourself.
- Note: oml 2.2.2: OutSystems' own applications (System Components, Service Center, Users, LifeTime, OutSystems UI,
  Charts, Templates, ...) are read only. apply and tidy in place, install, publish and references
  refuse their modules (exit 2). Read them freely; put a copy of what you need in the user's own application or a new
  one. Independent Modules is the user's.
- Note: oml 2.2.2: a command the project turned off (`commands.*`) is refused however it is called, `--no-profile` too.
  Tell the user the step to do in Service Studio or the environment. Never turn a `commands.*` setting on or edit `.oml/oml-config.json` yourself: only the
  user does that.
