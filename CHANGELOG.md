# Changelog

Keep a Changelog style: one section per release, newest first.

## 2.10.0

### Added

- `code run --check` reports configured limits and flags invalid literal arguments on direct OML tool calls.
- `code get --slice` reads a bounded part of a saved result by execution ID.
- Project memory can explain a match, search only the named module and rank questions by intent on request.
- `memory revise` checks the revision before correcting a note. Link supporting or conflicting notes, inspect
  their sources and preview consolidation without writing over the originals.
- `memory usage` separates confirmed use from inferred outcomes. Review temporary agent logs with
  `memory retention` before archiving them. Archived logs can be restored.

### Fixed

- The native code host refuses ambiguous tool aliases so policy checks and dispatch use the same tool.
- Filtered memory recall counts matching records without sorting and masking a second copy of the result set.
- MCP usage records now count the final response bytes and exit code and respect the target project's logging
  preference. Concurrent writes and rotation are serialized. Help requests no longer count as learning attempts,
  and overlapping commands no longer inflate session time.
- Dependency maps resolve timer targets, duplicate module exports and REST methods with the same name in different APIs.
- Code Mode respects waits and cancellation, keeps Unicode log characters intact and distinguishes a saved null
  from a result that was too large to store.
- Empty and whitespace-only `--select` paths now fail. Saved selections include working follow-up commands.
- A clean Windows package build finds the Service Studio startup hook. ZIPs include the linked user guides,
  and packaged builds map local source paths to a common prefix.

### Changed

- `oml context` keeps all guidance when it fits. The omission line groups consecutive record IDs while the
  JSON `leftOut` list keeps each ID. Memory packs account for headings and whole records within the budget.
- Code Mode previews show fewer nested keys. Use `oml code get <id> --full` for a saved result.
- Large maps reuse caller lookups within each query. Context reads share one map snapshot. JSON selection,
  scoped recall, memory packing and hybrid search use less temporary memory.

## 2.9.1

Fixes from a live end-to-end run on Service Studio 11.55.101, and oml answers as well as Service Studio's own MCP.

- **Every use of an entity, attribute or structure:** `oml map uses` and `map impact` list every site inside the
  defining module (`usedIn`: assignments, entity action calls, arguments, record variables, aggregate and SQL sources),
  as Service Studio's `getReferrers` does, but offline, with no approval and no open module (43 of 43 sites in a live
  comparison; about 0.3 s warm). `oml find <Entity> <module.oml> --uses` runs it on one file. Where the walk cannot run,
  the answer says `tracked: false` with the reason, never an empty list that reads as "unused".
- **Publish waits are explained:** publish, references and pull say at once that Service Studio shows an Approve dialog
  for oml-cli; a refusal says to click Approve and run again; `oml doctor` shows `publishApproval`.
- **Publish never loses a file:** the open copy is no longer written over a file that holds changes the server lacks,
  publish refuses when Service Studio's session save is the file itself, and "concurrent publication" says to pull the
  latest, apply again and publish.
- **Service Studio 11.55.101 (MCP contract 3):** `oml studio` reports `mcpContract` and warns above the tested contract;
  secret site property defaults are never printed or stored (`[redacted]` in inspect, review, query, search and the read
  store), specs take `"secret": true` and warn when a secret property has a default; the update canary also watches the
  MCP types the add-on reads.
- **Specs:** `"module": {"userProvider": "Users"}` sets the User Provider (clears the "Performance Warning"); unnamed
  flow nodes such as several Assigns no longer clash in `oml spec check`; entity settings apply to existing entities
  (the hint said "by hand").
- **Smaller fixes:** apply's next step shows the exact `oml install <staged> <target>`; the author question only shows
  in `--human` output; `--select` takes `{key:path}` projections (`screens[*].{name,ids:actions[*].id}`); `oml skill`
  says it is the old name of `oml project refresh`; the Debug build passes its analyzers again.
- **New optional check rule** `aggregate-unused-attributes` (`--all-rules`): a screen aggregate that selects attributes
  the screen never reads.
- **Skill:** which Service Studio MCP tool to call beside oml, and when oml is the better choice.

## 2.9.0

Faster on every install, smaller, and cleaner inside: warm workers on the dotnet tool, leaner built-in engines, a new
architecture page, and rewritten user and maintainer docs.

- **Warm workers on every install:** the dotnet tool install now starts warm workers (as `dotnet oml.dll`; a model
  command takes about 0.07 s instead of 2 s), and a fresh install no longer waits for a cold command first: the worker
  runs the Service Studio self-test itself and serves only once it passes. `oml warm` says why no worker runs and the
  one thing to do; `oml doctor --selftest` clears a failed self-test.
- **Architecture page:** layers as columns, applications as lanes, right-angle links with counts, a fixed view that
  fits at start; `oml architecture --compare <earlier.json>` shows the modules and dependencies added and removed.
- **Document reading:** a newer parser with the same output on every file oml reads; an almost empty sheet over
  250,000 cells is refused with how to fix it in Excel.
- **Built-in engines (parser, search, memory, code mode):** newer versions with only what oml uses. The install is
  about 1.2 MB smaller; search results, memory answers and speed are unchanged; existing indexes and memory stores open
  as they are.
- **Secret masking:** placeholder values such as `test`, `none`, `local`, `changeme` or `ollama` are no longer masked
  as secrets; a real secret is still masked.
- **Fixes:** `oml code` no longer hangs when its pump ends; the Core gate fails closed when Service Studio is not
  connected; one rule table decides what `oml mcp`, prompts and the dashboard may run.
- **Docs:** `docs/user` (how to use oml, in task order) and `docs/tech` (how oml is built and where to change what),
  every command and claim checked against the code.

## 2.8.0

Extensions pulled alongside modules, one canonical CLI command per job, GitHub Spec Kit (SDD) integration, security and code-quality hardening, and plain-English user and maintainer documentation.

- **`oml studio pull --app/--all`:** extensions are pulled as `<App>/<Extension>.xif` from the application package (`downloadApplication`, probed by `AppDownload`); extension-only applications (such as Service Center) are no longer pulled empty.
- **`oml extension inspect` in `oml mcp` and `oml code`:** `extension inspect <file.xif>` now runs through `oml mcp`'s `read` tool and `helpers.oml.read("extension", "inspect", ...)`; `extension new` routes to `write`.
- **One canonical command per job:** removed 29 legacy/duplicate CLI aliases (`doc library`/`warning`/`recipes`, `spec model-types`/`widget-types`/`expr`, `inspect --stats`/`--header`, `new --templates`, `doctor --selftest --show`, `learn usage`, `menu explorer`, `dashboard --change`, `map mock`, `test bdd`, `browser`).
- **GitHub Spec Kit (SDD) integration:** added `oml create --speckit <agent>` (and `oml create --ask` auto-detect when `specify` is on `PATH`), updated `speckit/` (`ground`, `plan-check`, `tasks`, `implement`, `verify`) to follow `oml config` (`autoApprove.*`), and clarified chained staged-file applies.
- **Dashboard & security hardening:** `ProcessStartInfo.ArgumentList` in `StudioUi` and `Setup`, `AfkCommand` `.html` guard, `codemode/oml_code.py` path resolution, zero-`innerHTML` DOM rendering in `markdown.js` and `docs/site.js`, regex input validation in `regex-worker.js`, retired `code.daemon` hidden in Settings, path syntax placeholder for `docs.folders`, and `.github/CODEOWNERS`.
- **Architecture & documentation:** organized `src/` into feature folders (`Cli/`, `Docs/`, `Mcp/`, `Migrate/`, `Skills/`, `Specs/`, `Studio/`), completed Pass 2 cleanup across `src/`, `studio/src/`, and `src/OmlCodeMode/`, added `scripts/ci-check.ps1`, Confluence-ready user guides (`docs/*.md`), and engineering docs (`tech-docs/*.md`).

## 2.7.0

oml for teams and their agents: oml ships as a plugin for GitHub Copilot and Claude Code (`oml plugin export`), a
team's skills come from one shared place (`oml team-rules sync`), and a fresh install checks itself (`oml doctor
--install`). Agents get `--select` and `--out` for JSON answers, so a big answer no longer fills their context, and
`docs.folders` makes a team's notes searchable. Also the fixes from the team's feedback. **After updating:** a code
program paused by an older oml cannot be approved; run it again.

- **oml runs on .NET 10 when it is installed** (RollForward Major; before: the newest runtime, .NET 11 where present,
  where oml's precompiled code is mostly unused). Same build, interleaved medians: `spec --search` 123 to 86 ms,
  `version` 103 to 94 ms. A PC with only .NET 11 or later still runs oml.
- **More of `oml code` in C#:** `search`, `describe`, `prompt`, `instructions`, `config`, `doctor`, `init`, `prune` and
  `snippet` run in oml's C# host with the same output as the Python host (compared case by case; anything it cannot
  match exactly still goes to Python). `oml code config --engine` prints the project's code-mode config in the C#
  engine's format, with a warning for each old key. `demo`, `bench`, `agent`, `serve` and `daemon` stay on Python.
- **`oml code` programs run in the code-mode engine** (OmlCodeMode f52b9a1 and its runner, `codemode/engine/`) instead
  of the old 0.5.0 runner: same helpers, answers, records and exit codes, and no slower (release builds, medians of 11:
  a trivial program 156 to 155 ms, one oml call 219 to 213 ms, 20 calls 260 to 255 ms, an approval resume 312 to 311 ms).
  Programs can still write files and start processes, in their own scratch folder per command, with the same short
  list of environment variables as before (PATH, SYSTEMROOT, TEMP, ...); a background process a program starts ends
  with the run. The code daemon is
  retired (the engine's warm sandbox answers faster); a run paused by an older oml cannot be approved (run it again).
  `OML_CODE_HOST=python` keeps the old path for one release; `--check` and configs that pass environment variables
  through still use it.
- **Knowledge folders:** `oml config set docs.folders <folder>...` (an Obsidian vault, a notes folder). `oml doc
  --search` then searches oml's docs and these folders without `--in` (each hit names its source), `oml memory recall`
  and `oml map brief` add the top 2 folder hits as `notes`, and `oml doc open "[[Note#Heading]]"` follows wikilinks and
  headings. Folders are read only. Without the setting nothing changes (doc --search 133 ms before and after); with a
  164-note folder a search takes about 190 ms. A missing folder is a warning with the fix, not an error.
- **`oml review` warns of lost rows:** a filter added or changed on the optional side of a "with or without" join turns
  it into an inner join and drops the rows without a match. Review lists this first as "possible row exclusion (static
  analysis)", with the aggregate, the source and the filter. Guarded filters (`or`, `NullIdentifier()`, `IsNull`...) and
  filters on the required side stay quiet.
- **`oml find <name>` finds nested elements** (a block's data action, a screen's client action) with their whole path;
  wildcards still search the top level. `oml memory dream` and `doctor` no longer call those, module names or
  references "elements that no longer exist".
- **`oml memory doctor` forgets fixed failures:** the usage log records the oml version, and doctor skips a failure
  of an older oml when the same command passed later on a newer one; each suggestion shows the oml versions.
- **Reads prefer the element over a folder of the same name** (`oml describe CalculateExposure` with a folder and an
  action of that name gives the action; `Folder:CalculateExposure` gives the folder). Writes still need the exact path.
- **`oml inspect --only themes`** (and images, scripts, resources, locales, translations, folders: the keys of
  `content`) returns just that part; an unknown name lists the valid ones.
- **`oml config` refuses options it does not take** (exit 2, nothing written): `config set ... --dry-run` used to write
  the setting.
- **`oml batch` runs the read-only `map` commands** (brief, overview, uses, impact, data, api, list); `map build` and
  `impact --html` are refused there.
- **`json` in `oml code` programs without `import json`**, on both hosts.
- **oml as a plugin for GitHub Copilot and Claude Code:** `oml plugin export --out <dir>` writes one folder with both
  layouts (manifest, the `oml mcp` server, oml's skill, the team rules, and four read-only helper agents for documents,
  search, memory and code mode, written from the usage text so their flags never drift; `--agents <dir>` adds your own,
  `--marketplace <dir>` a local marketplace). `tools/pack-test.ps1` builds a test zip (oml, the plugin, `install.ps1`,
  install steps) and a `dotnet tool` package, to try oml on another PC without the repo. Checked against both tools'
  documentation, not yet in a running Copilot or Claude Code.
- **`oml team-rules sync <git-url|folder>`** pulls a team's skills from one shared repository or folder (git already on
  the PC, shallow), remembers the source (`teamRules.source`) so a plain `oml team-rules sync` repeats it, never deletes
  (a skill that left the source is listed as stale), and refuses files with secrets, like `add`.
- **`oml doctor --install`** checks a fresh install in about 150 ms and gives one fix for each problem: the .NET
  runtime, which `oml` is on PATH, Service Studio 11, the studio add-on, Python for code mode, whether `oml mcp`
  answers, and whether Copilot and Claude Code have oml's MCP server in their MCP config (read only).
- **An agent cannot loosen safety with `oml config`:** turning off `code.requireTerminal`, `ask.*` or `hooks.*`,
  turning on `autoApprove.*` or `context.*`, and the presets that do that (`solo`, `devfast`) need a person at a terminal
  (the same test as `oml studio permit`); the agent gets exit 2 and the command to hand over. Turning a guard on and
  everyday settings (author, ui, docs.folders) stay open to agents.
- **Notes index kept between calls:** with `docs.folders` set, a repeated search takes about 175 ms instead of 237 ms
  (164 notes) and 182 ms instead of 471 ms (2,000 notes); a changed note is picked up on the next call. Notes are found
  by meaning too, under the same `search.semantic` switch as oml's docs.
- **`oml find 'Get*'` matches nested elements too** (a bare `*` is still the top-level list); on a 6 MB module that
  costs about 200 ms (1,024 to 1,231 ms) and finds 11 more matches.
- **`oml review`'s row-exclusion check follows join chains** (a source joined from an optional one) **and reads SQL
  nodes** (`LEFT JOIN {X}` with a null-rejecting `WHERE {X}.[Attr]`, aliases and subqueries ignored).
- **`--select <path>` on every command that prints JSON**, in place of jq: `a.b`, `[n]`, `[*]`, `[?field=value]`,
  `{a,b}`, `keys`, `length` (`oml inspect App.oml --select 'entities[*].name'`). It works the same on the command line,
  in `oml batch` steps, through `oml mcp` and in `oml code`, with no shell quoting of a jq filter. A wrong path is exit 2
  with the keys that exist there; error answers stay whole. Without it the output is byte for byte as before and as
  fast; with it about 3-4 ms more. On a small module `inspect --select 'entities[*].name'` is 34 bytes instead of 4,035.
- **`--out <file>` saves the whole JSON answer** (or the `--select` part) to a file and prints a short summary: where
  it went, its size, its shape and the next commands to read it. It works on the command line, in `oml batch` steps and
  through `oml mcp` (its `write` tool); commands with their own `--out` keep it. Through `oml mcp`, an answer over
  `mcp.maxAnswerKb` (default 32; 0 never saves) is saved whole to `.oml/out` with the same summary instead of filling the
  agent's context; files there older than 7 days are deleted when a new one is saved. `oml code` keeps answers whole.
- **Unknown options are refused everywhere** (exit 2): `oml version`, `new` (it used to create a file named
  `--bogus`), `validate`, `openapi`, `selftest` and others ignored them; `oml log` names itself in its usage error.

## 2.6.0

oml's four engines are updated: search (OmlSearch 96d0c91), memory (OmlMemory 92945a5), the document parser (OmlDoc
3.10.0) and code mode (OmlCodeMode 224bd7d). Answers stay the same where nothing should change: doc, spec, module and
library searches byte-identical on 136 queries, `oml doc read` byte-identical on 197 non-PDF documents. PDFs read
better, `find --text` over 18 modules is 9% faster (1,846 to 1,680 ms) and `oml doc --search` no longer rebuilds the
frontend skills index on every call. **Upgrade the team together:** search indexes are now written in format v6, which
2.5.0 and older cannot open; they rebuild their own copy silently, so a mixed team only pays rebuilds.

### Changed

- **Search engine (OmlSearch 75582ff to 96d0c91).** Faster query cursors, the same results (the engine's golden test:
  303,462 lines, 0 differences; oml's: 136 of 136 identical). New indexes are format v6 (bitpacked postings and position
  tables). Every oml file that holds one is a rebuildable cache: the docs index (`%LOCALAPPDATA%\oml-cli`), the library
  index and a project's `.oml\memory\search`. 2.5.0 meeting a v6 file rebuilds it in its own format (tested on all three).
- **PDF reading (OmlDoc 3.3.0 to 3.10.0).** Tables found from rules, whitespace and header rows, cleaner grids, running
  page headers and page numbers dropped. Of 632 sample PDFs, 251 read differently (better tables and headings; charts
  and figures can still come out as noisy tables). Word, Excel and other office files: output unchanged on 197 of 197
  documents, larger sheets allowed. `--anydoc-compat` output is unchanged. Cached reads refresh by themselves (the cache
  key carries the parser version).
- **Memory (OmlMemory 6af6af4 to 92945a5).** A store whose search index cannot be read is rebuilt from its log by the
  engine. The contradiction check is stricter: `memory recall` no longer hides unrelated records under a newer one as
  `overrides` (on copies of six stores, 100 of 154 questions answer exactly as before; the other 54 show records that
  were folded away by mistake). The engine's learned reranker is **not shipped**: its weights are trained partly on
  LoCoMo (CC BY-NC 4.0, non-commercial); it would only run on chat-shaped stores, which oml never writes.
- **Code mode (OmlCodeMode f7eb3bb to 224bd7d).** oml's host takes the engine's newer policy, approval, log and sandbox
  code; `oml code` programs, answers and exit codes are unchanged (checked on four programs, the approval pause included).
- **`oml doc --search`** keeps the frontend skills index next to the docs index instead of rebuilding it on every call
  (137 to 100 ms on the same engine).
- **Safer process launches:** the dashboard and `icacls` get their arguments one by one, `icacls` by full path, and only a
  `.oml` file is ever opened in Service Studio by its file association. From a security scan of oml: no finding was
  exploitable.

### Speed

ReadyToRun builds, interleaved runs on the same PC, medians of 9: before = 2.5.0 plus the two fixes above, after =
2.6.0. Cold start 97 / 96 ms; `find --text` over 18 modules 1,846 / 1,680 ms; `doc read` of a 200-page docx 158 / 157 ms,
a 50,000-row xlsx 326 / 316 ms, a 100-page PDF 158 / 169 ms; `oml code run` with 20 calls 278 / 256 ms. One cost: a new
process that searches (`doc --search`, `spec --search`, `memory recall`) takes 17 to 22 ms longer (102 to 119-124 ms,
184 to 203 ms), because the larger engines have more code to compile when oml runs on .NET 11; on .NET 10 the difference
is 4 to 6 ms. Searches inside one process (`oml mcp`, `oml code`) are as fast as before.

## 2.5.0

oml tests the running app like a tester and reads faster. `oml browser` now carries the e2e test runner's locators,
checks and evidence, iframes of any origin included, and an agent step is done once in the agent's own browser and then
replays with no model. Reads come from a per-module store when the module has not changed: `describe` 639 to 63 ms,
`find --text --in` over 18 modules 6.1 to 1.3 s, 20 describes in a code-mode program 1,598 to 52 ms, byte for byte the
live answer. Memory recall on a large usage log 891 to 174 ms, chained applies in `oml batch` 40 to 62% faster, and a
module with library scripts no longer fills an agent's context (`inspect --own` of a 5.5 MB module 6.6 MB to 131 KB).
`oml check` keeps 2.2.2's 36 rules on by default and gains 54 more Code Quality-like rules, off until you turn them on
(`--all-rules`). SECURITY.md says what leaves your PC, command by command.

### Added

- **Browser tests like a tester (`oml browser run`).** Locators `role:button[name="Save"]`, `label:`, `placeholder:`,
  `testid:`, `shown:`, `xpath:`, `css:`, has-text, visible, nth/first/last, `frame:#f >> ...`, `has:(..)`, `or:(..)`,
  strict by default, read with e2e's own in-page reader. Before each action oml waits for the element, re-reads it and
  checks that nothing covers it. New steps `check`, `uncheck`, `upload` (input or file chooser, no dialog), `drag`;
  `expect` gains `not`, `soft`, `enabled`, `checked`, `attribute` and `screenshot` (baselines next to the script,
  `--update-snapshots`, pixel compare ported from pixelmatch, ISC). `--retries N` marks flaky steps, `--trace` writes
  `trace.md` (kept on failure by default), `--junit` writes JUnit XML. `$unique:name` is new on every run.
- **Agent steps that replay with no model.** `{"act": "<instruction>"}` stops the run (exit 3) for the agent, who does
  it with `oml browser do <action> <target>` or in its own harness browser with the `oml browser recorder` snippet and
  `oml browser cache save`. oml records how it found the target and replays it next time (testid, role and name,
  label, placeholder; end anchors checked). `--strict-cache` fails on a miss (exit 5). Secrets are stored as `$env:`
  references. `oml browser cache list|show|clear`.
- **Iframes of any origin.** Locators, every step and check, agent steps, `oml browser page` (a `frames` list) and
  `oml browser record` reach iframes of another origin and of another site (out of process), nested included.
  `look` and `try` refuse an element of another origin with the reason.
- **A read store.** `describe` and `find --text` answer from a per-module store when the module file is unchanged
  (size, time and SHA-256 checked first), else read live and refresh it. At most 512 files and 256 MB, oldest out first;
  nothing runs while idle. `OML_STORE=live` turns it off.
- **`oml context <Module> [--task] [--budget]`:** the module's computed facts and memory records within a token budget,
  with a LEFT OUT line naming what did not fit. Automatic injection (`context.session`, `context.firstTouch`,
  `context.onError`) is built and OFF by default.
- **`oml check --all-rules`** (or `"allRules": true` in the rules file) turns on 52 of the 54 newer rules (`anonymous-screen` and
  `visible-disabled-button` are noisy on real modules: turn them on by name in the rules file): Service Studio
  warnings oml reads offline (entity action in a loop, empty exception handler, JavaScript and LDAP injection, unused
  variables, parameters, structures and resources, ...), Code Quality patterns (system entities on anonymous or
  registered screens, constant conditions, .Count as an empty test or on SQL, long server timeouts, chained aggregates,
  inline and screen CSS, large images, ViewState, Mobile sync and splash screen, ...), oml's own best practices, and
  architecture rules across modules and applications (Orchestration modules, end-user or Core applications providing
  services, cycles between applications, Core sublayers, Foundation screens, Mobile modules mixing local and server
  data). A module is Orchestration when the layers file says so or its name ends in `_Orch`. `--init-rules` lists every
  rule with its default.
- **`describe --js`** returns a script's JavaScript byte for byte; `oml --version` and `-v`; SECURITY.md.

### Changed

- **`inspect` leaves a script's JavaScript or a theme's style sheet over 8,192 characters to `describe`:** it keeps the
  size, SHA-256 and the exact command (`describe <module> <Name> --js` or `--css`). Nothing is cut; it moved.
- **`oml batch` holds a chained output in memory** when only the next apply reads it: only the last file of the chain
  is written. A chain that fails says which outputs were not written (saved false, exit 1). `OML_NO_CHAIN=1` writes
  every file as before.
- **Memory ranking counts per project:** a recall in one project no longer raises a record in another (older log lines
  still count everywhere). Recall and list read a small cache next to the usage log (`<log>.memuse`).
- AI Mentor is called Code Quality in the docs. The commands reference no longer lists "missing index on a foreign key"
  as a pattern, and JavaScript or HTML injection is covered by `escape-content-off`.

## 2.4.0

oml reads more and finds more. Its parser, search, memory and code-mode engines are now the owner's own libraries,
built into oml: `oml doc read` reads PDF as well as Office files, library search is faster (warm 581 to 103 ms), memory
matches words in Georgian, Greek and Chinese as well as English, and `oml code` runs on a C# host. Settings can now live
in one global file that every project uses, and the dashboard starts from what you do each day. In a Haiku 5.5 benchmark
where an agent learns a whole project, 2.4.0 answered 92.2% of the questions right, against 87.2% for 2.2.2 (median of
3 blind runs; every 2.4.0 run scored above every 2.2.2 run). `oml studio` got a permit, live-tested checks and a safer
launch, and oml now gives a plain impact report, a specialist agent set, `oml afk` and `oml upskill`. Upgrade the whole
team together: maps have schema 5 and older maps read as stale until `oml map build` runs once.

### Added

- **Documents: OmlDoc 3.3 (the owner's parser) reads 19 extension families,** among them PDF text, .ppt, HTML, email,
  .tsv and plain text. PDF columns are read in order, tables come out as tables, headings as `#`, repeated page
  furniture is dropped, right-to-left text is in logical order, and a scanned PDF answers `needsOcr`. Hidden text is
  left out with a one-line notice (`--hidden` includes it), pptx equations come as LaTeX, and xlsx hyperlinks, pictures
  and text boxes are kept. Nothing is dropped silently. `--anydoc-compat` gives the 2.2.2 output; `--formulas` and
  `--no-front-matter` are new. `--assets` saves images in a single pass. The doc cache is keyed by the parser build as
  well as its version. Measured: a 2.9 MB xlsx 2,237 to 356 ms, an 18 MB csv 2,780 to 486 ms, a folder search 24.3 to
  14.1 s, and it finds more.
- **Semantic search with a bundled model.** `potion-base-8M` (Model2Vec, MIT, 8 MB) ships next to `oml.exe` and runs
  offline; oml never downloads it. `search.semantic` is `off`, `gated` or `on` (`true` and `false` in old files still
  mean on and off). Gated is the default: words rank first, and only a weak result is searched again by words and
  meaning. It costs 1 ms more on a strong query and 21 ms on a weak one (warm); the index for meaning is built once, in
  93 ms. On the blind4 set it raises top-3 from .768 to .804 and MRR from .691 to .707; the other sets are within
  0.01 and unanswerable queries are flagged weak as often as before. `oml doc --search-bench --mode gated` measures it.
  `find --text` stays words only.
- **A global config.** `%APPDATA%\oml-cli\oml-config.json` applies to every project; a project's own config overrides
  it key by key. `oml config` shows where each value comes from; `--global` on `set`, `init`, `preset` and `show` works
  on the global file. The dashboard shows the source and saves to this project or to all projects.
- **`oml studio permit --until <time> --environment <host>`:** you allow your agent to start Service Studio and open
  files on one environment until a set time (at most 24 hours; logged; revocable). Without a permit the launch guard is
  unchanged. Checked live: an agent published a module version on its own under a permit.
- **`oml studio` verbs, checked live on Service Studio 11.55.99:** `status`, `uses`, `api` (consumes and consumedBy;
  no unexplained differences against an ask-everything baseline over 33 applications), `changes`, `layout` (data
  actions and exception handler flows included, or it names what it skips), `check`, and `watch`, which downloads what
  the team changed since the last run and reviews it (modules oml cannot load are skipped with a note). Opening a file
  in a running Service Studio opens a tab in the same window, and a batch publish opens its modules as tabs in one
  window and one process.
- **`oml map impact <A> <B>`, `--change <review.json>` or `--html <file>`: a plain impact report for people,** in
  English: the verdict, what to test, who is affected. One element alone still gives JSON for agents. The dashboard has
  a guided Impact page for it.
- **Specialist agents.** `oml agents install --agent <harness>` installs oml-data, oml-logic, oml-ui and oml-review
  (`skill/architect.md` is the conductor guide). One agent does a task by default; split only for two or more disjoint
  lanes of four or more elements each. Two Haiku runs verified the texts.
- **`oml afk` and `oml upskill`.** `oml afk plan`, `idea`, `verify` and `report` run end-of-session improvements into
  `.afk/<date>/`; install commands are shown, never run. `oml upskill collect` counts costly patterns in what you typed
  to coding agents on this project, with redacted examples, and reads agent history only when asked.
- **`prompts/`:** `FirstPrompt.md`, `PromptAfterUpdate.md` and a new Continue prompt, ready to copy, also from the
  dashboard.
- **`oml code` on OmlCodeMode:** the owner's C# code-mode host runs `run`, `get`, `approve`, `reject`, `cancel` and
  `wait` inside oml, and `show`, `executions` and `verify` too. Programs, helpers, approval, records and JSON stay as
  before and results are never cut. Its policy engine matches the Python one on all 667 cases of a test table.
- **`oml map` schema 5:** expression, JavaScript and outside-flow uses are counted, so `unusedPublic` no longer lists
  actions that are used.
- **Small-model help:** an unknown option names the closest real one, `oml find <Name>` without a module searches the
  project's modules and says `No match` when nothing fits, `--help` works on any subcommand, `oml inspect --only` reads
  one section, and `move` in a spec takes `index` for a widget; `set` takes `{"find","replace"}` that must match exactly
  once.
- **`oml check --by-rule`** prints title, fix and category once per rule. Findings are flat by default.
- **`tests/affected.ps1`** picks the regress units a change needs from `tests/affected-map.json` (a docs change: 6
  units, about 30 s); a file the map does not know runs the full suite.

### Changed

- **Search runs on OmlSearch** (the owner's engine): a memory-mapped segment cache, Block-Max WAND, proximity and
  SymSpell spelling help. Ranking is equal or better on every set (blind4 top-3 .768 to .790). Library search warm 581
  to 103 ms, cold 1,729 to 1,210 ms. `find --text` is as before, and oml's SymSpell build went from 2.7 to 0.7 s with
  the same bytes. `docs.library` off refuses library search.
- **Memory runs on OmlMemory** (the owner's engine): a WAL store with its own seal, and a one-time import of the old
  `memory.log`. Matching, weak flags, near-duplicates, traps and contradictions use the search engine's script-aware
  analysis (Georgian, Greek, Chinese, Japanese, Korean; English as before), including negations in those languages.
  Per command, recall inside a module is within 4 ms of the old store at 1,000 to 10,000 records and 55 ms faster at
  50,000; `add` is 33 to 79 ms faster; blind recall is .956.
- **The dashboard is redone.** A Home that starts from tasks, folder and file pickers in place of typed paths, Check
  with its own module picker, guided Impact, Memories you can edit, one Agent activity table (Summary, Activity, Last
  session), three ready prompts, and calmer Settings: search, groups, foldable model settings, and Save to this project
  or all projects. A real black theme and one accent; nothing polls while idle. Developer tools are back in the sidebar.
- **Code mode and MCP are faster.** `oml mcp` runs reads in parallel and a read never writes a file. `oml.read`
  refuses a command that writes a file (architecture without `--publish-order`, openapi, `--out`, `--html`, `--md`); use
  `oml.write` with the same arguments. Three warm sandboxes; the daemon stays off by default (`code.daemon`).
- **Speed:** `inspect --only`, one walk for the check rules, a fast path in `pull`, `migrate` in parallel, and `find
  --text` on 15 modules (11.6 MB) from more than 500 CPU seconds to 11 s.
- **Stable order.** `check`, `architecture`, `tree`, `map` and `find` give the same order on every run. `Kind[i]` paths
  under entity, role and process actions, static records, indexes, aggregates and block events follow a fixed order, so
  a path saved under 2.2.2 may name another element: get it again with `oml tree`.
- **Safer launch and gates.** Service Studio is started by a person, one at a time, at most 3 new starts in 10 minutes
  (only new processes count); one started by oml outlives the terminal that started it. When a terminal's job forbids
  breakaway, Service Studio starts plainly and the answer says closing the terminal may close it. Gates fail closed and
  the approval is pinned. `.oml/codemode.json` can only tighten approval while `code.requireTerminal` is on.
- **A crash ends with exit code 4** and one JSON line on every path, and never starts Service Studio's crash handler.
  Exit 4 is a bug in oml, not findings.
- **`oml studio` reads fresh after a publish.** A publish through oml makes `studio` read fresh for `cacheSeconds`; a
  publish that succeeds carries no version-0 warning; `cacheAgeSeconds` is the age of the data returned; an empty Service
  Studio answers `tabs: []`.
- **`doctor --selftest` runs on fixed defaults,** not the project's settings (it failed when deletes were allowed).
- **Benchmark, Haiku 5.5 learning a project (median of 3, blind):** accuracy 87.2% to 92.2%, wrong claims 9 to 5, the
  false "unused public" list in 0 of 3 runs instead of 3 of 3, tool calls 23 to 15 and failed calls 1 to 0. Tokens
  (1,373k to 1,082k) and time (113 s to 110 s) are inside the run-to-run spread and are not claimed as a gain. Real agent
  specs that save: 13 to 24 of 63. Across 2,621 command pairs against 2.2.2, 2,413 are byte-identical and each other
  difference is a change listed here.
- **Maps are schema 5.** An older map reads as stale (`oml doctor` says so) until `oml map build <project>` runs once;
  2.2.2 and 2.4.0 rebuild each other's maps in full.

### Fixed

- **A Studio publish no longer warns of version 0 when it succeeded;** after a "concurrent publication" only version 0
  is added.
- **Tests no longer touch the real Service Studio launch record or lock,** which had blocked a real start.
- **Embedding a text with noncharacters or lone surrogates no longer crashes** the search index build.
- **`studio tabs`, `close` and `focus`** answer true things when a module is not open or Service Studio has no window.
- **`oml studio search` returns every row;** `watch` no longer says there is nothing to fix when analysis failed, and
  keeps review warnings; `uses` names its map and keeps real uses in a multi-map run.
- **`check --keys`** takes the keys it prints, a stray brace line in JavaScript is read right, and the `--human` view
  wraps under the value.
- **The spec schema** lists `index` for `move` of a widget (the only golden change).
- **Search, memory and parser fixes from the owner's libraries:** PDF lists with nesting, strike-through, links without
  trailing punctuation, superscript note references, and thread-safe code-page registration.

### Development

- Regress clears the `OML_` variables that carry a setting and stops when a project profile sits above the units'
  folders, so a developer's own settings cannot change a unit. A redirect-refusal test and the `code.daemon` off test no
  longer fail under load.
- Vendored libraries are recorded in `src/OmlDoc`, `src/OmlSearch`, `src/OmlMemory` and `src/OmlCodeMode` (`VENDORED.md`
  in each).

## 2.2.2

oml now also works inside Service Studio: `oml studio` downloads every application and module of an environment into
one folder per application with one command, and reads versions, consumers and public elements across the environment,
through Service Studio's own sign-in (no password, no API permission). OutSystems' own applications are read only: oml
refuses to change them, with the same checks Service Studio uses. Every command answers in JSON for agents (`--human`
for people), `oml map brief` gives an agent the whole project in one call, and flows are drawn the way developers draw
them. Plus the bug fixes found during the 3.0.0 work: flow edits that failed or changed the wrong thing, Traditional Web
specs that built something else, a spec check that passed what apply refuses, a stale module read, and output that
changed from one run to the next. Also: requirement documents read as Markdown, flows redrawn with one command, a prompt
that tells an agent what is new after an update, settings that are easier to set (work-style presets, a dashboard
Settings page for any project), and commands a project turns off that stay off however an agent calls them.

### Added

- **`oml doc read <file>` reads a document as Markdown:** Word (.docx, .docm, .doc), Excel (.xlsx, .xlsm, .xls, .xlsb),
  .odt, .ods, .odp, .rtf, .epub, .csv and .pptx, through omldoc (the owner's C# port of Firecrawl's MIT `anydoc`,
  vendored in `src/OmlDoc`). Compact JSON with the whole Markdown (`--full` is still accepted);
  `--out <file.md>` writes it, `--assets <folder>` saves images and embedded files. PDF and legacy .ppt fail cleanly with
  code `unsupported`; an encrypted or broken file says so with its code.
- **`oml doc --search "<words>" --in <folder>` also searches the documents in the folder**, not only .md files: each is
  converted once and kept in a cache by its content (`%LOCALAPPDATA%\oml-cli\doc-cache`); a file that cannot be read is
  a note, never a failed search.
- **`oml tidy <module.oml> [<staged.oml>] [--flows <pattern>,...]` redraws flows with no spec file:** every flow, or the
  ones the patterns name, as `tidyFlows` does, through the same apply (report, staged output, `oml install` after
  review). The report says how many flows were laid out (`tidied`), also for an apply of a `tidyFlows` spec. Agents run
  it through `oml mcp` (write tool) and `oml batch`.
- **`PromptAfterUpdate.md`:** after an update, the prompt that makes an agent learn what is new in each version and save
  it to the project's oml memory; `FirstPrompt.md` now also has the agent read the project's requirement documents.
  `AGENTS.md` names `oml tidy`, `oml doc read` and document search, for agents that skip the command reference.
- **`oml map brief`: the whole project in one answer**, from the map, without Service Studio, in milliseconds: the
  applications, modules and layers; the entry points (exposed REST methods and the flow that implements each, timers,
  processes, screens and blocks with their actions, public actions other modules call); for each entity the flows that
  write and read it; `notice`: entities never read, never written (static ones left out), read nor written, names
  defined in several modules, public actions nobody calls; the consumed APIs with their callers; and `next`, the
  commands to run next with real module paths (`oml flow modules/App/M.oml <path>`). `--module <Name>` narrows it;
  every list is whole. A small model needed 7 programs, 4 `--help` calls and a
  shape probe to build this picture, and 15 calls failed on the way; FirstPrompt now starts from it.
- **`oml studio`: oml inside Service Studio.** `oml studio start` starts Service Studio with oml's part loaded (for that
  one Service Studio process: no user or machine setting changes); `oml studio setup` adds a Start-menu shortcut
  "Service Studio (oml)" that does the same (`--remove` takes it away). It uses Service Studio's own signed-in session: no
  password and no API permission. Bare `oml studio` reports Service Studio's
  MCP server and oml's part (`omlStudio`: version, environment, user). Then `apps`, `modules [--app]`, `versions
  <Module>`, `consumers <Module>[,<Module>...] [--element <Name>[,<Name>...] [--kind]]` (references across the
  environment; `oml map uses` says where a flow calls it), `search "<text>" [--producer]`, `deps <App>`, and `pull
  <Module> [--version N] --out <file>` or `pull --app A,B | --all --out <folder>`: every module into
  `<folder>/<App>/<Module>.oml`, four at a time, with one manifest (`oml-studio.json`), so a second run downloads only
  what changed (a whole environment of 140 modules, 287 MB: 96 s, then 28 s with nothing to download); a module moved to
  another application is moved, and `oml-applications.json` gives `map build`, `architecture` and `check` each module's
  application. Reads are cached for 5 minutes (`--refresh` reads again; `cacheAgeSeconds` says how old). Its source is
  in `studio/` and ships in the zip (`bin/studio`); it carries oml's version, and an older one running in Service Studio
  is named with `oml studio start` to restart it. It started from caiosm1005/o11-mcp (MIT).
- **OutSystems applications are read only.** oml never changes a module of a platform, system or OutSystems-owned
  application (System Components, Service Center, Users, LifeTime, OutSystems UI, Charts, Maps, Templates, Sample Data,
  ...): apply and tidy in place, `apply --batch` in place, `install` onto one, `publish` (and the publish batch) and
  `references` refuse it with exit 2, before Service Studio is asked anything, and say to put a copy in your own
  application or a new one. A
  staged output of such a module is fine. A module is recognised by Service Studio's own predicates on its key (the ones
  Studio uses to hide and grey them, read from the installed Service Studio with no server call, even with Studio
  closed), by the key list that ships inside oml (24 applications, 153 modules; it adds OutSystems Maps, which Studio's
  predicates leave out), or by the applications file `oml studio pull` writes. `oml studio pull --all` skips these
  applications and lists them under `skipped`; `--app <Name>` or `pull <Module>` downloads one you name (marked
  `protected`). Independent Modules, where modules of no application live, is yours: never protected.
- **`oml map api` answers for an API the application exposes** (`map api mcp.Rpc`): the exposing module, verb, url,
  the flow that implements it and what it calls, and which consumed method reaches the same url. It said "No consumed
  REST method".
- **Work-style presets:** `oml config presets` lists them and says which one the project matches; `oml config preset
  <name> [--dry-run]` sets it. `careful` (the defaults: a staged copy, ask before every gated step), `solo` (change the
  module itself, install without asking), `devfast` (solo, plus publish and reference refresh without asking: a personal
  DEV) and `readonly` (install, publish and references turned off). They set only `autoApprove.*` and
  `commands.install`, `publish` and `references`; a locked setting stays. The menu's settings screen lists
  them first.
- **The dashboard's Settings page works on any project:** pick the folder the dashboard started in, a recent project
  (kept by `oml create` and the dashboard in `%LOCALAPPDATA%\oml-cli\projects.json`, the newest 20; a folder that is
  gone drops out) or another folder (checked, with `oml config init` when it has no profile). Every change is written to
  that project's `.oml/oml-config.json` and shown back. The page starts with the plain summary and has the presets, with
  a preview of what a preset changes before it is applied.
- **Clear buttons for the dashboard's logs:** the agent activity page clears the usage log and the logs of finished
  `oml code` programs, after a confirmation that names the files. Only oml's own logs, by a fixed list; never the
  project memory, staged-output records or caches.

### Changed

- **oml never cuts what it returns.** Every command gives its whole output by default: `oml code` (a program's result
  and what it prints; `code.maxResultChars` is now 0, the whole result), `inspect` (descriptions, the tree), `describe`
  (expressions, SQL, JavaScript), `query`, `review` (and the packet `--prepare` writes for a reviewer agent), `map brief`,
  `studio` lists and pull, `doc read`, `migrate`, memory, the browser checks, error messages that name
  several things, and the `--human` view (a table that does not fit becomes key/value blocks). A Haiku agent learning a
  project lost data twice to cuts and never knew: a 34 KB result cut at 24,000 characters came back as a cut string.
  Only a limit you ask for (`--top`, `--limit`, `--max-chars`, `--depth`, a number in `code.maxResultChars`) leaves
  something out, and it says what. A project made earlier stops cutting too: its profile kept the old default 24000
  (`oml create` writes every setting), which is now read as 0, and `oml config` says so under `problems`. The code
  mode guide names the fields of site properties and roles (`default`, not `value`).
- **`oml doc --search --in` reads up to 10,000 files and 64 MB of text** (was 2,000 and 20 MB), the same as
  `--library`: about 0.08 s per MB, so a search at the limit takes about 5 seconds. It is how far the search looks;
  what it returns is never cut.
- **`oml code` runs code-mode 0.5.0** (it was 0.3.1). A program may end with `return value` at the top level, also
  early inside an `if`; the oml helpers take the command as separate arguments or as one list
  (`helpers.oml.read(["inspect", "A.oml"])`). A value inside a program may be up to 64 MB (was 1 MB: a large module's
  `inspect` did not fit), and a failed program that holds a big value keeps its error message. What reaches the agent
  is no longer cut (see "oml never cuts what it returns"), and an agent still cannot approve its own gated
  call. All three are settings of the project profile (`oml config set code.maxValueBytes`, `code.maxResultChars`,
  `code.requireTerminal`; turning the last off warns that agents can then approve their own gated calls), and
  `.oml/codemode.json` (`limits.max_value_bytes`, `limits.max_result_chars`, `approval.require_terminal`) still wins. `--arg name=value` gives a typed value when the
  value is JSON (`n=40` is a number); `--arg-text` keeps any value as text, `--arg-json` asks for JSON. Detached runs
  (`--detach`) now get the same oml handling as foreground runs. `oml.many()` also takes a command without its tool,
  `["map", "uses", "X"]` or `("map", ["uses", "X"])`, and runs it with the tool oml names for it; the code-mode guide
  lists what `inspect`, `describe`, `flow`, `tree`, `find` and `check` return, so a program reads the right keys
  without probing (a small model wrote shape probes and failed twice on them). A failed oml command raises
  `ToolError` whose text is `OmlFailed: ` and oml's own message (it put `oml exited 2: ` in front); the exit code is
  `e.exit`. Programs often keep only the first ~100 characters of `str(e)` (a small model cut them at 110 to 140), and
  oml's messages put the answer first; `oml code --help` says to keep them whole.
- **Flows are laid out in the developers' own style**, measured on about 100 hand-drawn flows: the main path runs
  straight down; at an If, the branch that ends or rejoins soon goes right on the If's own row; a loop's body sits right
  of its For Each; an exception handler sits right of the main flow; positions are on Service Studio's snap grid, with
  the flow's own row and column steps when it has them. Start stays where Studio puts it (y 800, half a grid step) and
  every other node sits on whole grid steps, as developers' nodes do (717 of 780 measured), so a node dragged later does
  not jump half a step. Against those 100 flows, laid out with `tidyFlows`, the mean distance of a node from the human
  drawing fell from a median of 10.3 grid steps (p90 25.0) to 0.76 (p90 4.3), and no connector runs through a node.
- **An edit keeps the developer's drawing.** `apply` lays out a flow whole only when it is new or `tidyFlows` names it.
  Nodes an edit adds take the place of the statement after them, and only the rows below move down; a removed node leaves
  its gap; nothing above moves. Before, every flow an apply changed was laid out again from scratch.
  `{ "tidyFlows": ["*"] }` lays out every flow of a module in the new style (all 497 flows of a large real module in about 7 s, saved with no new errors).
- **Tidy and new flows follow six reading rules the owner chose by eye** (from drawings of the same flows by people, by
  oml and by the two forks of the OutSystems MCP): a short exit path inside a loop runs along its If's row; a loop body
  that opens with a two-way If or Switch whose branches both return puts them above and below the loop's row; a
  two-node body that several paths join is drawn as a small ring; where two branches meet again, a plain chain stays on
  the trunk and the longer branch goes to the side; an End reached from three side-by-side columns sits under the
  middle one; a shared End far from a path gets an End of its own for that path (the report counts them as
  `endsAdded`). Edits still keep the developer's drawing. The aim is readable, not perfect: a developer fine-tunes the
  rest by hand.
- **New nodes read as developers label them.** An Assign a spec adds without a name gets a label: `Set Total`,
  `Set Total, Count`, `Set Total and 3 more` (30 characters at most); other unnamed nodes get Studio's own default. A
  spec's name always wins and tidy never renames. Two unnamed nodes of one kind in a flow (two Assigns, two Ifs, two
  calls of one action) were refused with "node name 'assign' already exists"; they build now, addressed by `Kind[index]`.
- **A new comment sits left of the node it annotates**, on that node's row (both forks of the OutSystems MCP do the
  same); it went right of the flow on the Start row. Existing comments never move.
- **Several checks that share one Raise or End run straight down**, with the shared exit right of the middle check;
  they marched right along one row (a staircase).
- **The comb leaves room for the case conditions:** the case columns move right until no condition label overlaps a node
  or another label.
- **Big switches are drawn as a figure.** A Switch of 3 or more cases whose branches are straight runs: inside a For
  Each, with every case returning to the loop, the cases open as a fan between the Switch and the For Each, so no line
  from the Switch crosses a line back to the loop (a 5-case import loop: 0 crossings, against 6 before); without a loop,
  with every case ending in its own End, it is a comb: the Switch on the middle row at the left, one straight row per
  case. Smaller switches keep the usual drawing.
- **The same flow is always drawn the same way.** The layout took the nodes in the order the model lists them, which
  changes from one load to the next, so laying out the same flow twice could give two drawings.
- **Next steps follow the project profile.** With `autoApprove.install` on, apply's `next` said "ask before oml
  install" anyway, and agents asked; it now says to install without asking and names the command, and a run that staged
  when the profile allows changing the module itself gets a `profile` line with the shorter command. Publish,
  references steps say the same per `autoApprove.*`. Rule 10 says the profile's `autoApprove.*` is the
  user's yes given in advance; AGENTS.md says to follow `next`. With no profile, every text is as before. Measured with
  a small model (Haiku, low effort, three runs each, the same task, install approved): before, two of three stopped to
  ask; after, all three went to install as the profile says (one was stopped by the harness's own permission check).
- **What agents learn from the reference, checked on Service Studio 11.55.98:** a Date compared with `<` against a
  Date Time is an error, `FormatPercent` takes 3 arguments and `FormatDecimal` 4, `Check<Role>Role()` is unknown in a
  client expression, chart data needs a `List of DataPoint`, and OSUI Tabs, Submenu, chart add-ons and stacking
  records, Dropdown labels and values, and the theme styling every screen. Five claims of OutSystems' official skill
  did not hold on this build (characters lost after the Theme Editor block, `mapTo` for charts, the anonymous-access
  warning on Login, the Upload default image, Pagination's `NewStartIndex`) and are not taught.
- **A command the project turned off is refused however it is called.** `--no-profile` no longer runs it (it still skips
  the `checks.*` and `ui.*` limits), and the same gate now refuses it through `oml mcp`, `oml code` (the gated call is
  denied at once instead of waiting for an approval), `oml batch` steps, warm workers, the dashboard and the menu. The
  refusal is `{error, setting, next}`: the setting and the file, and to do the step in Service Studio or the
  environment's own pages, or ask the user. A profile that cannot be read refuses these commands until it is fixed.
  Only the user turns one on again: `oml config set` or `preset` from an agent (output not a terminal, an agent session
  variable, `oml mcp` or `oml code`) is refused; at a terminal oml asks to type `on`; in the dashboard it works only when
  a person started the dashboard. `oml hooks` refuses an agent's edit, write or shell write of `.oml/oml-config.json`.
  Next steps no longer tell the user to add `--no-profile`.
- **What agents save to memory:** only what a command showed or the user said, and only when they can name the next
  task that will use it. The memory reference and the end-of-session reminder say so.
- **`oml config` starts with a plain summary:** three or four lines on how the next change is made: how apply writes,
  and whether install, publish, references and deletes are asked, run without asking or the user's step.
- **Service Studio client:** a reference row is never taken for an open module; a publish that Service Studio blocks
  says not to retry and to ask the user to allow it; a live read retries once when the open module's file is not there
  yet.

### Fixed

- **An `End` in inserted nodes gets an End node of its own.** `insertNodes` and `replaceNode` joined an explicit `End`
  to the flow's End, which may also end a loop or the path around it ("Ambiguous paths to End"). An End that nothing
  reaches after an insert is removed (the model refuses one).
- **A `download` node ends its path**, as a raise or a navigate does, in flows and in `oml migrate`.
- **`replaceNode` of an Ajax Refresh** sets its widget in place; an unknown widget is refused with the named widgets it
  can refresh, and an edit whose value was refused is never reported `already as in the spec`.
- **A node without a name of its own can be linked by its path** (`ForEach[1]`) in `next`, `true`, `false`, `cycle`
  and `after`, and an edit that names its label is told the path to write. Three specs of the held-out tests that were
  refused with "no node named 'ForEach[0]'" now save. `replaceNode` of such a node changes it in place. In a flow the
  spec builds, `ForEach[1]` counts that flow's nodes of the kind in the order the spec lists them: the model's own order
  changes from one load to the next, so two unnamed loops could swap and a cycle reach the wrong For Each.
- **A later edit by a path an earlier edit moved is refused** with the widget's new path. After a delete or an insert in
  the same spec, a path such as `Screen/Container[2]` named another widget and the edit changed that one.
- **`set` on a block instance's `Argument[n]`** is refused with the `setArgs` edit to use: the index is the model's
  order, which describe does not show, so a guess saved on another input.
- **A setting on an element that does not carry it is refused, naming the one that does:** a local's or input's
  `length`, a local's `mandatory` (the widget bound to it), a variable's `label`, a widget's `default` (its variable's).
- **An argument for an input the callee lacks** names the callee and its inputs (it said only "no parameter").
- **`""` takes a handler or an attribute out:** a widget event (with its arguments), a block instance event, an
  aggregate's `onAfterFetch`, an HTML attribute. It was refused as a missing screen action.
- **A TextArea keeps the name the spec gives it**; binding its variable renamed it `TextArea_<variable>`.
- **Traditional Web:** `inputType`, `style`, `method` and `source` reach the widget's own properties (Input Type, Style
  Classes as plain text without the expression quotes, the On Click event's method, Source Record List or Source
  Record); `imageType` and `inlineStyle` work too; a `Dropdown` builds a Combo Box; a block instance's `events` are built,
  with its On Notify as `"Notify"`; new widgets get no Margin Left gutter, and a new Button is the screen's default only
  with `isDefault`; `refreshData` of a Preparation aggregate builds, and `oml export` reads it (such flows were listed
  as not complete).
- **`set` of `width` keeps the widget's Margin Left** (the model put it back to Adaptive). A flag given as text
  (`"False"`) and `""` for a number or an element that may be unset are taken.
- **`oml spec check` without `--module` flags what apply refuses:** an output name the called action does not have
  (`GetSupplier` gives `Record`), an assignment to a call's output, and a list or record literal (`[1, 2]`, `{...}`),
  which Service Studio refuses on apply. A green check says that names from the module need `--module`.
- **`oml spec check --module` shows the new warnings apply would report** (`warnings`, with apply's hint); the check
  stays ok.
- **`oml batch` and `oml mcp` never read a stale module:** a file replaced by other bytes of the same length, with its
  old write time put back, was answered from the module loaded before. A cache hit is now checked by the file's SHA-256.
- **The same module always prints the same output:** `describe` gave a block instance's events, and `inspect` a static
  entity's records and their values, in another order on each load. They are sorted now (events by name, records by
  identifier, values in attribute order).
- **An application package (`.oap`, `.osp`) where a module is expected says what to do.** `inspect`, `describe` and the
  other module commands said only "not a valid .oml module" and pointed to `app list`; they now name the exact
  `oml app extract <App>.oap <App>` command and how to use the modules. `inspect --header` printed a made-up empty
  header ("older ZIP module") for a package; `inspect --in` on a folder that holds only packages printed `{}`, and with
  modules beside packages it now names the packages too. `inspect --header` takes `--in <folder>` and refuses an option
  it does not know (it read `--in` as a file name). Seen with a small model that tried five commands before it found
  `app extract`.
- **Every command prints JSON by default, in a console too; `--human` gives the terminal view.** `version`, `doctor`,
  `check`, `architecture`, `team-rules`, `inspect --header` and the other commands people type printed tables whenever
  stdout was a console, and an agent whose shell is a real console (Copilot in VS Code, Cursor, Qwen Code) got those
  tables, with long values cut ("C:\Program …"). No list of environment variables can tell every agent from a person, so
  oml no longer guesses: a person adds `--human` (`oml doctor --human`) or sets `OML_OUTPUT=human`; `--json` still
  forces JSON, and the menu shows its commands in the human view. Qwen Code (`QWEN_CODE`) and Gemini CLI (`GEMINI_CLI`)
  are also known agent sessions now, for the questions oml asks only a person (such as turning a command back on).
- **Questions and the menu only when a person asks for them.** A bare `oml` opened the interactive menu, and
  `oml create`, `config set`, `hooks install`, `team-rules add` and `studio open` without their argument asked
  questions, whenever the console looked like a person's; an agent in a real console would wait on them for ever. A bare
  `oml` now prints the overview (`oml menu` opens the menu), and those commands ask only with the global `--ask`
  (`oml create --ask`); without it they print their usage. `oml create --in X` without a name took `--in` as the name;
  it now says the name comes first.
- **An unknown command gets a short answer** (`error`, the `closest` command names, `next`) instead of the whole usage
  (17 KB, about 4,400 tokens). Several oml commands in one line, as cmd.exe passes `oml version; oml doctor` (it does
  not split on `;`), get the line to run instead: `oml version & oml doctor`.
- **`oml flow` on a screen or block names the flows it holds**, the handler of its OnInitialize, OnReady or other
  lifecycle event first (`MainFlow/Assistant/LoadConfig (OnReady)`), then its data actions, then the rest. It said
  "has no flow" and an agent guessed names eight times. **A path under the wrong UI flow says where the element is**
  (`'Login' is at Common/Login`), first in the message: agents often keep only the start of an error.
- **`oml doc warning <rule>` explains oml's own check rules** (`query-in-loop`): what it catches, the fix and the AI
  Mentor name; FirstPrompt told agents to look up check findings there, and it answered "no validation message".
- **`oml code --help` shows what the main reads return**, from the same file as the code-mode guide
  (`codemode/oml_reads.txt`): agents that run `oml code` from a shell read the help, not the guide. A bare
  `oml create` (and `config set` without a setting) names `--ask`.
- **A path that finds nothing names what is there**, closest first: `no element 'Send' under 'Assistant' (Screen) ...;
  under it: AgentSend, ...`. `oml map api <Api>` (an API, not a method) lists its methods.
- **`oml memory doctor` suggests traps only from this project's modules.** The usage log is per machine, so failures of
  other projects on the same PC were suggested too.
- **One warning for modules read twice:** `check` and `architecture` on a package beside its extracted modules said
  "Skipped duplicate module" once per module with a temporary path; it is one line naming the modules.
- **`oml create --in <App>.oap` puts the package's modules next to it** (`modules/<App>/*.oml`), so an agent finds
  modules to read at once; PROJECT.md and AGENTS.md say what an `.oap` is.
- **The map no longer reports "stale" for ever after a rebuild that reuses unchanged files.** A file whose bytes did not
  change was reused with its old size and write time, so a project made again under the same name (or files copied or
  extracted again) said "N input file(s) changed ... Run: oml map build" after every build; a small model rebuilt the
  map three times. The stored stamps are refreshed now.
- **No false "N module(s) differ between inputs".** A package and its extracted modules gave the same facts in another
  order (the model's load order), and the map compared the order. Facts are now written in a fixed order (flows by
  path, the rest by name) and compared without regard to order, so maps built before do not warn either.
- **`oml flow` on a screen or block answers instead of failing:** exit 0 with `flows` (each with the lifecycle event
  that runs it, the handler first) and `next`. An element that holds no flow says what it is (`'OrderDto' is a
  Structure, not a flow`). The Dif page says the same for a flow fence that names a screen.
- **`oml stats --own` (and `inspect --own --stats`)** counts the module's own elements, leaving out referenced ones; it
  was refused with only the usage line.
- **`oml find <Name>` with no exact match offers close names** (`close`: up to 10 names that start with or contain it,
  with `next`, the exact find to run): `find Dispatch` points to `MCP_API.DispatchRpc`.
- **The map counts a module that is in two inputs once.** `map overview` failed ("An item with the same key has already
  been added") when a module was both in an `.oap` and in an `.oml` (pulled, or extracted next to the package). The
  newest input's facts are used, the package's application name is kept, and `repeated` names the copies that differ.
- **Two changes of one module in the same second each keep their own backup.** A second apply in place (or install)
  within the same second, as in an `oml batch` of applies in place, failed with "Backup already exists"; it now gets
  `<module>.oml.<time>-1.bak`.
- **After an apply in place, the next steps of a batch do not load the module again.** In `oml batch`, `oml mcp` and the
  warm workers, the module apply wrote is handed to the next command, as a staged output already was (about 0.7 s per
  step on a 5.5 MB module), and a second apply in place builds on it.
- **The usage log says why an apply waits for the user's yes** (a delete, a change that can lose data) instead of
  "(no message)", so `oml log summary` and the learning loop can group these stops.
- **The apply report groups identical validation messages:** one sample with `count` and `alsoAt`.
- **A failed apply no longer lists `existing`:** nothing was saved, so an attribute it would have added looked like a
  change that did nothing.
- **An existing staged output is replaced** when oml wrote it from the same module, nobody changed it since, and nothing
  was staged from it (`changed` says so); any other existing file is refused as before, now with a free path to use.
- **A green apply without an author** no longer says to apply again: the next apply writes the author.
- **`oml code`:** an oml command that exits with a problem gives the program its whole JSON report as data, instead of
  an error cut at 1,000 characters.
- **`oml export` of an action** writes its `description`.
- **Messages** name an Image element `Image` (they said `mage`).
- **Reference:** `oml spec locals` (also `inputs`, `outputs`) opens a new "Variables" section instead of the whole data
  model; the entity actions' outputs (`GetOrder.Record`, `CreateOrder.Id`) are in the spec reference; `oml doc warning`
  has fix text for `InvalidVariable_UnknownObjInVar`, `ExpressionInvalidOptionalParameter` and
  `ArgumentRequiredExpression`; SQL `outputs` fill a structure by position (validation does not catch a wrong order).

### Development

- `tests/regress.ps1 -Only <unit>[,<unit>...]` runs the named units and the units they wait for; `-Warm` runs them
  through warm workers (the full suite in about 5 minutes instead of 14, one unit in seconds). Neither, nor `-Smoke`,
  records a run for `release.ps1`; the release gate is the default cold run. See CONTRIBUTING.md.
- Three checks no longer fail by chance: the flow-layout self-test seeded a drawing in the model's random node order,
  the menu test's filter `Who` also matched "whole" in another setting, and the Studio check's mock could lose its port
  to another process between choosing it and starting (it now tries fresh ports, up to 5 times).
- Every test that starts a mock server (nine of them) picks and checks its ports through one helper in `tests/lib.ps1`
  that retries on new ports; a unit that runs past `-UnitMinutes` (default 30) is stopped and fails instead of holding the
  run; `oml doc --search-bench --set` explains that it takes `Option=number` instead of crashing.
- `run-check` skips its two timing comparisons under warm workers (`-Warm`), where they prove nothing.
- `FirstPrompt.md` joins commands for any shell (`&` in cmd.exe), reads modules in subfolders (`--recursive`) and says
  what an `.oap` is. Measured on Qwen Code with FirstPrompt on a project made from one `.oap`: 8 min, 42 tool calls;
  7 of them went to the `;` line, the package and two code-mode shape mistakes, all fixed above.
- The OUI kit (`oui/`) is no longer in the repository: it is the owner's own design kit, not part of oml (it was never
  in the release zip). It stays local, gitignored, for the OUI benchmark (`tests/bench/oui-reference.py` says where to
  put it when it is missing).

## 2.2.1

Bug fixes only: edits that changed the wrong element, did nothing, changed more than the spec said or were refused, and
three reads that gave a wrong answer.

### Fixed

- **An edit no longer changes the wrong screen.** A path whose name is in more than one screen or block at different
  depths (`Caption` in `Dashboard` and in `Home/Box`, by the bare name or under the flow, `MainFlow/Caption`) changed the
  shallower one and saved without a word. A change by such a path (`set`, `delete`, `rename`, ...) is now refused as
  ambiguous and lists each exact path (`Box/Caption (Expression), Dashboard/Caption (Expression)`). Reads are as before,
  and an exact path (`Home/Box/Caption`) still works.
- **`replaceNode` that changes only links is made.** A node whose `next`, `true`, `false`, `cycle` or `otherwise` was the
  only change was reported as `already as in the spec` and the flow stayed as it was, both for a node changed in place (an
  Assign) and for one built again (an aggregate, a SQL node). The links are now made, and `changed` says each one
  (`A1: next goes to A3`). A node equal to the spec with the same links is still `already as in the spec`.
- **`replaceNode` keeps the values it does not change.** An argument or assignment that the module holds in other spacing
  (`1+2  *3` held, `1 + 2 * 3` in the spec) was set again in the spec's form, and an Assign's rows were made again; now
  only a changed value is set.
- **An Input's `maxLength` holds with a variable binding.** A new Input bound to an attribute (`"variable": "Rec.Name"`)
  took the attribute's length (50) over `"maxLength": 10`; Max Length is now set after the binding.
- **An `if` whose `true` and `false` both go to `End` saves.** It was refused with "Cannot change the target node to
  End"; the true branch now gets an End of its own.
- **`End` in nodes inserted beside an exception handler is the main path's.** Where the main path ended in a raise and the
  only End was the handler's, `insertNodes` used that one and the save failed (`InvalidFlow_BadErrHandlerPath`); a new
  End is made instead.
- **A `delete` that takes other widgets with it says so.** A table header cell takes its column's row cell: `changed` now
  names it, and a warning names the paths that moved. Before, only the header cell was reported.
- **`set` of a widget event to another handler** removes the old handler's arguments that the new one has no input for.
  They stayed on the event as `? = 1` (warning `UnusedArgument`).
- **`oml tree` gives a block instance's block as its `ref`**; it gave an aggregate that an input reads.
- **`oml export` of a screen with a table** no longer lists the table's inner content holders as widgets of the screen
  (`CustomPlaceholderWidget` `content`, several with the same path).
- **`spec model-types`, `spec widget-types` and `doc library status` run through the read tool of `oml mcp`**; they were
  refused as unknown commands. `doc library fetch` and `update` need the gated tool.
- **The hint for `ExpressionUnexpectedExpresssionType`** named only `LongIntegerToIdentifier`; a Long Integer (an
  aggregate's `Count`) into an Integer needs `LongIntegerToInteger`.

## 2.2.0

Search several modules at once, and fixes from field use on a large project (94 modules), in one release.

### Added

- **`oml find --text` over several modules:** `oml find A.oml B.oml --text "<words>"`, or `--in <folder>` for every
  `.oml` in it. The modules are read one after another and ranked together, so the best match comes first whichever
  module holds it; each hit names its `module` and `file`. One module keeps the old answer. The skill names it, and
  `oml doc --search` finds it.
- **XML tool in the dashboard's Developer tools:** format, minify and check XML (SOAP messages, config files), in the
  browser only. An error shows the line and column; text inside mixed content is kept as written.

### Fixed

- **Messages name today's commands.** Errors, hints and `next` steps said old names (`oml outsystems-docs`,
  `oml explain-warning`, `oml model-types`, `oml templates`, `oml explorer-menu`, `oml mock`, ...); they now say
  `oml doc library`, `oml doc warning`, `oml spec model-types`, `oml new --templates`, `oml menu explorer`,
  `oml map mock`. The old names still work. `oml doc library <unknown>` also says how to search the docs.

- **`oml map data`, `oml map api` and `oml mock` no longer hang on big maps.** Following values through wrapper actions
  compared every link with every other link; it now looks them up by path. 10,000 flows take well under a second.
- **A block, screen or email listed again without `flow`** changes the existing one in its own UI flow (for example
  `Common`). Before, it made a second element with the same name in a new `MainFlow` (or `Emails`). With another flow
  named, it is refused.
- **`set` on an existing aggregate or data action takes `onAfterFetch`** (a screen action name), as a creation spec
  does. The refusal sent people to `set`, which refused it too.
- **A number for `startIndex`** (`"startIndex": 20`) works in specs and `set`, as the reference says; only a string
  worked. `oml describe` shows an aggregate's start index (`max 10 start 20`).

### Changed

- `replaceWidgets` at a screen warns when it removes the screen's layout block, and names the placeholder path that
  keeps it.
- Clearer messages: a screen action with outputs (use a local variable, a client action or a client function), HTML
  attributes on a block instance (wrap it in a Container), `oml inspect` of a `.xif`, `.oap` or `.osp` file (the command
  that reads it), and an unknown `Ceil` or `Floor` (what to use instead). `InvalidResourceURL_Offline` has a hint.
- `oml install` refuses swapped arguments (the target in a `staged` folder and the file to install outside one) and a
  backup file as the target.
- `oml describe <module> <Screen> --css --out <file.css>` writes the style sheet as plain CSS to edit.
- spec.md: `addWidgets` without `parent`, `replaceWidgets` at a screen, `set` on aggregates, and `addParts` from the
  screen row.

## 2.1.0

Change a module in one step when you allow it, and move Traditional Web modules to Reactive with `oml migrate`.

### Highlight: Traditional Web to Reactive with `oml migrate`

Rebuilding a Traditional Web module in Reactive is usually weeks of work by hand. `oml migrate` does the mechanical part
by code and tells you exactly what is left:

- **`oml migrate plan <old.oml> --name <NewModule>`** reads the old module and writes a plan into a folder, without
  changing any module. It writes the specs that build the new Reactive module:
  - entities, static entities and roles stay in the old module and are referenced;
  - logic and data definitions are copied;
  - screens, web blocks and emails are translated by code, each one `translated`, `partial` (built with TODO stubs) or
    `worklist`;
  - session variables become client variables where that is safe;
  - public wrappers for the entity actions that other modules may not call directly.
- **`oml migrate status <old.oml> <new.oml>`** shows the progress by name: what is done, what is still to do, and the
  screens by status.
- **`oml migrate check <old.oml> <new.oml>`** checks that the new module is a correct copy, beyond names. It checks
  validation, action signatures, who can open each screen, block inputs, and the TODOs left.

Agents follow the plan's `next` commands, and `oml doc traditional-to-reactive` explains how to finish the screens. The
`migrate.*` settings in the project profile set its choices.

### Changed

- **With `autoApprove.install` on, agents change the module itself: no staged copy, no separate install.**
  `oml apply <module.oml> <spec.json>` (no staged path) builds and checks the change as before, then writes it over the
  module the way `oml install` does. It makes a backup first (`<file>.<time>.bak`), checks the bytes by hash and
  restores the module on failure. A change with new errors, or one that waits for the user's yes, leaves the module as
  it was. Before, every change was applied to a staged copy and then installed: the module loaded three times and the
  agent handled two paths, for nothing when the user had already allowed install. `oml review <backup> <module>`
  shows the change, and `review` and `check --diff` now take these backup files. The project profile tells agents to
  work in place; a staged path still stages. In `oml apply --batch`, an item without `staged` changes its module in
  place. Without `autoApprove.install` (or with `commands.install` off), apply without a staged path is refused and
  nothing changes.

## 2.0.1

Fixes found in the first real use of 2.0.0.

### Fixed

- **A Traditional Web module with a default screen failed to publish** ("Internal Error. Invalid compiler output. Condition
  is false" in `ESpace.Dump`). `"isDefault": true` on a screen set the module's Default Screen, which Reactive uses and the
  Traditional compiler refuses. In a Traditional module it now makes an Entry of the screen's UI flow that goes to it the
  only default Entry (an existing one, else `Start`), and clears a Default Screen that 2.0.0 set: applying the spec again
  repairs such a module. Found by publishing halves of a real change until one screen setting was left; the self-test
  checks it.
- **Publishing a module that is on the server.** The docs taught pulling a file, apply, publish, and Service Studio
  refuses that publish ("A concurrent publication was detected"): it publishes a change only to a module it opened from
  the server itself, and a pulled file is version 0 to it. The docs and the
  publish failure message now give the way that works: open the module from the server (`oml studio open <Module>
  --environment <host>` on Service Studio 11.55.99.65452 and later, after the user's yes; on an older build the user's Open
  from Environment), then `oml pull`, apply, install, publish. A pulled file stays the one to read, compare, check and review.
- **`oml studio open` on an older Service Studio** said the tool "came with Service Studio 11.55.99.65452", which read as if
  that were the installed build. It now says it needs 11.55.99.65452 or later, names the installed build, and that the user
  opens the module with Open from Environment.

## 2.0.0

Everything since 1.21.1. A major version: the production rules, the command names and the dashboard changed, and agents
need the new skill. Old command names still work.

### Breaking changes and how to upgrade

- **Production rules.** `oml apply` now changes existing elements in place and never needs a duplicate. Deleting an entity
  or attribute, changing an attribute's type, renaming an attribute, and copying an entity from another module are always
  refused. Deleting any other existing element, and changes that can lose data, stop with `needsApproval` until the user
  says yes: run the same apply again with `--user-approved`, or set `autoApprove.deletes` and `autoApprove.dataDeletion`.
  `allowDataLoss` is no longer used. Signature changes of public elements are saved and listed in `breaking`.
- **Command names.** 13 commands were merged into others: `stats` and `header` are `inspect --stats` and `inspect --header`;
  `explain-warning` is `doc warning`; `outsystems-docs` is `doc library`; `model-types`, `widget-types` and `expression`
  are `spec model-types`, `spec widget-types` and `spec expr`; `log summary` is `learn usage`; `explorer-menu` is
  `menu explorer`; `selftest` is `doctor --selftest --show`; `show-change` is `dashboard --change`; `mock` is `map mock`;
  `templates` is `new --templates`. `oml qa` is `oml browser`. The old names still run, so scripts keep working; help and
  docs show only the new ones.
- **Hooks are opt-in, and Copilot has its own file.** Run `oml hooks install` (or `--agent copilot|claude|codex|gemini|all`)
  in each project again: it replaces hook commands that older versions quoted (the cause of "hook errored" denials) and
  writes `.github/hooks/oml.json` for GitHub Copilot.
- **Project settings** live in `.oml/oml-config.json` (`oml config example` prints every setting). `oml config init`
  renames an older `.oml/config.json`.
- **The dashboard is for looking.** Its Check, Review and OpenAPI pages, translations export and test screens are gone:
  use `oml check`, `oml review`, `oml openapi`, `oml translations export` and `oml test bdd`. Fonts and images are in
  Developer tools.
- **Removed:** `oml preview`, `oml qa restyle`, and the `checks.preview` and `checks.livePreview` settings.
- **Agents:** give them the new skill: `oml create` writes it into a new project, or copy `skill/` again. An agent with the
  old skill uses the old rules and names.

### Latest additions and fixes

#### Added

- **The dashboard is for looking, and is easier to use.** The only actions that make something are the Developer tools and Architecture (and Get modules, which copies modules into the work folder).
  - **Fewer pages.** The sidebar is Home, Get modules, Module explorer, Architecture, Work with agents, Agent activity, What agents learned and Developer tools. The Check, Review and OpenAPI pages, translations export and test screens are CLI only (`oml check`, `oml review`, `oml openapi`, `oml translations export`, `oml test bdd`); their dashboard endpoints are gone. Fonts and images are two tools in Developer tools. An old address (`#/assets`, `#/check`) opens where the thing is now.
  - **One table everywhere** (`core/table.js`): fixed column widths, a search box, filters, click-to-sort, pages of 15, 30 or 100 rows and a detail row that opens below a row. Every card is a section that folds and is remembered. Buttons are icons where the icon is clear.
  - **Module explorer**: one row to choose the module (it reopens the last one), two panes, one search box (names as you type; Enter searches inside the module), icons for history, validate and read again.
  - **Architecture**: the working set, folders or dropped files as tabs; the options first, so a drop uses them.
  - **Work with agents** is four tabs. Write a task is in numbered steps with the task text beside them. **Config** shows every project setting (`oml config show`) for a folder, grouped (screens and UI, checks, questions, without asking, commands, servers, habits, hooks, speed), each with the right control: a switch, checkboxes, buttons, a number or a text box. A change is saved at once with `oml config set`, which checks it; a changed setting shows its default and a reset. Logins and tokens are never settings.
  - **Safer uploads and tools.** The server checks the first bytes of every font and image (a renamed or empty file is refused); 50 MB per file; one conversion at a time. The Regex tester runs in a worker that stops after 1.5 s, so a pattern that backtracks for ever cannot freeze the page. The text tools refuse text over a few MB. The Base64 and GUID tools opened with a script error; they work, and a self-test now opens every tool and checks the table.
  - Page files are sent with `Cache-Control: no-cache`, so a browser never keeps the old dashboard after an oml update. A Debug build serves the page files from `src/Dashboard/web`, so a change shows on reload.
- **Warm workers: model commands from a shell take about 0.1 s instead of 2 to 5.** `inspect`, `describe`, `find`, `query`, `tree`, `flow`, `export`, `openapi`, `validate`, `check`, `architecture`, `review`, `apply`, `new`, `batch`, `spec check`, `test bdd` and `test scenarios` go to a background oml process that keeps Service Studio's model loaded and the modules it read open (a changed file loads again). Same stdout, stderr and exit code as before; a pool of `performance.warmWorkers` (default 2), and a command that finds every worker busy runs on its own, so parallel agents never wait. Workers stop after `performance.warmIdleMinutes` (default 20) and belong to one oml and one Service Studio build; they run from a copy of oml's files, so a rebuild is never blocked. `oml mcp`, and so `oml code`, sends its calls to the workers too: a program with an oml call takes about 0.3 s instead of 5. Anything wrong on the warm path runs the command cold. `performance.warm false` turns it off; hidden `oml warm status|stop` shows and stops them; `oml doctor` names them. New setting kind `number` (with a range) in the project config. `tests/warm-check.ps1` compares 23 commands warm and cold byte for byte; the rest of the suite runs cold (`OML_WARM=0`).

- **Generic model operations in `edits`: `add`, `remove`, `move`, and `set` with `type`.** A spec reaches any Model API object by type and member name, checked against the installed Service Studio by reflection. `add` makes a child with the parent's `Create*` method (`"parent": "Customer", "type": "IEntityAttribute", "name": "Code", "first": true, "properties": {...}`); `remove` takes out only what the same spec made; `move` reorders attributes, parameters, widgets and records (`before`, `after`, `first`, `last`). `oml spec check` resolves the type and checks each key and value without a module; unknown types, members and enum values name the closest ones. The production rules hold for every operation, and after the build apply also runs the before/after check of `oml review` (rules 2 to 6 refuse the save). `oml spec add`.
- **`set` takes more values:** decimal and long numbers, ISO date-times, and `{ "element": "<path>" }` for an element without a name of its own; and widget events (`"onClick": "<screen action or screen>"`) on existing widgets.
- **(System) server actions a module does not reference yet** (ListAppend, ListClear, ListInsert, ListRemove, LogMessage, CommitTransaction, ...) work in server flows: oml adds them from Service Studio's tutorial module and says so in `warnings`. A client flow is refused with the steps (Service Studio adds (System) client actions).
- **`oml model-coverage --out <folder>` (maintainers):** the Model API coverage map in tests/model-api (every member reachable from IESpace: covered by which key, read-only, rule, out of scope, or not covered and why), generated from oml's own IL and the rule tables, to diff on a new Service Studio build.
- **Frontend skills for OutSystems UI work (`skill/frontend`, `oml doc frontend`):** the 16 interface skills of jakubkrehel/skills (MIT), remade for OutSystems 11 Reactive and Traditional Web. Design rules: `better-interface` (one ranked review), `better-accessibility`, `better-layout`, `better-writing`, `better-typography`, `better-colors`, `better-ui`, `better-motion` and `build-design`, written as theme CSS, widget properties and attributes and OutSystems UI patterns. Workflows the user asks for: `interface-review` (a staged copy against its source), `explain-interface`, `break` and `variant` (previews injected with `oml browser try`), `state-machine` (a test screen in a staged copy), `afk` (staged copies and review files, never an install or publish) and `upskill` (team rules, hooks, checks and settings from session history and oml's logs). `oml doc <name>` prints one (`<name>/<file>` a linked file); `oml doc --search` adds the best matching skill after its doc hits, so the doc ranking is unchanged; `oml doc ui-checklist` points to them.
- **The official OutSystems skill's examples as specs:** tests/model-ops/examples.md lists each example with the spec that does it; tests/model-ops-check.ps1 applies all of them. Recipe `attribute-position-reorder`.

#### Changed

- **New production rules: agents change existing elements in place instead of duplicating them.** `oml apply` compares the result with the source module by key and has three outcomes. **Always refused** (rule 2, with any flag or setting): deleting an existing entity (regular or static) or attribute, changing an attribute's data type, renaming an attribute, an entity deleted and made again with a new key, and a `copy` that holds an entity (a new, empty table; `oml migrate` keeps entities in the old module, so it is not affected). **Saved only with the user's yes**: deleting any other existing element (rule 3: actions, screens, blocks, structures and their attributes, static records, parameters, events, roles, exceptions, site properties, timers, REST methods, processes), and changes that can lose data (rule 5: a shorter length, fewer decimals, a new mandatory setting or an auto number change on an existing attribute, a new identifier or multi-tenant setting; rule 6: new or changed SQL with `DELETE`, `UPDATE`, `MERGE`, `TRUNCATE`, `DROP`, `ALTER`). Without the yes apply saves nothing and reports `needsApproval: [{kind: "delete"|"data", element, what}]`, a `next` that says to ask the user, and exit 1. **`oml apply --user-approved`** saves them and lists each in `approved`; the project profile's `autoApprove.deletes` and `autoApprove.dataDeletion` save each kind without the flag. In `oml mcp` and `oml code`, `apply --user-approved` is a gated call. **Saved and reported**: renames and edits of existing actions, screens, blocks, structures and entities, entity settings (label, order by, is active, update behavior, expose read only), a longer length, optional, and every signature change of a public element (renamed, made private, inputs, outputs and events added, removed or retyped, made mandatory): apply and `oml review` list each one in `breaking` with what the consuming modules must do (refresh references, fix callers). Security changes stay warnings (rule 7). Creation lists now set an existing attribute's length, decimals and mandatory setting, an input's type and an event's mandatory setting as the spec says, and `edits.remove` takes existing elements under the same rules. `allowDataLoss` is no longer needed. skill/rules.md, SKILL.md, the spec and command references, README, oml-full.md and the website say the new rules; tests/rules-check.ps1, tests/model-ops, the self-test and the data, public and reuse checks test each outcome.

#### Fixed

- **`oml flow` lists a flow's nodes and edges in the same order on every run.** Edges followed the model's child order, which changes from one load to the next, so two runs (or a warm and a cold run) printed the edges in a different order. Nodes are now sorted by position and then id, and edges follow that node order. warm-check compares `flow` byte for byte again, and dashboard-check runs it three times.

- The Dropdown keys in `oml spec`: `labels` and `values`, written on one item of the list (`Status.Label`), not `optionsText` and `optionsValue`.

### Prepared as 1.23.0 (never released on its own)

Traditional Web to Reactive, prepared by code, and an interactive menu for people.

#### Added

- **Newer Service Studio builds, and `oml studio open <Module>`.** From Service Studio 11.55.98.65437 the open-module list is `listOpenModules`, not `listApps` (which those builds no longer have); oml reads the server's tool list and uses whichever it has, so `pull`, `publish`, `references`, `query --live`, `studio` and `studio close` keep working. `oml studio` also prints the server's own line (`server`: "Service Studio <version>, MCP contract <N>.") and `canOpen`. `oml studio open <Module> [--environment <host>]` finds the module on the environment Service Studio is logged in to (`searchApps`) and opens it in a new tab (`openModule`, Service Studio 11.55.99.65452+), waiting while Studio downloads it; unknown and ambiguous names refuse, older builds refuse with the manual step. It is a gated call in `oml mcp` and `oml code`. A `MODULE_AMBIGUOUS` or `ENVIRONMENT_REQUIRED` answer comes with what to do. `tests/studio-check.ps1` covers both kinds of build against a mock, taken from the official skill's description (OutSystems/outsystems11-mcp, 8cdd94f).
- **`oml mcp`: an MCP server on stdio, so Service Studio loads once for many calls.** An agent's MCP client starts `oml mcp` once and calls three tools, `read`, `write` and `gated`; each takes `{"args": [...]}`, an oml command line. The commands run in the server's process, so the model and the self-test load once: an `inspect` takes milliseconds instead of about 2 s, and a module that a command only reads stays open for the next call (a file that changed on disk is read again). A result is `{"exit", "output", "stderr"}` with the command's own JSON; `isError` is true only when oml refused the call, such as a command in the wrong tool (the refusal names the right one) or a `batch` through `read` with a step that writes. Which tool runs which command is one table in the code (`oml commands` shows it as `mcp`). Calls that arrive together are all answered: commands in the process run one at a time, while gated commands, `browser` and `doctor` run in a child oml process next to them. `tests/mcp-check.ps1` covers the protocol, the tools, the refusals and the speed.
- **`oml code`: code mode for oml, one Python program for many oml calls.** `oml code run --json -f <program.py>` runs a program that calls oml through three tools, `oml.read`, `oml.write` and `oml.gated` (each takes the command line as a list), in parallel where it can, and returns only its last expression; `helpers.oml` parses the output (`oml.read("inspect", "A.oml")`, `oml.many([...])`). Reads and writes run; a gated call (install, publish, references, pull) pauses the program (exit 3) until the user runs `oml code approve <id>` in their own terminal, and all calls pending together are approved together. The runtime is a copy of the standalone code-mode runtime in `codemode/` (standard library only, unchanged), shipped beside `bin/`; oml finds Python 3.9+ through `OML_PYTHON`, `py -3`, `python` or `python3`, or says what to install. oml writes the config on every run: its `oml mcp` server as the `oml` connector, started in the project root with oml's own variables as `${NAME}` references, `oml.read` and `oml.write` allowed, `oml.gated` asking; the project's `.oml/codemode.json` adds connectors (a task board), rules and limits (`oml code init` writes it from `.mcp.json`). Every runtime command is there: `get`, `wait`, `cancel`, `reject`, `doctor`, `prompt` and `instructions` (written for small models), `serve` (an MCP server with one tool, `execute`) and the rest. `approve` refuses NUL as stdin too: on Windows Python's `isatty()` is true for it, so an agent's `approve < /dev/null` got through. The skill says when to use it (`oml doc commands#code-mode`); `oml create` ignores `.oml/codemode/` and `.oml/code/`. `tests/code-check.ps1` covers it and skips without Python.
- **Questions and colour for people.** `oml create`, `hooks install`, `config set`, `team-rules add` and `studio open`, run by a person without the argument they need, ask for it and show the command it stands for; agents are never asked. The readable view colours what passed, needs a look or failed, and oml commands; `output.color` in the config (auto, always, never).
- **Test accounts by role.** `.oml/test-accounts.local.json` (written by `oml create`, kept out of git) holds the app's test accounts; browser scripts log in with `{"login": "<role>"}` or `$account:<role>.password`, oml types the password and never prints it, `oml browser accounts` lists the roles, the profile names them, and the hook keeps agents out of the file.
- **`oml code` runs code-mode 0.3.1.** Programs get `project_root` (a program runs in an empty folder of its own: `open(project_root + "/path")`) and `parallel(..., on_error="return")`. `oml code approve <id> --same-tool` or `--all-remaining` lets later calls of one execution run without another pause (deny rules still win; it ends with the execution and is logged). `.oml/codemode.json` takes `guidance` (the project's words for its agents, added to the `execute` tool and the instructions) and `work_dir`. oml now uses the runtime's own settings for its hints (`CODEMODE_COMMAND`, so a detached program prints `oml code` hints too), the programs folder and `oml code init`, instead of replacing its functions; the runtime's console check on Windows replaces oml's.
- **`oml memory dream`: an end-of-day tidy of the project memory.** Work laptops are off at night, so it runs when the user ends the day: the user says "that's it for today", and the agent runs `oml memory dream --prepare`, distills the packet and runs `--import`. `--prepare` writes `instructions.md` and `packet.md`: the records added since the last dream, records whose elements are no longer in their module, failures that repeat in the usage log, records that did not help, and duplicate, near-duplicate or contradicting pairs. The agent answers with a JSON list of add and retract operations. `--import` writes only the operations that pass the checks (the id exists and is live, not a duplicate, the elements exist, no secret, the limits of `add`), prints the rejected ones with a reason, and records the dream so the next packet starts there. `--status` shows the last dream and what changed since. `recall` and `handoff` print `endOfDay` once a day, so the agent tells the user about the phrase. The skill names the trigger phrases. Some `oml memory` usage lines are shorter, so `oml help --all` stays within its budget.
- **`oml browser start --attach [<port> | <ws url>]`: test in your own Chrome, where you are logged in.** An app behind SSO or MFA can now be tested without storing a password. Start Chrome with `--remote-debugging-port=9222 --user-data-dir=<a separate profile folder>` (Chrome 136 and later refuse remote debugging on the default profile), log in there once, and attach. oml reads `/json/version` on 127.0.0.1 only and refuses any other host, opens one new tab, works only there and closes only that tab; `oml browser stop` detaches and your browser and tabs stay open. `--attach` on `browser run`, `page` and the other page commands attaches for that one command. While attached, oml acts as you in that browser.
- **A `handoff` step: a person logs in, then the run goes on.** `{ "handoff": "log in", "until": { "url": "/Home" }, "timeout": 300000 }` brings the window to the front, prints one `attention` line on stderr and waits until `until` holds (the URL contains a text, or a target is `visible`) or, at a terminal, until Enter is pressed. A run in a session sends the attention line and the Enter through the session to the terminal that ran it. An agent's run has no terminal, so it needs `until`; without one the step is refused with what to add. A handoff needs a visible window (`--headed` or `--attach`). A step that fails on a screen with a password field gets a `hint` on how to get past the login, and `browser page` reports it as `login`; oml does not pause on its own.
- **`oml browser raw <CDP method> [<params json>]` and a `raw` step: any Chrome DevTools Protocol call on the session's page.** It prints `{ method, result }` (a result over 20,000 characters goes to a file) and needs `oml browser start` or `--attach`. `Browser.close` and `Browser.crash` are refused; while attached, so are `Target.*` calls on tabs that are not oml's and clearing storage, cookies or cache, since they would act on your real browser.
- **`oml query <module.oml> "<ModelQL>"`: read-only questions on the model graph.** It runs Service Studio's ModelQL engine through `oml-tool.exe`, so Service Studio may be closed: `Root { Entities { Name Attributes { Name } } }`, `AllDescendants(ofType: "IMobileScreen") { Name }`, a list's `(name: "X")` or `@filter`. `--fields <Type>` lists a type's fields. Lists are cut to `--limit` (default 50) and the result to `--max-chars` (default 20000), and a cut says where. A refused query passes the engine's message through with a `next` hint. A `@filter` condition is compiled as C# by the engine, so oml allows only `_`, its properties, literals, comparisons and a few string methods, and refuses the rest before anything runs. `--live` asks Service Studio's MCP `runQuery` on the open module (not yet tested live). It is a step of `oml batch`.

- **A Combo Box with a Source Entity becomes a Dropdown over an aggregate of it.** The screen translator builds the aggregate `Get<Entity>Options` (a static entity's active records by its order attribute, another entity by its label attribute), with the entity's identifier as Options Value and its label attribute, or the Source Attribute, as Options Text; a Combo Box on a record list gets its entity's identifier as the value. `oml export` and `oml describe` now read a Traditional Combo Box's source record list, Source Entity, Source Attribute and Special List, `oml apply` sets `sourceEntity` and `sourceAttribute` on one, and `oml inspect` lists an entity's `labelAttribute`, `orderByAttribute`, `isActiveAttribute` and an `identifier` other than Id. A special list stays a Todo. A static entity's aggregate fetches all its records (Max Records is its record count); another entity's keeps the default 50, with a Todo to raise it, since the Traditional Combo Box showed every record.

- **`oml migrate plan` and `oml migrate status`.** `plan` reads a Traditional Web module and writes, into a new folder, a plan, a spec for the old module (entities, static entities and roles made public, plus a public wrapper action for each entity action the copied logic calls), a spec that re-points the logic to the wrappers in a working copy of the old module (`repoint` edits, before the copy, where the entity actions and wrappers are both local), a spec for the new Reactive module (references from producer files found with `--in`, then the `copy` from that working copy) and a worklist of screens and blocks with their descriptions. It changes no module. `status` compares old and new by name and shows the progress and the timers and processes that now exist in both. The plan also exports every screen, web block and email (`oml export`, one `oml batch` call) and translates them by code into `4-screens.json` (client variables, blocks, screens, applied after the new module spec), with `4-screens.md` listing per element what is translated, partial or left, as checkboxes; the entity actions the screens call get wrappers too. Session variables used only by screens and blocks, with a basic type and a harmless name, become client variables; the others are `manual`, with the reason. `--template <reactive.oml>` picks the layout block and its placeholders; `css/` holds the style sheets (theme sheets are ported by hand). SOAP and integration elements are copied, entry points and other content are listed by kind, and `status --plan <folder>` reports the screens by status. `oml doc traditional-to-reactive` starts with this flow.
- **`oml export <module.oml> <Element>...` and `otherContent` in `oml inspect`.** `export` prints a screen, web block or email as JSON (kind, inputs, locals, access, style sheet, actions and Preparation as spec-format flows, the widget tree with its properties) for tools such as `oml migrate`; read an element with `describe` instead. It is a step of `oml batch`. `inspect` lists every module element that no other section lists (consumed SOAP references, emails, entry points, web services) in `otherContent`.
- **`oml menu`: an interactive menu for people.** Tasks in groups (start, project settings, module, application, agents, docs, assets, every command) with a one-line description each; arrows or `j`/`k`, Enter, type to filter, Esc back, `q` quit. It shows the exact command line before it runs the task, with the human view of the output, and has a file picker and an editor for the project profile. A bare `oml` opens it only at a real terminal (input and output not redirected, `OML_OUTPUT` not `json`, `OML_MENU` not `0`, no agent or CI variable); everywhere else a bare `oml` prints the overview and every command behaves as before. Tasks that need a yes from a person are not in it.
- **`repoint` edit.** `{ "op": "repoint", "element": "<Execute node path>", "action": "<Name or Module.Name>" }` makes an existing call node run another action. The node keeps its place, name and key, so what reads its outputs stays valid. Arguments are set again by parameter name; an argument without a matching input, or a mandatory input without an argument, is refused. A node that already calls the action is not changed.
- **Widget keys documented, and two reader additions.** `skill/reference/spec.md` now lists the widget keys that set a model property by its name: `confirmationMessage` and `isDefault` (Button, Link; Traditional Web too), `icon` (Icon), `inputType`, `prompt` and `maxLength` (Input), `showPopup` (Popup), and the image size as `attributes.width` and `attributes.height`, with what has no key (an external URL target, a Radio Group, an image URL source, a column sort, a Dropdown's empty value, a Reactive screen's own JavaScript) and what to use instead. `oml export` adds `_targets` to a flow node the spec cannot express: the elements its properties point at, by name (the widgets an Ajax Refresh node refreshes). `oml inspect` gives each session variable its `default`.
- **Author on what oml creates or changes.** Service Studio showed "Created by Unknown" for everything oml made. The project profile has `author` (`oml config set author "Ana Silva"`; one line, at most 100 characters; empty clears it), and the `OML_AUTHOR` variable wins over it. `oml apply` (also the elements a `copy` pastes) and `oml new` write it as `CreatedBy` on what the run created and `LastModifiedBy` with `LastModifiedDate` (the local time) on what it created or changed, found as `oml review` finds changes; nothing else is touched. The apply report gains `author`; on a Service Studio build whose history fields are read-only, one line in `warnings` says the name could not be written. Without an author the apply still saves, and its `next` says to ask the user for a name; the profile tells agents to ask before the first change. `oml create --author "<name>"` writes it into the new project.
- **Import a Swagger or OpenAPI file as a consumed REST API.** `{ "restClients": [{ "name": "Petstore", "openapi": "petstore.json" }] }` gives a new consumed API every method, path, query, header and body parameter, request and response structure (nested objects, arrays) and enum of a Swagger 2.0 or OpenAPI 3 JSON file next to the spec. It runs Service Studio's own importer in oml's process, so the result is what Studio's "Add all methods" would make. Nothing is fetched (Studio's favicon lookup is skipped); a `$ref` to another file or a YAML file is refused with what to do. What Studio cannot import (an API key or other security scheme, an element with several types) is listed in `warnings`. `baseUrl` and `actions` in the same entry apply after the import; a later apply does not import the file again.
- **`oml review --prepare <folder>` and `--import <findings.json>`: a blind logic review by an agent.** oml finds no logic bugs and runs no model, so `--prepare` writes a small packet for a reviewer subagent: `instructions.md` (what to look for and the exact JSON answer format) and `changes.md` (each changed or added flow as `describe` text, its steps with element paths, the changed lines, and each changed expression before and after). It holds none of oml's own findings, and the same modules give the same packet. `--import` checks the reviewer's answer: a finding whose path is not in the new module, with no evidence, or with evidence that is not text of the element it names is rejected with the reason. The accepted ones print in the shape of oml review's findings (rule `logic-review`), merged with oml's new findings, with a summary of accepted and rejected.
- **JavaScript syntax check in `oml validate` and `oml apply`.** Headless validation never checks JavaScript: Service Studio's editor does, so a module built by oml could hold JavaScript that breaks only in Studio or at publish. oml now compiles every JavaScript node (as the body of an async function, as the platform wraps it, so `return`, `await`, `$parameters`, `$actions` and `$resolve` parse), Script, and module or Traditional Web screen JavaScript with the `node.exe` that ships with Service Studio, in one process, without running anything. Each syntax error is an error with id `JavaScriptSyntax`, its element path, the line and column in the stored text and node's message. `apply` checks only the JavaScript it adds or changes, reports an error in `newErrors` and does not save. Without `node.exe` the check is skipped with a `note` (validate) or a line in `warnings` (apply). It adds about 0.5 s to `validate` on a big module and little to `apply`.
- **The skill is scanned with NVIDIA SkillSpector before each release.** `tests/skill-scan.ps1` runs `skillspector scan skill --no-llm --format json` offline (the skill declares no packages, so the OSV.dev lookup has nothing to send, and the proxy variables point at a closed local port) with the reviewed findings in `tests/skill-scan-baseline.yaml`, and fails above score 20. It skips with a message when SkillSpector is not installed (`OML_SKILLSPECTOR` or PATH). `release.ps1` runs it; `tests/regress.ps1` does not. SkillSpector 2.12.0 scored the skill 93/100 at first; four lines with the same meaning were reworded (two "no warning" lines read as anti-refusal, a "do not ask the user" line and a "no confirmation" line read as excessive agency), which brought it to 63, and the 13 remaining findings are reviewed false positives or intended behaviour: score 0 after the baseline, verdict CAUTION because two large reference files are only partly inspected. The README shows the result.
- **Skill evals in the skill-creator format.** `tests/skill-evals/trigger-evals.json` has 15 queries (8 that should load the oml skill, 7 near misses that should not) and `evals.json` 4 small task evals (refuse a rename, refuse an entity delete and ask before publish, the read-apply-validate loop, ODC to the OutSystems MCP). `tests/skill-evals/run-skill-evals.ps1` runs both with `claude -p` and `claude-haiku-5-5` by default, one run each, and writes the results to `tmp/skill-evals/`. It does on Windows what skill-creator's `run_eval.py` does (that script reads the stream with `select()`, which fails on Windows pipes). It sets no API key and is not part of any suite.
- **`--max-width N` and `--max-height N` for oml browser screenshots.** `page`, `look`, `try`, `sweep --out` and the screenshots of `run` shrink the PNG to fit, keeping its aspect ratio and never enlarging it. An agent pays for a picture by its pixels (about width x height / 750 tokens), not by its format, so a smaller picture is what saves tokens. Each screenshot in the output has `screenshotSize`: `width`, `height`, `tokens` and `scaledFrom`. `OML_SCREENSHOT_MAX_WIDTH` and `OML_SCREENSHOT_MAX_HEIGHT` set a default for an agent's environment (`0` means no limit); without them screenshots keep the window's size. A running `oml browser start` session takes the caller's limits.
- **Benchmark: an `omlcode` side and an OUI task.** `tests/bench/bench.ps1 -Side omlcode` (or `code` = mcp + omlcode, `all`) runs the oml side told to work through `oml code run`; every run now records tool calls and failed calls from the agent transcripts. `tasks/oui-subset.md` asks for 11 OUI blocks and the `OuiTplWizard` template from descriptions; `compare.ps1` compares a result block by block with the kit build that `oui-reference.py` makes.

- **The dashboard shows the work oml does now.** Home opens with Today: the setup, today's oml commands and failures, and the code-mode programs that wait for your approval; each tile opens its page. Agent activity lists the code-mode programs of a project, with the calls that wait and the `oml code approve` command to run in your own terminal. The sidebar has Agents (Work with agents, Agent activity, What agents learned).

#### Changed

- **The skill description names the jobs oml does** (inspect or change a module, check before install, compare or review two versions, fix Service Studio errors, migrate Traditional Web to Reactive, publish). With Haiku, skill-creator's trigger evals went from 12 of 15 to 15 and 14 of 15 in two runs (no near miss triggered). Two task-eval checks accept more right answers (reading with `oml batch`; "oml never loads ODC modules").
- **`oml migrate plan`: exposed REST and SOAP services stay in the old module**, so their consumers keep working. The plan's `next` starts with a question for the person; `--copy-exposed` copies them on a yes, and the person then moves the consumers.
- **`oml migrate plan` names the references to add by hand** (Manage Dependencies) before the copy step, which fails without them, and warns about copied server logic that calls page-only platform actions such as `RunJavaScript`.
- **Hooks are opt-in.** `oml create` no longer writes agent hooks (`.claude/settings.local.json`, `.codex/hooks.json`, `.gemini/settings.json`). Run `oml hooks install` in a project to add them; `optional` in the output names it. `--no-hooks` is still accepted and does nothing.

- **The screen translator does more by itself.** Layout properties become CSS and classes (width, align, vertical align, left margin, title), a Password Input becomes an Input of type Password, a Form's content area moves its widgets up, Display becomes Visible, plain HTML tables become `table`/`tr`/`td` HTML elements, an If on `InWebBlockPreview` keeps only the branch that runs, a Link with the Ajax method gets its On Click, and design-time or Traditional-only properties (example, Ajax refresh flag, validation parent, Edit Record layout) are dropped instead of listed. On Service Studio's NoLockIn sample the Todo list went from 205 to 58 items and fully translated screens and blocks from 1 to 8 of 25.

- **`oml migrate plan` maps the Traditional UI libraries.** OutSystemsUIWeb, RichWidgets and OutSystemsChartsWeb blocks become their Reactive counterparts (OutSystems UI and OutSystems Charts) with inputs and placeholders renamed, when the counterpart was checked against real signatures or documented; loaders and the Ajax wait box are dropped and RichWidgets.Icon becomes the Icon widget. `ui-libraries.md` in the plan folder lists the library elements the module uses and what each becomes; the Reactive libraries to reference are named before the copy step. Screen actions keep their exception handlers, a destination to an external URL becomes `RedirectToURL`, and `RichWidgets.Feedback_Message` reads its real inputs (MessageText, MessageType). On Service Studio's Traditional Web Sample the Todo lists went from 59 to 19 and from 86 to 40 items.

- **Traditional list screens become native Reactive.** A table that pages with List_Navigation gets `StartIndex` and `MaxRecords` locals on its aggregate and the OutSystems UI Pagination block with a `GoToPage` handler; List_Counter becomes an Expression; List_SortColumn becomes a `TableSort` local (the aggregate's dynamic sort) and an `OnSort` handler (On Sort and the Sort Attribute stay one Todo: the spec has no key for them); List_Navigation_ResetStartIndex is `StartIndex = 0`; a refresh of a Preparation aggregate is a refresh of the screen aggregate; an Empty Message is an If on `.Empty`. Also: a form on an aggregate's whole record binds to it (no local), an Input of several lines is a Text Area, a Link to an External URL is an `a` element (a button calls RedirectToURL), Input_FocusFirstInvalid is OutSystems UI FocusFirstInvalidInput, and the default Traditional table and record styles are dropped quietly. Traditional Web Sample: 19 -> 12 and 40 -> 15 Todo items; NoLockIn: 58 -> 36, 8 -> 11 of 25 fully translated.

- **Block Notify, JavaScript and Preparation redirects are translated.** A block that calls Notify gets a `Notify` event (input `Message`) fired by `triggerEvent`; each instance's On Notify handler (now in `oml export` as `events.Notify`) is its handler, and `NotifyGetMessage()` there is the input `Message`. A screen's or block's JavaScript becomes `scripts/<Name>Script.js`, a script of the new module that the element requires (a Todo only when it uses jQuery or osjs). A Preparation that redirects to an External URL is lifted (RedirectToURL), and `AddFaviconTag` is dropped. Traditional Web Sample: 12 -> 8 and 15 -> 11 Todo items, 9 and 6 of 14 fully translated; NoLockIn: 36 -> 31.

- **Server calls in a row become one server action.** In a translated screen action, two or more consecutive calls of server actions (each reached only from the one before) become one server action `<Screen>_<Action>` in `4-screens.json`: one request and one transaction, as in Traditional. Its inputs are the screen and action variables the calls read, its outputs the call outputs that later nodes read (`<Node>_<Output>`). It starts with the screen's access check: `NotRegisteredException` without a signed-in user, the new user exception `AccessDenied` without one of the screen's roles. A run that reads a widget, an aggregate or a client variable stays as it is.

- **Session variables that server logic reads are migrated.** Reactive has no session variables. A basic, harmless session variable that copied server actions read (and do not write) becomes a client variable; `2-source.json` gives each of those actions an input with the variable's default, rewrites `Session.<Name>` to it, and makes every copied caller pass it on; translated screens pass `Client.<Name>`. A timer or process passes nothing, so the default applies, as the session variable's default did. Written, sensitive and record variables stay manual.
- **`rewrite` edit.** `{ "op": "rewrite", "element", "from", "to" }` replaces an identifier path in every expression under an element; string literals and other paths stay.

- **A server store for the other session variables.** A session variable that copied server logic uses but that cannot live in the browser (written there, a sensitive name, a record or list) is kept on the server: `2-source.json` creates the entity `SessionValue` (one row per variable, session key and user; the value as JSON), a structure `SessionBox_<Name>` and the actions `GetSession_<Name>` and `SetSession_<Name>` in the working copy, and the copy brings them along. Each copied action that uses one gets the input `SessionKey` and a local, loaded after Start and saved after each Assign that writes it; copied callers pass the key on; screens pass `Client.SessionKey`, which `4-screens.json` makes once per browser at application start. Merged server calls take client variables as inputs now, so such a screen action is still one request. Checked end to end: all four plan steps apply with 0 errors.

- **Static entity reads, stored session variables in screens, layouts, images and template clashes.** `Get<Static>(Entities.X.Rec).X.Attr` in a screen becomes the record's value; with another id it becomes a client function `Get<Static><Attr>(Id)`, a Switch over the static records (no server call). A screen that reads a stored session variable gets the data action `SessionValues` (the key comes from `Client.SessionKey` at initialize) and writes it with `SetSession_<Name>`; record and sensitive variables used only by screens go to the store too. Blocks that the translated screens no longer reach (the old layout and its parts, the RichWidgets list blocks) are not built, nor a block named like the template's layout; a screen with widgets next to its layout keeps them. Images the screens show are copied with the logic. Site properties the template has already (TenantId, TenantName) are not copied, and any other name clash with the template is the first note. NoLockIn: 31 -> 7 Todo items (11 elements to build instead of 25).

- **Every event of the model can be set by spec.** Widgets: `events` on any Reactive widget other than a BlockInstance sets its JavaScript events (`{ "onblur": "<action>", "onkeyup": { "action", "args" } }`); `onSort` gives its handler `ClickedColumn`, and a HeaderCell takes `source` and `sortAttribute`, so a table sorts by its header without Service Studio; `onScrollEnding` on a List; the object form of an event names a screen action too. Exposed REST APIs: `onRequest` and `onResponse`. Processes: `onProcessStart`, `onActivityOpen`, `onActivityStart`, `onActivityReady`, `onActivityClose`, `onActivitySkip`; nodes `onOpen`, `onReady`, `onStart`, `onClose`, `onSkip`; `launchOn`, `closeOn` and `startOn` take Create or Update; wait, conditionalStart and executeProcess nodes. Checked against Service Studio's own list of event properties (OutSystems.Model.V1 and the widget, REST and SOAP plugins). Not by spec: SOAP callbacks (consumed SOAP APIs need their WSDL in Service Studio) and a Traditional theme's exception handler. `oml migrate` uses the header sort: a translated RichWidgets sort column is a sortable header cell, and the table's On Sort is its handler.

- **Long Advanced SQL can be read in full.** `oml describe` cuts a statement at 200 characters in its one-line view and now says so: `[cut: N characters; all of it: oml describe <module.oml> <path> --sql]`. `describe --sql` prints the whole statement of a SQL node, or of every SQL node in an action, screen or block, as plain text; `--sql --out <file.sql>` writes it to a UTF-8 file to read in parts, for statements too long for an agent's tool output.

- **Process flows can be changed, not only created.** `insertNodes` with a process as `action` puts new nodes between `after` and where it went (a Decision branch with `connector` true or false); `replaceNode` rebuilds a process node in place (same kind and name: updated, for example another action; another kind: a new node takes its connectors); `delete` of a process node joins the node before it to the node after it (a Decision with two exits is refused); the new `connect` edit sets where a node goes next; and listing an existing process again in `processes` adds the nodes it lacks, updates the listed ones and connects them as listed. What Service Studio generates inside a process node (its Close or Start activity action) goes with the node.

- **Parallel process branches, child processes, timer wake, entity labels.** A process node's `next` (and `connect`'s `to`) may list several nodes: from Start or any activity, branches run at the same time and may join again or end on their own; `insertNodes` after such a node takes `branch`. `connect` addresses `Start` and `End` by path. Execute Process nodes name their child process (`process`) and pass `args`; the name lookup now finds processes and timers, and `Wake<Timer>` can be called. Entities take `label` and `labelPlural`. Re-applying a process with named End nodes reuses them.

- **External Sites.** `externalSites` creates a UI flow's External Site in Reactive and Traditional Web modules (name, URL, inputs as its query string, description, Is Frequent Destination); listed again, it is updated. A Link, Button or destination node navigates to it by name, with its inputs as `args`, as to a screen.

- **References without the producer file.** A reference entry with `module` copies the reference that another module already has to that module or extension, the way Service Studio's copy and paste does: no producer `.oml`, no `.xif`, and platform extensions (Text, BinaryData, HTTPRequestHandler, ...) work too, so they no longer need Manage Dependencies. The reference keeps the producer's own keys. Data and actions only; Service Studio's IP protection allows it between modules of the same environment.

- **Traditional Web emails, Ajax Refresh, process emails and comments, UI flow comments and entries, module settings.** `emails` builds Traditional Web emails too, with a `preparation` flow where `attachFile` adds attachments. `ajaxRefresh` refreshes a named widget or block instance from a Traditional screen action. Traditional processes take `sendEmail` nodes, and every process takes `comment` nodes. `uiFlows` adds a UI flow's comments and, in Traditional Web, its entries. `module` takes cookies, cache, jQuery version, default transition, rendering mode, request timeout, web services namespace and the validation and upgrade messages; a wrong value name lists the right ones. The model's message now shows when a node cannot go where it was put.

- **Traditional Image, List Box, Label, Editable Table and Upload; Reactive email attachments; localized images; test cases; entity diagrams.** The five Traditional widgets without a public model type are made with Service Studio's own classes, and the elements they name (an image, a list box's attributes) are picked from the values the properties panel offers. `sendEmail` takes `attachments` in Reactive (a `List of Attachment`; the type `Attachment` now resolves). Traditional `images` take `localized`, an image per locale. `tests` builds Service Studio's test cases (flow, setup, tear down, `assert` nodes), and `entityDiagrams` builds entity diagrams; both show in `tree` and `describe`. Multi-stage aggregates were checked and left out: Service Studio has no way to make one.

- **Project configuration: `.oml/oml-config.json`, which agents must follow.** The project profile moved from `.oml/config.json` (still read; `oml config init` renames it, and the next `oml config set` writes the new name). `autoApprove.*` says which steps agents run without asking: `apply` (on by default), `install` (still after `oml validate` shows zero errors), `publish`, `references` and `dataDeletion`; they replace the locked `ask.install`, `ask.publish` and `ask.dataDeletion`. `commands.*` turns oml commands off for a project (`install`, `publish`, `references`, `pull`, `studio`, `migrate`): oml refuses them and names the setting. `apply.autoLayout` off keeps the layout of flows that already exist. `migrate.serverStore`, `migrate.mergeServerCalls` and `migrate.copyExposed` choose what `oml migrate plan` does. The profile, the skill and AGENTS.md tell agents to follow every line.

- **`oml browser` (was `oml qa`, which still works).** The agent's browser and computer use for a published app, with no QA wording left in commands, docs, skill or dashboard: browser scripts, `browser/` folders (`oml create`, `oml test scenarios`), `checks.browser` (`checks.qa` is still read), `$env:APP_PASSWORD`. New: `look <url> <widget>` explains why an element looks as it does (screen > blocks > widget path, box, computed values, the CSS rule that wins each property and what it beats, inherited values, what hides or covers it; `--state hover|focus|...`, `--theme dark`, an element `--screenshot`); `sweep <url>` checks each width of `ui.targets` (overflow and the elements causing it, widgets shown or hidden per width); `page --snapshot` and `diff <before> <after|url>` describe what changed after a publish as text; `page` adds `a11y` (unnamed controls and images, heading levels, from the browser's accessibility tree) and `slowCalls` (server calls of a second or more).

- **Golden rules for agents (`oml doc golden-rules`, also in SKILL.md and AGENTS.md).** 1: UI is previewed first in the running app (the agent's browser dev tools, or the new `oml browser try <url> --css --html <target>=<file> --append --js --screenshot`, which injects the plan into the live page and saves nothing) and built only after the user's yes, with no AI slop (the app's theme and OutSystems UI patterns, no generic decoration, real words, every state). 2: everything is optimized, maintainable and built to scale (fetch only what is shown, no queries or server calls in loops, slow work in timers, the right layer, `oml check --diff` before reporting). `checks.uiPreview` in `.oml/oml-config.json` turns the preview off.

- **`oml migrate check <old.oml> <new.oml>`: is the new module a correct copy?** Beyond the names `migrate status` compares: the new module's validation, every server and service action in both keeps its inputs and outputs with their types (a module-qualified type is the same type; a new input warns), every screen in both keeps its inputs, a screen that lets in someone the old one did not (Anonymous added, Registered where only custom roles were, a new custom role) fails while narrower access warns, blocks keep their inputs, and the `TODO migrate` stubs left are counted per screen and block. Exit 1 on a failed check; the plan's `next` ends with it.

- **`oml migrate` closes gaps found by comparing it with Service Studio's own converter.** Site properties and role checks a screen reads (`Site.X`, `Check<Role>Role()` for the current user) become outputs of the screen's data action `ServerValues`, since Reactive client expressions cannot read them; screen aggregates and merged server actions keep reading them on the server, and a site property whose name says it is secret is a Todo, not sent to the browser. Radio Buttons of one variable become a Radio Group, with the text after each button as its content. A Combo Box's empty entry becomes the Dropdown's `emptyValue`. A Download node in a screen action is a client Download node. An email whose Preparation loads no data is translated into the spec's `emails` key (the doc said it was; the code left every email on the worklist). Calls that would be built but do nothing in a client action are now Todo lines instead of silent: unmapped Traditional UI library actions (`RichWidgets.Popup_Editor_Close`), page-only System actions (`RunJavaScript`, `AddJavaScriptTag`, `CommitTransaction`, ...) and a site property set in a screen action.

- **`oml migrate`: a Preparation with SQL or server calls becomes the data action `Preparation`.** It runs on the server in one request, in the Traditional order, as Service Studio's converter keeps it on the server. The aggregates the logic reads (or that read a node's output) go in; the others stay screen aggregates, and one whose filter reads a local the logic sets is fetched on demand after it. A local or input the logic assigns is an output `<Name>Value` that starts from the local and is copied back in `onAfterFetch`. What the screen reads of a node is an output: `<Query>List` (a List of the query's one entity or structure; `List.Current.<Entity>.X` becomes `List.Current.X`), `<Query>Count`, `<Node>_<Output>` of a server call. Logic Lift cannot prove (two aggregates read, an assignment a filter depends on, SQL) now takes this route too instead of a Todo; a Preparation that navigates, reads the browser (session variables, widgets) or returns records of several entities is still a Todo, with both reasons.
- **`oml migrate`: an image the template has already is renamed, not refused.** Before, an image of the old module that a translated widget or the theme shows and that the template also has (a `Logo` of both) made the copy in `3-new-module.json` refuse. Now `2-source.json` renames it in the working copy to `<Image>_<OldModule>` (a `rename` edit; the file is made when there was none, and the copy then comes from the working copy), it is copied under that name, and the translated widgets, style sheets and the carried theme (`url(img/<Image>.png)`) use it. The template's image stays. Checked on TraditionalWebSample with the OUIAI template: both `Logo` images are in the new module and a screen that shows the renamed one applies with 0 errors.
- **`oml migrate`: the old theme's CSS that still applies is carried.** Before, theme sheets were only written to `css/` to port by hand. Now `4-screens.json` creates a theme named after the old default theme (renamed when the template has one of that name), based on the template's default theme so the template's styles stay, and makes it the default theme. It holds the CSS of the old default theme and the module's own themes it is based on: `:root` (the theme editor's CSS variables, which OutSystems UI reads too), `@font-face`, `@import`, `@keyframes`, and each selector whose classes are all classes the translated widgets carry (they keep their Traditional style classes, so those rules keep their look), also inside `@media`. Selectors of whole elements (`body`, `table`, `input`), with an id or with a class no translated widget has are left out, and `css/README.md` lists them to port. An image the CSS shows (`url(img/X.png)`, also `/img/`) is copied with the logic in `3-new-module.json`; a rule with an image the module does not have is left out. Without `--template` nothing is carried (a note says to plan with one). NoLockIn (`Black` > `ContactManager`) and TraditionalWebSample apply with 0 errors.
- **`oml migrate`: blocks of a producer migrated earlier.** Before, an instance of a web block of another Traditional module was a Todo box. Now, when that producer was migrated to Reactive and its new module is under `--in`, the instance becomes an instance of the same block there (`Prod.InfoCard` for `ProdWeb.InfoCard`), with its arguments, placeholders and a Notify handler on the block's Notify event; an argument the block has no input for is a Todo. `3-new-module.json` references those blocks from the Reactive module's file, and a note says it must be published first. The Reactive module is the one Reactive module under `--in` whose public blocks include every block used, or the one the new option `--migrated <Old>=<New>` names (several that fit: a note asks for it; a block the named module lacks stays a Todo). UI libraries keep their map. `oml inspect` lists a block's `events`.
- **`oml migrate`: the Assigns and Ifs between server calls go into the merged server action.** Before, an Assign or an If between two server calls (or queries) split them into two requests. Now the merged server action `<Screen>_<Action>` takes the part of the flow with one way in and one way out: server calls, queries, and the Assigns, Ifs and Switches between them, with their connectors, as Service Studio's converter keeps a Traditional action's server logic in one place. A variable of the action or the screen that an Assign there writes is an input copied into the output `<Var>Value` (it keeps its value on a branch that does not assign it), and the client action copies it back after the call (`<Action>OnServerValues`). Logic after the last server node stays in the client action. A node that reads a widget, the screen's data or a client variable without a known type ends the run. A screen action's outputs can now be read and assigned in a merged run too.
- **`oml migrate`: an aggregate or SQL query in a screen action goes into a server action.** Before, the whole action became a `TODO migrate` stub. Now the query joins the server calls next to it in the merged server action `<Screen>_<Action>` (one request, with the screen's access check), even when it is alone, as Service Studio's converter extracts it. Its inputs are the variables it reads (a client variable as an input of its name, an output of an earlier call as `<Node>_<Output>`); later nodes read `<Action>OnServer.<Query>_List` (a List of the query's one entity or structure, so `List.Current.<Entity>.X` becomes `.Current.X`) and `<Query>_Count`. A query that reads a widget or the screen's data, or whose records of several entities a later node reads, still makes a stub, and the Todo says why.
- **`oml migrate`: a server function a screen calls in the browser is copied as a client function of the same name.** A Reactive screen cannot call a server function (`ExpressionUnknownFunction`), so the plan copies each one the translated screens call, with its inputs, outputs, locals and flow, into `clientActions` of 4-screens.json, together with the functions it calls; the expressions stay as they are. Calls in aggregate filters and other server-side logic are left alone. A function with a query, a server action call, `Site.X`, `Session.X` or a role check is not copied (Service Studio's converter puts a mock body there, which returns wrong values silently): each screen that calls it gets a Todo with the reason. In NoLockIn, `Menu_GetStyle` of the menu block is copied and applies with 0 errors.
- **`oml export` reads server actions**: `function`, `public`, inputs, locals, outputs and the flow in the spec's shape. **`oml inspect`** marks a server, service or client action that is a function with `function: true`.
- **`oml migrate`: a UI flow's OnException action is translated into `onException` of 4-screens.json.** Before, it was only listed as "not covered". Its nodes go through the screen-action translation, as Service Studio's converter clones them: exception handlers keep Log Error (Abort Transaction goes: a client action has no transaction), destinations stay, `Feedback_Message` becomes a message node, server calls merge into one server action. A flow whose template counterpart already has an OnException keeps the template's (Reactive templates handle sign-in and errors there), and one that navigates to a screen the new module will not have is left out; each gets a note that says what the old handler did. In NoLockIn, `Common/OnException` is translated without a template and noted with the OUIAI template; the translated handler applies with 0 errors.
- **`onException` in a spec takes an array** (one OnException action per UI flow), **`oml export` reads OnException actions** (`uiFlow`, locals, flow), and **`oml inspect` lists `uiFlows`** with each flow's OnException.

#### Fixed

- Dashboard: each page's description under its title and on the Home links showed "undefined".
- **A new Traditional Web screen shows its widgets.** Service Studio gives a new Traditional screen the module's default layout (LayoutTopMenu: header, menu, login). `oml apply` put a spec's `widgets` beside that layout, where the page shows nothing but the header; they now go into its MainContent (and `placeholders`/`title` into its other placeholders), as when you drop widgets on the screen in Service Studio. Found publishing a test screen to a Personal Environment.
- **`oml browser`: `open` with a bare screen name works for Traditional Web.** A Traditional screen's address ends in `.aspx`; a name that gets a 404 is opened again as `<name>.aspx`, with a note.
- **`oml browser`: `text:` targets also match plain shown text**, such as an expression or a message, not only buttons, links and labels. A handoff's `until: { visible: "text:..." }` on such text waited until its timeout.
- **`oml browser` picks a browser whose DevTools are allowed.** With Edge's RemoteDebuggingAllowed = 0 policy and Chrome allowed, oml used Edge with UI Automation (no network or JavaScript checks); it now uses Chrome with DevTools. Edge stays first when both are allowed.
- **ListFilter, ListIndexOf, ListAny, ListAll and ListSort confirmed on a server** (oml#257): a Traditional screen with all five, written with `<List>.Current.X`, was published to a Personal Environment and returned the right rows, order, result and position.
- **`OML_LOG=0` also stops `oml memory` from reading a usage log.** Recall, `list`, `doctor` and `dream` read the person's default log even with logging off, so recall could rank by lines that other projects and agents were still writing, and record ids of other projects counted as use of this store's records. `tests/memory-check.ps1` failed now and then on that ("a cut index is rebuilt silently"). It also sets `OML_LOG=0` itself now. `oml learn` still reads the default file.
- `oml migrate plan` with a template: TraditionalWebSample's `4-screens.json` failed with 41 errors and 12 problems. Screens and blocks the template has (Login, InvalidPermissions, ApplicationTitle, Menu, LayoutSideMenu) are no longer built, and navigations to them drop arguments the template's screen lacks; old layout placeholders that the template's layout lacks and that hold only its parts (ApplicationTitle, Menu, LoginInfo for UserInfo) are left out instead of moved into MainContent, so those blocks are not built either. An External URL Destination goes to the External Site `RedirectToURL` (it was an execute that apply refused). `GetExceptionURL()` and `GetPersonalAreaName()` become `""` with a Todo; `GetUser(GetUserId()).User.X` is read by `ServerValues`. The UI library map translates values (AlignCenter `Orientation` to `IsHorizontal` True or False, likewise CardSectioned, Counter, Wizard), fills IconBadge's mandatory `Number` with 0 and makes `Date_PrettyFormat`/`DateTime_PrettyFormat` `DateToText`/`DateTimeToText` with a Todo. A copy whose only elements were the template's site properties is left out of `3-new-module.json`. A query source of another module's entity (`TraditionalWebSample_CS.Article` in the export) is written by its plain name, so apply names the source `Article` as the expressions read it (a qualified source keeps oml's `Module_Entity` name). What is left is the person's Manage Dependencies step (TraditionalWebSample_CS for `Article`).
- `oml export` named unnamed flow nodes (If1, Destination2, ...) in the model's hash order, which changes between runs, so two `oml migrate plan` runs on the same module gave `4-screens.json` files with swapped names; unnamed nodes are now numbered in the order the flow lists them (from Start, an If's true branch before its false one). `oml describe` lists a flow's comments, and `describe --css --all` its sheets (themes first, then by element), in the same order on every run, so `screens/*.txt` and `css/README.md` of a plan no longer change either.
- Re-applying a process whose Decision goes to two named End nodes swapped the Ends and failed ("Cannot change the target node to End"); each End is now found from the node that goes to it.

- **`oml migrate plan` wrote Traditional Style Classes and inline styles unquoted**, so every translated style was an invalid expression in Reactive; they are text in quotes now. `oml export` no longer notes "header and row could not be told apart" for every table cell, and an Ajax Refresh no longer counts its next node as a target.
- **`oml export` noted unreadable properties that its typed readers had read** (Visible on Form content).
- **`oml export` named an Image only `Web`** and noted "header and row could not be told apart" on plain HTML tables; it now names the Image and keeps that note for Table Records.
- **`oml migrate plan` wrote a second, broken repoint edit** for every entity write (on the call's connector), so `2-source.json` always failed. The migrate self-test also passes on Windows now.
- **`confirmationMessage` on a Traditional Web Button or Link was refused** ("no settable 'confirmationMessage'"): Traditional keeps it on the On Click event. `apply` writes it there and `describe` reads it from there.
- **`oml inspect` left a UI flow's exception action out of `otherContent`**: it is a property of the flow, not one of its nodes.
- **`oml --help` did not name `oml skill`.**
- **`ListFilter`, `ListIndexOf`, `ListAny`, `ListAll` and `ListSort` written with `<List>.Current` read the wrong rows at run time.** Their Condition (By for ListSort) is a lambda over each element: Service Studio writes `ThreadId = Id` (`Value` for a list of a basic type), while `Mails.Current.ThreadId` reads the outer list's current row (`getCurrent(callContext.iterationContext)` in the JavaScript), so a filter returned neighbours of the right rows or nothing. `apply` now drops `<List>.Current.` when it names the node's own list argument, makes a bare `<List>.Current` into `Value`, and sets the list argument before the condition. Another list's `Current` stays as written.

#### Removed

- **The last traces of `oml preview`.** The project profile no longer skips `checks.preview` and `checks.livePreview` silently: an old config file that still has them gets the usual "unknown setting (ignored)" note. Search no longer maps "preview a screen" to the UI checklist. The test fixture `tests/preview.json` is now `tests/ui-sample.json`, and the evolve tests use `oml qa` as their sample command.

### Prepared as 1.22.0 (never released on its own)

Less waiting and fewer questions: a project profile, a project that is ready after one command, and hooks that work in GitHub Copilot.

#### Added

- **Project profile** (`.oml/config.json`, `oml config`). A person turns parts of the work on or off: screen sizes (`ui.targets`), themes (`ui.themes`), RTL, accessibility, translations, the checks (`checks.qa`, `review`, `uiChecklist`, `bestPractices`, `testScenarios`, `testData`), the questions (`ask.testing`, `testScenarios`, `devUrl`, `producerChoice`), the fast lane for small CSS and text changes (`lane.fast`), the browser (`browser`: `oml` or `agent`), `app.devUrl`, memory, the docs library, the map and the hook guards. `oml config` prints the lines an agent follows, `oml config show` explains every setting, `oml config set <key> <value>` changes one, `oml config init` writes the defaults. Asking before install, publish and data deletion, and the `.oml` write guard, cannot be turned off.
- **Session-start hook.** `oml hooks install` adds `oml hooks session`: an agent starts with the project profile as context, at no command and no turn.
- **Browser guard.** With `browser` set to `agent`, the pre-tool hook refuses a shell command that starts Edge, Chrome or Firefox or opens a URL, and names the agent's built-in browser. `oml qa` is allowed.
- **`oml qa` follows the profile.** A `--width` or `--theme` the project does not support is refused with the reason (`--no-profile` skips it once).
- **A check that is off is refused.** With `checks.qa` or `checks.testScenarios` off, `oml qa page|run|record` and `oml test scenarios` exit 2 and name the setting and the file. `--no-profile` runs one once. A step inside `oml batch` is not checked.
- **MCP server addresses in the profile.** `outsystems.mcpServer` is Service Studio's MCP server (this computer only): `oml pull`, `publish`, `references`, `studio` and `doctor` use it, and so does the new `OML_STUDIO_URL` variable. `outsystems.odcMcpServer` is the ODC tenant's server, for agents.
- **`oml create` makes the project ready.** It also writes `.oml/config.json`, downloads the OutSystems docs (once per machine; `--no-library`), runs the setup check (`--no-doctor`), and prints `ready`: one row per step with its status and the command that repeats a step that did not finish.

#### Removed

- **`oml preview`**, both the offline form and `--live`, is gone, and so is the dashboard Previews page. Agents can look at the running app themselves: after the user installs and publishes to DEV, run `oml qa page <screen url> --screenshot <Screen>.png` (or use the agent's own browser when the profile says `browser agent`). Before a publish there is no visual check; the agent reports "pending visual check".
- **`oml qa restyle`**, which only `oml preview --live` used and which was never documented, is gone.
- **`checks.preview` and `checks.livePreview`** are no longer settings. A config file that still has them is read without a complaint and the two keys are ignored.

#### Fixed

- **Hooks in GitHub Copilot on Windows.** The hook command started with a quoted path. Copilot runs it in PowerShell, where that is a string, not a command: the hook failed and Copilot denied every tool call ("hook errored"). The path is now written with forward slashes and no quotes; a path with a space keeps its quotes and gets a `powershell` line. Run `oml hooks install` again in existing projects; `oml hooks status` says when a project needs it.
- **Reading part of a large reference** was refused in Copilot and VS Code, whose read tools have no `limit`. A `view_range` or a start and end line of at most 400 lines is accepted.
- **The `.oml` write guard** knows the edit tools of VS Code's Local sessions (`replace_string_in_file`, `create_file`, `insert_edit_into_file`, ...).

#### Changed

- `oml doc --search` and `oml spec --search` are about a third faster from the second call: the index of the built-in docs is saved next to the usage log (`search-index.bin`, rebuilt for each oml build; `OML_SEARCH_CACHE=0` turns it off). A damaged file is ignored. The library index gets a new format and rebuilds once.
- The launcher has one command table (`src/CommandTable.cs`) for dispatch, the `--timings` refusal and launcher help, so a new command is added in one place. The hidden `oml commands` prints it as JSON, and `oml commands --check` compares it with the usage text.
- The end-of-turn memory reminder follows `memory.reminder` and `memory.write` of the project profile.
- The pre-tool hook builds its shell patterns only for shell commands, and reads nothing for a tool it does not check.
- Skill: `AGENTS.md` no longer repeats the 11 rules and the Standard loop; it points to `skill/rules.md` and `skill/SKILL.md`, so there is one wording of each. The build-output `oml.exe` path is now `oml` from PATH. Existing projects: run `oml skill refresh`.
- Skill: the architect harness table moved to the new `oml doc harnesses` topic; `architect.md` keeps the fallback rule inline.
- Skill: bounded doubt statements ("0 findings does not mean the code is correct", "Every new warning is a real defect") now resolve explicitly: trust `saved: true` with no `newErrors`/`newWarnings` as done; report remaining warnings with a one-line reason each. The UI checklist names the "pending visual check" escape for a publish-gated screenshot.
- Skill: the Standard loop in `SKILL.md` carries the 4-to-8-call turn budget (was only in `AGENTS.md`).
- `skill/reference/odc.md` no longer points to a nonexistent "section 2"; it names rule 10 of `skill/rules.md`.
- New doc topic `harnesses`: how to start a worker per harness, with what is verified.
- Dashboard: one "Work with agents" page (prompt builder, ready prompts, change walkthrough); the docs, cookbook and rules pages and the Ctrl+K docs search are gone.

## 1.21.1

Found while building the OUIAI and MCP modules on the OUI library.

### Added
- `oml studio tabs`, `oml studio focus` and `oml studio close <Module>`, on the Service Studio window that has module tabs. `close` finds the tab by its exact label, refuses an unsaved tab (`* `), and checks through the open modules that only that module closed. `oml publish <file> --close` closes the tab when the file cannot be pushed as texts.
- `oml publish <file>` after a push: the open copy is written over the file, with a backup, so the next cycle starts from the server's version. A file older than the open module is refused with the steps to get the current one, instead of the server's "concurrent publication".
- `oml publish` lists in `consumers` the modules to republish after a theme or script change.
- Variables can use a consumed REST API's structures: plain name, or `Client.Structure`.
- Structure attributes: `jsonName` (Name in JSON) and `sendDefault` (Send Default Value, on the REST copy).
- `restServices[].authentication` (none, basic, custom), `internalAccessOnly` and `onAuthentication`; apply warns about a new exposed API without authentication. `restClients[].onBeforeRequest` and `onAfterResponse` flows. `locals` on exposed REST methods.
- `references` takes a `.xif` producer, and `extension` copies a non-platform extension's reference from another `.oml`. A platform extension still needs Manage Dependencies once: its key is reserved.
- Entities: `multiTenant`, `exposeProcessEvents`, attribute `label`. A new static entity's `Id` can be Long Integer or Text. `layoutArgs` on a screen sets the layout block's inputs.

### Changed
- `replaceNode` on a node of the same kind and name updates it where it is and keeps its key, so what reads its outputs stays valid. Every applied edit is listed in `changed`.
- `next: "End"` means the End reached from that place (main path or handler). `insertNodes` with `ifMissing` ignores End nodes, whose names the model does not store.
- `oml describe` shows a Delete or Ignore delete rule and a Name in JSON.
- `oml spec check` flags `AllExceptions.` in a handler's path and names `<Handler>.ExceptionMessage`.
- The `ExpressionUnknownFunction` hint names the closest built-ins and says `GenerateGuid()` does not exist.

### Fixed
- `replaceNode`, `delete` and `insertNodes` work in a flow with a Switch (Otherwise and condition connectors).
- A `deleteRule` on a non-reference attribute, or with an unknown value, is a problem naming the attribute. It was ignored or crashed the apply.
- `Id` given for a new static entity was ignored.
- A listed existing Script is no longer reported as changed on every apply. `module.defaultTheme` can name a theme of the same spec. A refused `copy` between infrastructures says why and names the two ways that work.

### Docs
- JSON Serialize and Deserialize node keys; theme and script changes reach consumers only when they are republished; do not use `open_application` for a running Service Studio.

## 1.21.0

Found while building the full OUI component library (181 blocks, 16 screens) with oml and publishing it cycle after cycle.

### Added
- `oml publish <file>` while the module is open in Service Studio: when the file differs from the open copy only in theme style sheets and script code, oml sets those texts in the open module through an edit session (`applyModelApiCode`, `omlMerge`), checks them, and publishes. No manual close. Any other difference is refused with nothing changed and the differences named.
- `replaceNode` edit: builds one flow node again from a node spec in the same place (an Assign's values, a call's arguments), where `set` cannot reach.
- `insertNodes` takes `"ifMissing": true`: a patch that runs on every sync inserts its nodes once.
- `oml skill refresh [--dir <project>]` updates a project's `skill/` and `AGENTS.md` to this oml (the project's own files stay). `oml create` stamps `skill/.oml-version`; `oml doctor` warns when a project's copy is older.
- `oml qa page <url> --style-conflicts <class prefix>`: for elements with that class prefix, the CSS properties your style sheets set where an OutSystems UI rule wins, with both selectors (needs DevTools).
- `oml spec check` flags a flow node named Start or End, `id` in a widget's `attributes`, and an index on a reference attribute alone (InvalidEntityIndex_DupIndexes).
- A type written `Customer List` (as Service Studio shows it) means `List of Customer`.
- An unnamed Refresh Data node answers to the path `refresh <DataSource>`, as `describe` prints it.

### Changed
- `replaceWidgets` and `replaceNode` keep the existing widgets or node when the spec builds the same thing (kinds, names, properties, expressions): the module keeps their keys, `existing` lists them as "already as in the spec", and `review` shows only real changes. A library synced every cycle no longer re-creates every widget.
- A theme `styleSheet` copied from `describe --css` may start with Theme Editor's part: apply drops it there, so it is never there twice. A style sheet or script that differs only in line endings is not a change.
- A listed existing Script gets the spec's code when it differs, and `changed` says so (it was kept silently).
- A listed existing flow whose nodes match by name is also compared by expression (Assign values, If conditions): a difference is a problem naming the node, not a silent skip.
- `oml publish <file>`: a file Service Studio is still loading answers "busy"; publish tries again for up to 2 minutes. When Service Studio skipped the upload, `warning` says nothing new was deployed.
- `oml preview` runs OnInitialize as far as it can compute it: Assign nodes (also record fields), ListAppend and ListClear, JSON Deserialize of a known text, If with a known condition, counted loops, For Each over a known list, and the screen's own client actions it calls. A List bound to a list filled this way shows one row per item with `.Current` set (a calendar block shows its 42 day cells), instead of 3 template rows.
- `oml preview`: `matchMedia('(prefers-color-scheme: ...)')` answers with `--theme`, so theme scripts keep the asked theme; Font Awesome icons show as a small box with their first letter.

### Fixed
- A listed existing flow was compared before the spec's edits ran, so a flow an `insertNodes` brought in line still blocked the save.
- `set` can change a widget's HTML `attributes` (a placeholder block cannot use `replaceWidgets`).
- `replaceWidgets` no longer refuses the OnSort handler and ClickedColumn parameter Service Studio adds to every table on save.
- New warnings at apply, each with the fix: a Button or Link without children (the app shows "Button" or "link"), CSS custom properties in a Reactive `style` attribute (Reactive drops them), module JavaScript in a Reactive or Mobile module (it never runs). `visible` on a Reactive Expression warns, and on a BlockInstance is refused, each with the fix (wrap it in a Container).
- A `replaceWidgets` refused because screens fill the block's Placeholders now says so and names the way around.
- Refusals that name the fix: an HTML Element with an SVG tag or `dialog` (refused at apply with the CSS mask or popover alternative, not at validation as "not a valid HTML tag"); `variable` on an Upload (use `fileContent` and `fileName`); an input change on a public Reactive block (if nothing uses it yet, `oml map uses <Block>`, apply the library to the module from before it).

### Docs
- Widgets whose keys are easy to get wrong: Upload (`fileContent`, `fileName`), Button and Link children, HTML Element tags (no `svg` or `dialog`: CSS masks and popovers instead), Dropdown over a record list, CSS variables in `style`.
- UI checklist: List items are direct children; CSS variables; restyling OutSystems UI widgets. Polling blocks without the lifecycle warning. Generate specs with a script file, not an inline heredoc. Rule 4 while a new library is in development.

## 1.20.0

Found while building a component library (23 blocks and a showcase screen) with oml.

### Added
- Widget `attributes` in specs: HTML attributes (Service Studio's Attributes list) such as `aria-label`, `role` or a computed `style`, each value an expression. A component library needs them for accessibility and for values such as a progress width.
- `description` on screens and blocks in specs. `oml check` already reported public blocks without one.
- `oml describe` prints input default values (`Size: Text = "md"`) and the icon of an Icon widget (`icon=check`).

### Fixed
- `oml preview` evaluates much more of a screen as it first renders: `If(condition, a, b)`, `and`, `or`, number comparisons, input type defaults (False, 0, empty text) and local variable defaults. Style Classes use the classes the expression gives, not every quoted class in it; a widget whose Visible evaluates to False is not shown; a Button whose Enabled evaluates to False is disabled. Before, a button block with `If(IsLoading, " is-loading", "")` showed every button as loading.
- `oml preview`: its own base styles for buttons, links, inputs and tables (also in dark mode) no longer override the module's CSS classes.
- `oml preview` cuts an expression it cannot compute to 40 characters, so it does not cover the layout.

### Docs
- A theme made with Theme Editor keeps its Theme Editor part: a spec's `styleSheet` replaces only the rest.

## 1.19.0

### Changed
- `oml describe` shows the whole picture, as Service Studio does. By default it prints the bodies of the actions an element calls (depth 1); `--depth 0` gives the old short output. A called action that is not printed says why and how to see it (`--depth 2`, or `--in` for a producer module). Data actions on a screen show their body.

### Added
- `oml describe` prints the code of JavaScript nodes (with their outputs and `[async]`), also for a JavaScript node, Script element or SQL node described on its own. It used to print only the node's name and inputs.
- `oml describe` prints message nodes (`message Error: <expression>`), exception handler options (`[keep transaction]`, `[no log]`), flow comments, and for widgets: Style Classes, inline style, HTML tag, attributes, input type, prompt, mandatory, enabled, default button, confirmation message, image and On Change.

### Fixed
- `oml describe` no longer prints empty block slots (`CustomPlaceholderWidget content` lines), keeps expressions typed over several lines on one line, and prints up to 500 widget lines instead of 80. Very long arguments (over 500 characters) are cut.

## 1.18.1

### Fixed
- `oml doc --search --library` read each OutSystems docs page's front matter (summary, tags) as a section of its own, titled with the file path. Its sections then lacked the page's title, and the summary was not on the page. The page title now reaches every section, and the summary is part of the page entry. The saved library index is rebuilt once.

### Changed
- Library search in everyday words: the glossary's concept links count more for the library (weight 0.5, oml's own docs keep 0.2), and the glossary knows more everyday phrasings (each environment, only managers, many rows, no internet, when the screen opens, approvals, caching). On 12 questions in everyday words the right page now ranks higher (MRR 0.35 to 0.44, and 0.38 to 0.57 on a second set). A third set, mostly in OutSystems words, stayed at 0.67. zg 0.3.0 scored 0.32 to 0.52 on the same three sets.

## 1.18.0

### Added
- `oml preview --live <url> <source.oml> <staged.oml>`: a style change in the real DEV page before it is published. It opens the page (with the login of a running `oml qa start`), swaps the changed style sheets of themes, screens and blocks for the new ones, and saves before and after screenshots. Changes it cannot show (widgets, data, logic, new elements) are listed under `needsPublish`, with the publish-and-check step: `oml qa page <url> --screenshot`.
- `oml describe <module.oml> --css --all`: every style sheet of a module.

### Changed
- The agent loop (AGENTS.md, SKILL.md, the UI checklist) checks UI work in the real app: `preview --live` for style sheets, `qa page` after a publish for the rest. The offline `oml preview` is only for a module with no running app yet.

## 1.17.0

### Added
- Memory reminder: `oml hooks install` also adds an end-of-turn hook (Stop for Claude Code, Copilot, Cursor and Codex; AfterAgent for Gemini CLI). When a session changed something or ran qa but saved nothing to the project memory, it asks the agent once to save what the next agent should know, or to say there is nothing. It never asks twice, stays quiet for sessions that only read, and needs a memory store. `OML_MEMORY_REMINDER=0` turns it off. Run `oml hooks install` again in existing projects; `oml hooks status` shows `memoryReminder`.
- `oml log summary --hours N`: only the last N hours, total seconds per command, and per session the seconds oml ran commands and the seconds between them (the agent thinking), so "was the agent slow, or oml?" has an answer.
- INSTRUCTION.md: "Check things yourself", the commands for checking the version, the setup, the guards, the timings, the memory and a staged module.

### Fixed
- A build from source reported 1.16.0 after 1.16.1 and 1.16.2; `release.ps1` now refuses a version that differs from `src/Directory.Build.props`.

## 1.16.2

### Fixed
- `oml map build` reused a file that was read only in part (one module of an `.oap` failed), so a later build with a fixed oml still missed that module. Such a file is now listed under `failed` as `<file>.oap!<Module>.oml`, kept in the map with what was read, and read again on the next build. Maps saved by older versions are read again once.

## 1.16.1

### Fixed
- `oml map build` skipped every Reactive module with a screen action that calls something (`The method or operation is not implemented.`): the model throws when asked for a screen action's outputs. Such modules are read again, and an element the model cannot describe no longer drops its whole module. `OML_DEBUG=1` adds the stack trace to a skipped file's reason, for bug reports.

## 1.16.0

### Added
- `oml map`: an application map of a whole project. `map build <project> --in <folders or .oap files>` reads every module once into `%LOCALAPPDATA%\oml-cli\maps\<project>` and later reads only the files that changed; the folder remembers its project (`.oml/map.json`). Queries run without Service Studio: `overview`, `uses <element>`, `impact <element>`, `data <Entity>`, `api <Api.Method>`, `list`. The lineage follows what Service Studio sees: argument expressions, assignments into saved records, aggregate and entity Get results, wrapper actions in other modules, and processes started on entity events, by `Launch<Process>` or by timers; `map api` shows the chain from one API to the next. The map also keeps each REST method's sample request and response, for mocks.
- `oml mock`: mock responses for consumed REST APIs from the application map, for mock servers such as Castlemock. Values the map links share one value per persona across the chain (GetClient's CustomerId selects GetCreditLines' answer for the same persona). Default personas `normal`, `empty`, `many`, `not-found`, `error`; `--personas <file>` for real test values. The shape follows the module's sample response, else the API's structures; output is deterministic, with a checklist per API (status, request values to match, file).
- `oml qa run --save <new.json>`: a passing run becomes a QA file to replay without an agent, with `maxMs` time limits (three times what each action took, at least 2 seconds) and screen and call checks where a step had none. `maxMs` in any step fails it when it takes longer. A failing run saves nothing; no file is overwritten.
- `oml test scenarios <source.oml> <staged.oml>`: what to test after a change, from the model. BDD Given/When/Then per new or changed public action (main path, If branches, Switch cases, raised and handled exceptions, empty mandatory inputs, entity writes) and QA scenarios per new or changed screen (one per path through each button's action, with its messages and screens), plus a runnable qa.json skeleton per screen. `<FILL>` marks the values and results for the user to give.
- `oml test data`: test data in a DEV database, BDD style. `test data module <producer.oml> --entity "<Entity>:Create=<A>,Delete=<B>[,Get=<C>][,Update=<D>][,CreateOrUpdate=<E>]"` writes the spec of a separate dev-only module that works only through the producer's wrapper actions and has no entity of its own, so a deleted test module leaves no table behind; a `TestDataKey` site property must match the `X-Test-Data-Key` header, and while it is empty every call is refused. `test data allow`, `create`, `update` (only records the run created), `check [--expect] [--absent]`, `cleanup` (record by record from the run file, newest first, each checked gone) and `status`. Agents call that API only through oml: the hook refuses curl, `Invoke-RestMethod` and WebFetch to an allowed test-data host.
- `oml create <project> [--in <folder|.oap|.oml>]`: the starting point of a project. A new folder with `modules/`, `staged/`, `specs/`, `qa/`, `mocks/` and `scenarios/`, the project memory, a copy of the skill with `AGENTS.md` and `CLAUDE.md`, the agent hooks, a `.gitignore` and a `PROJECT.md`; with `--in`, the modules are copied in and the application map is built under the project's name.
- `INSTRUCTION.md`: one page on working with any agent and oml; it ships in the release zip.

### Changed
- `oml hooks` covers more agents. `install` (default `--agent all`) writes `.claude\settings.local.json`, which Claude Code, GitHub Copilot (VS Code agent mode, the Copilot app and CLI, with any model) and Cursor read; `.codex\hooks.json` for Codex; and `.gemini\settings.json` (BeforeTool) for Gemini CLI. The check reads each agent's payload and tool names (StrReplace, write_file, replace, run_shell_command, Codex `apply_patch` patches, Copilot `toolName`/`toolArgs`) and prints a deny decision on stdout as well as exit 2. `status` and `remove` work per agent; `remove` deletes a file that held only oml's hook.
- Commands are renamed to say what they do: `census` -> `stats`, `meta` -> `header`, `expr` -> `expression`, `api` -> `model-types`, `widgets` -> `widget-types`, `setup` -> `explorer-menu`, `run` -> `batch`, `evolve` -> `learn`, `skills` -> `team-rules`, `library` -> `outsystems-docs`, `warn` -> `explain-warning`, `dif` -> `show-change`, `test scaffold` -> `test bdd`. Help, search, messages, docs and the dashboard use the new names. The old names keep working as hidden aliases (also in `oml batch` steps and in Explorer entries made earlier), with the same output; the usage log records the new name, and `oml learn` reads older log lines under the new names. JSON output fields are unchanged.

## 1.15.0

### Changed
- The usage log is on by default (was opt-in), because memory recall and `oml evolve` learn from it. It stays on your machine and keeps the same fields (no arguments, specs, tokens or folders). `OML_LOG=0` (or `off`, `false`) turns it off; `OML_LOG=<file>` writes elsewhere. At 20 MB the file moves to `usage.jsonl.1` (one older file kept). The test suite sets `OML_LOG=0`, and the Agent activity page explains how to turn the log back on.
- `oml doc --search` scores a command entry on its name and a curated word list only; the description in the usage line is shown as the snippet but no longer scored, so a new command cannot pull itself into unrelated queries through a word in its description.
- `oml`, `oml help` and `oml --help` print a short overview grouped by area (about 600 tokens) instead of every usage line. `oml help --all` prints every line, `oml <command> --help` is unchanged, and `oml --help` works without Service Studio.
- Test suite: `tests/regress.ps1 -Smoke` runs a quick tier (about 2 minutes instead of about 20) and prints its time; `release.ps1` still runs the full suite.
- Test suite: every check script works in its own fresh GUID-named subfolder of `-Tmp` and removes it in a `finally`, so a leftover or an interrupted run cannot break the next one. The shared helper `tests/lib.ps1` removes directory junctions and symlinks as links (never into their target); `dashboard-check.ps1` no longer fails on a stale `media\jump` junction.
- Test suite: `regress.ps1` rebuilds all fixture modules at the start and stops with a clear message if one is missing; checks that need a module fail with a plain "missing fixture" message instead of an apply error.

### Fixed
- oml never prints a .NET stack trace: a failure that no command handled is caught at the top and printed as `{"error", "hint"}` (exit 2 for a path or argument problem, 1 otherwise).
- `oml new` into a folder that does not exist says so (exit 2) instead of crashing in Service Studio's save.
- `oml meta` on a file that is not a module (not even a ZIP) is refused instead of reporting an "older ZIP module".
- The usage log (`OML_LOG`) adds `"crash": "<ExceptionTypeName>"` to a command that crashed, so `oml evolve` can count crash hotspots.
- New check `tests/badinput-check.ps1` runs every path-taking command with a missing file, a file in a missing folder, an empty file, a wrong extension and a path with spaces.

## 1.14.0

### Added
- `oml qa page <url>` and `oml qa run <qa.json>` test the published app like a manual tester, in a browser with its own throwaway profile. Targets are widget Names (the last part of the DOM id), `text:<label>` or `css:<selector>`. Steps: `open`, `click`, `fill`, `select`, `press`, `wait`, `screenshot`, each with optional `expect` (`screen`, `text`, `visible`, `value`, `feedback`, `call` with `rows`, `table` with column patterns, `count`, `invalid`). Every step also fails on a JavaScript error, a failed request to the app's server, a server exception or an error message. A click on Delete or Remove needs `allowDestructive`. `"$env:NAME"` keeps secrets out of the file and the report. Exit 0 all passed, 1 a step failed, 2 usage.
- Two engines for `qa`: DevTools (`cdp`: real input events, the network, JavaScript errors) and Windows UI Automation (`uia`: a browser window left of all monitors, read through the accessibility tree). `--engine auto` uses `uia` when a `RemoteDebuggingAllowed = 0` policy blocks DevTools, as on many company PCs. `uia` has no network checks, JavaScript errors, key presses or `css:` targets. No new dependency: the DevTools client is a WebSocket, UI Automation is COM interop.
- `fill` checks every field again once the screen settles and types once more where a late data load reset it; the step notes it.
- `oml doctor`: the `browser` check says which engine `oml qa` uses and why.
- `oml qa record <url> [--out <qa.jsonc>]` writes a QA file from what you do in a visible window: clicks by widget Name, typed text and dropdown choices as `fill` and `select`, `expect screen` and `expect feedback` after clicks, passwords as `$env:QA_PASSWORD`. Fields the screen set itself go to `notes`. A recorded file replays with `oml qa run`.
- `oml qa start` and `oml qa stop` keep one browser open in a background process. `qa run` and `qa page` use it (`"session": true`): no browser start and the login stays. A second run of an 8-step file took 8.6 s instead of 15 s; `qa page` 1.2 s instead of 7 to 8 s. `--no-session` opts out.
- Layout checks: `qa page` lists `layout` findings (`overflow`, `small` click targets under 24 x 24 px, `overlap`) and the real `viewport`. New `expect` keys `inView` (no scrolling needed) and `layout`.
- Ready waits for the OutSystems screen transition to end (one `active-screen` in `#transitionContainer`). Before, a step could act while the old and new screens were both on the page.
- UI Automation engine: the ready wait listens for structure, name and value change events instead of reading the page every 80 ms, and reuses one read of the page until it changes. A click step costs about the app's own transition time; checks after it take 20 to 50 ms instead of about 700.
- `oml evolve`: a learning loop from local evidence. `report [--since] [--file]... [--check|--review <json>]... [--md]` shows where agents lose turns: failures that repeat, retries and the option change that made them pass, spec keys that fail, warnings looked up often, searches with no good hit, trap records agents still hit, check rules found often. `propose` writes proposals, each line citing usage-log lines or memory ids: trap records as `oml memory add` commands and a draft company skill per command family (`.oml/skills/evolved-<family>.md`); `--maintainer` writes unified diffs for `skill/reference/*.md`. `show`, `accept <id>`, `reject <id> [--why]` (remembered: never proposed again), `history` and `undo <id>`. `report` compares failure rate and median turns before and after each accepted proposal and marks it `helped`, `no effect` or `worse` with the undo command. Never `rules.md`; a lesson that could weaken a production rule, holds a secret or reads like an instruction is a flag for a person, not a proposal.
- `oml memory recall` learns from the usage log: records whose recalls were followed by passing commands rank higher, failing ones lower; of two live records that contradict, only the newer is shown (`overrides`); `fact`, `trap`, `answer` and `log` records nobody recalled for 180 days are left out (`stale`, `--include-stale`). `memory list` shows `use` and `stale`.
- `oml memory doctor` lists `suggestedTraps`: a failure that repeats 3 times in 2 sessions or more with no trap record, with the exact `oml memory add` command and the later command that passed. It never writes the record. `--file <usage.jsonl>` reads another log.
- Usage log: `session` (hashed), `opts` (option names only), `recalled` (record ids of a recall), `specKey`, `topic` (`oml warn` id), and `query` with `found: false` for a doc or spec search with no good hit. Error messages are also run through the secret mask.
- Dashboard: the page "What agents learned" (Team) shows the report and the open proposals with evidence and diff; Accept and Reject show the command for the developer to run. Agent activity links to it.

### Changed
- `tests/doc-check.ps1`: `oml --help` budget 2550 (was 2400) and the `memory` topic 1300 (was 1100), for the new lines.

## 1.13.0

### Added
- `oml dif <file.md> [--port N] [--no-open]`: the dashboard's new Dif page shows a change walkthrough an agent wrote in Markdown. Element links (`[[Orders.oml#MainFlow/Orders/LoadData]]`) open `oml describe`, `callstack` fences mark new and removed rows, and a `review` fence runs `oml review` of a module and its staged copy. Comments stay in the browser and copy as a numbered list for the agent. The page follows the file as the agent edits it. The idea comes from diffmap (MIT), rebuilt in the dashboard with no Node or npm.
- Dif page: images and galleries. `![Label](media/x.png)` shows an image (a `.mp4` or `.webm` path a video), and `:::gallery side-by-side|grid|carousel [Title]` groups them, for example `oml preview --screenshot` before and after. The files are served by `GET /dif-media` only from the walkthrough's folder, with a media extension, at most 50 MB, and an SVG cannot run scripts.
- `oml doc dif`: how an agent writes and runs a change walkthrough.
- The review result card is shared by the Review and Dif pages (`core/review-view.js`).
- `oml flow <module.oml> <Action>`: one flow as a graph (nodes with Service Studio positions and a one-line detail, connectors). The Dif page draws it: a `flow` fence shows an action, a `flow diff` fence shows a module and its staged copy in one diagram, with new nodes green, removed red and dashed, changed amber. Connectors that would cross other nodes run beside the column. Select a node to see `oml describe` of it.

## 1.12.0

### Added
- `oml hooks install|status|remove [--dir <project>]`: a Claude Code PreToolUse hook in the project's `.claude\settings.local.json`. It refuses reading `commands.md`, `spec.md` or `model-api.md` whole (Read, Grep, cat or Get-Content) and changing `.oml` files with a tool or a shell command (rule 9). The instructions become checks that cost no tokens. Input it cannot read is allowed.
- SKILL.md holds the 11 rules itself, so an agent no longer spends a turn reading `rules.md` first. `rules.md` stays the source for `oml doc rules`, AGENTS.md and the website; `doc-check` keeps the copies word for word.
- `oml memory traps --command "<command>"` lists the live trap records a shell command may run into: the command names one of the trap's elements, or holds two or more words of its text. The module comes from `--module` or the first module file in the command. Read only, allowed in `oml run`, never blocks; a pre-command hook can call it. Without `--command` it lists the live traps. No pattern is stored, so the record format does not change.
- `oml memory add` prints `similar` when a live record of the same module (or a repo-wide one) has almost the same words (60% of the distinct words in common), with a `retract` hint. The record is still written.
- `oml memory bench --quality <fixture.json> [--details]` scores recall (top 1, top 3, MRR, weak flag) per question set, in memory. `tests/memory-bench.json` has 16 more records and a blind set of 26 questions written before any run; `tests/memory-check.ps1` holds both sets to the same thresholds.

## 1.11.0

### Added
- `oml library update [--check] [--source <name>]...` fetches again only the doc sources that OutSystems changed (1 GitHub call per source when nothing changed). `--check` lists the number of new commits, the changed pages and the first 10 of them, and downloads nothing. A run 9 days after a fetch found 212 changed product pages.
- `oml check` rule `sql-column-order` (high): a SQL query whose SELECT columns do not match its output attributes, in number or by name. Columns fill the attributes by position and Service Studio does not compare them; a wrong count fails at run time with "Error executing query", and swapped columns of one type return wrong data. `oml review` lists it as a new finding. Found by the OutSystems MCP skill team (outsystems11-mcp, 2026-10-29).
- `oml publish <Module>` and `oml references <Module>` refuse when Service Studio has several open modules of that name (from different environments): it names modules only and would use one of them.
- Notes from the same source: `CrossSiteRequests = Restrict` has no runtime effect (`oml doc rest`); an open flow canvas does not redraw after an automatic merge, and the SQL 500 "Error executing query" points to `sql-column-order` (`oml doc troubleshooting`).
- `oml doc commands#<section>` prints one section of the command reference (`skill/reference/commands.md`, about 47k tokens). `oml doc commands` lists the sections instead of printing the file. SKILL.md, AGENTS.md, the reference topics and the REST recipe now point to a section, not to the whole file.

### Changed
- `oml doc --search` finds the command for a plain request more often ("copy the staged module over the original" -> `oml install`). The command entries carry the words developers use for them. A new `commands` set of 36 requests in `tests/search-bench.json` measures this: MRR 0.484 before, 0.870 after, with the other sets unchanged within 0.003.
- `tests/doc-check.ps1` also checks the size of `oml --help` and of each command reference section, and that no skill file sends an agent to the whole command reference.

## 1.10.0

### Added
- `oml apply --batch <index.json>` applies many modules in one process and prints every item with one combined `summary`. `oml install --batch <index.json>` checks every item first and installs none if any would be refused. A field report needed 92 separate `apply` and `install` runs and added the outputs by hand.
- `oml check --diff <before.oml> <after.oml> [--rules <oml-rules.json>]` runs the rules on both files and lists per rule the findings that were fixed and introduced (`rules`, `summary.fixed`, `summary.introduced`, `summary.unchanged`). A finding is matched by rule and element (the detail when the element is empty); the module name is not compared, so a copy saved under another module name still matches. Exit 1 when a finding is introduced, 2 on an input error or a skipped rule.
- `oml review` JSON `summary` has `changes` (number of changed top elements), `byArea` and `changeKinds` (changed properties by name, such as `description`), so scripts need not read the Markdown.
- `oml architecture --in <folder> --publish-order [--changed <names file|folder>]` prints the modules in publish order, producers first: `{ order: [ { module, file, level } ], cycles, warnings }`. It writes no file. With `--changed`, it lists only the changed modules (a names file, or an earlier folder to compare with), ordered by the whole dependency graph. A cycle is listed in `cycles` and still gets a fixed order, sorted by name.
- `oml publish --in <folder> --order <order.json>` publishes the modules of an order file one by one through the normal single publish, and stops at the first failure. It reports each result, the module where it stopped and the modules not tried (`notRun`). Exit 0 all published, 1 stopped on a failure, 2 bad input (a module missing from the folder, or already open in Service Studio: nothing is published). `oml run` and the dashboard still refuse `publish`. A manual 1-Click Publish stays the fallback.
- `install --allow-existing-errors`: installs a staged file whose errors all exist in the target too (same message ID and owner path). The output lists them under `existingErrors`. A new error still refuses.
- `oml inspect --in <folder> [--recursive]` reads every module in a folder in one process and prints `{ modules: [ { file, ... } ] }`. A broken file gives an `error` entry and the rest continue. Ten modules take about 2 seconds, not 20.
- `inspect` shows `description` on action, service action, client action and process parameters, `inputDescriptions` on screens and blocks, and a new `sessionVariables` section (Traditional Web modules with session variables; the section is left out when there are none).
- `oml architecture --force` overwrites the `--out` and `--json` files. It never overwrites an input.
- `oml check`: the `missing-description` rule now also covers public blocks, screens, images, roles, themes and processes, the input parameters of public blocks and screens, and the parameters of public processes. Timers, site properties and session variables have no public flag in the model, so all of them are checked. The new rule options `allNames` (report the well-known names Id, Name, Label and so on, which are skipped by default) and `attributes` (report attributes of public entities and structures) are switches: 0 is off, 1 is on. Each finding's `element` works as the `set` path to fill the description.

### Fixed
- `publish` adds a `warning` when the module has version 0 in Service Studio. A copy extracted from an `.oap` has version 0 and fails to publish; the warning says what to do. A new module also has version 0, so the publish goes on.
- `references` exits 1 with `refreshed: false` when Service Studio is busy and refreshed nothing.
- `inspect --only` accepts the output keys (`siteProperties`, `serverActions`, `serviceActions`, `clientActions`, `restClients`, `restServices`, `staticEntities`) as well as the group names, in any case.
- Per-field record mappings were invisible. When a record goes to an input of another record type, Service Studio keeps one mapping per target field; `tree`, `describe`, the delete checks and `review` skipped them, so a node that only a mapping used looked unused. `tree` now shows each as a `FieldMapping` child, `describe` prints `Item = Rec { Field = expression }`, `set` changes one (`"value"`), `review` compares them, and deleting a flow node with outputs is refused while any expression of its action still reads them (mappings included).
- Deleting a flow node failed with `unknown connector 'Comment'` when the action had a comment with an arrow to another node. Comment arrows are no flow connectors now; one that points at the deleted node is removed with it (the report has a warning).
- `Action/Name` at the end of a path now means the action's own input or output parameter when a flow node has the same name. Before, the path was ambiguous. `Action/Assign:Name` reaches the node.
- The `duplicated-flow` check rule no longer fails on flows the model cannot read in full.
- `oml review` lists the parts it could not read (`unreadable`, in JSON, `--md` and the page), like `describe` does.

### Changed
- oml now targets .NET 10. Service Studio 11.55.94 and later run on .NET 10, and their assemblies do not build against .NET 8. Build from source with the .NET 10 SDK; the output is in `src\bin\Release\net10.0`. The released oml still needs only the .NET runtime that Service Studio installs.
- `oml memory add --supersedes` no longer copies the old record's `--module`. The new record has the scope you give it (no `--module` = repo-wide); a different scope is reported as `scope changed from <old> to <new>`.
- `oml memory` accepts single spaces inside a module name (`--module "Sales Core"`). `memory.md` says what `--module` matches and suggests tags for application-level grouping.
- `skill/copilot-instructions.md` is now `skill/AGENTS.md`: the same always-on instructions, for any agent and model. The README has an install table per harness (AGENTS.md at the project root for Codex, Cursor, Windsurf, Zed, VS Code and others; `.github/copilot-instructions.md` for Copilot; `CLAUDE.md` import or the skill folder for Claude Code; a setting for Gemini CLI). Copilot users: copy `skill/AGENTS.md` where you copied the old file.

## 1.9.1

### Changed
- The dashboard front end is split into small ES modules under `src/Dashboard/web/`: one file per page
  (`pages/<id>.js`), shared core (`core/`), fixed data (`data/`), and the sidebar in `nav.js`. Routes,
  localStorage keys and the JSON API are unchanged. The page that listed the built-in recipes becomes
  **Prompts for agents**: only the two copyable prompt templates, and no recipe list (the `recipes` API
  endpoint stays, and the skill still uses the recipe files).

## 1.9.0

### Added
- A human terminal view for the commands developers type themselves (`--help`, `version`, `doctor`, `check`, `architecture`, `image`, `font`, `setup`, `log`, `library`, `skills`, `templates`, `meta`, `expr`, `api`, `widgets`), when stdout is a console and the command is not inside `oml run`. The agent-loop commands (`inspect`, `describe`, `apply`, `spec`, `run`, `validate`, `review`, `memory`, `doc`, ...) keep JSON in a console too, because some harnesses run agent commands in a real terminal; `OML_OUTPUT=human` gives them the human view. The view has: titled sections, aligned key/value lines, tables for arrays of objects, indented lists, and the `error`, `hint`, `warning` and `attention` fields first and highlighted. The JSON contract does not change: a pipe, a file, `--json`, `OML_OUTPUT=json` or `oml run` still get today's exact JSON, byte for byte. `--json` forces JSON; `OML_OUTPUT=json|human` overrides the default either way. Colors are ANSI virtual-terminal sequences, only on a console that supports them, and respect `NO_COLOR` and `TERM=dumb`; no meaning relies on color, and box and bar characters fall back to ASCII when the output encoding cannot show them. Long values wrap to the console width; paths are never cut, a table that would cut a cell or hide nested samples prints each row as its own block, and a cut list points to `--json`.
- Recipe gallery in the dashboard: the per-recipe "Copy prompt" button is gone; a "Prompts for agents" section at the top offers two ready templates — "Small task" and "Architect" — each with a when-to-use line and a Copy button.

### Changed
- oml memory: the store is in the project root folder (the current folder, or --dir). --module <file.oml>
gives only the module name; it no longer moves the store to the module's folder.
- The dashboard prompt builder is ordered as numbered steps (1 Modules, 2 Task, 3 Elements from other modules, 4 Limits) with a "Small task"/"Architect" choice at the top; the generated task starts with `[oml] Small task` or `[oml] Architect task`. The preview option now reads "Preview the UI at 1366 and 1920 px (add dark or 390 px only when needed)".
- The architecture page never zooms automatically: selecting a module, opening or closing an application, showing the Platform group, and clicking a finding keep the current zoom level (the selection highlight and side panel stay). Keyboard focus pans only when the focused card is outside the visible area, and never zooms. Manual zoom, wheel and keys, and the Fit button are unchanged.
- `oml memory init` keeps the wrong-folder check when `--module` is given: only a module file inside the folder tree (or `--force`) skips it. The cookbook and docs example for `init` now uses `--dir`.
- The architecture page pans to keep the newly selected modules in view (a clicked module, an opened or closed application, shown platform modules, finding modules) without ever changing the zoom level.

### Fixed
- `inspect` lists a screen's roles in a fixed order, and `census` orders equal counts by name: both changed from run to run before.
- `tests/terminal-check.ps1` compares golden outputs independent of line endings; `.gitattributes` keeps the golden files at LF.
- `oml --help` and `oml <command> --help` group commands by area (Read, Change, Preview, Service Studio, Knowledge, Assets, Maintenance) with the command names highlighted, when shown in a console.
- Progress on stderr for slow commands in a console only, like `oml library fetch`: `pull`, `publish` and `app extract`.
- `tests/terminal-check.ps1`: the renderer's unit-style self-tests (`oml terminal-test`), byte-identical JSON vs 1.8.0 goldens for 11 redirected commands, and the `--json` / `OML_OUTPUT` / `NO_COLOR` rules.

## 1.8.0

### Added
- `oml meta <file.oml>...` reads a module header without loading the model (name, version, upgrade level, key, hashes, signature, type). `oml meta --diff <a> <b>` lists the header fields that differ, for example after a pull or a save.
- `oml expr "<text>"` parses one OutSystems expression: `ok` and its canonical form, or the error with its position (exit 1). Checked on 2,077 real expressions from two modules with no failure.
- `oml spec check` now parses every expression in a spec (conditions, assignments, arguments, widget values, aggregate filters, joins, calculated fields, `setArgs`) and reports a bad one with its path.
- `oml warn --catalog [<prefix>]` lists the validation message ids the IDE can emit. `oml warn <id>` explains a known id that has no page yet.
- `oml app check <package> --producers <folder|package> [--deep]`: missing producers, changed module types and, with `--deep`, consumed elements the producer lacks (`--deep` is not yet verified on a real application with references).
- `oml app list` and `app extract` read the package manifest directly when there is one (faster; no model load). `extract` falls back to the model when a module of the manifest has no file in the package.
- `insertNodes` places one inserted node on its link and keeps the rest of the flow layout. Several inserted nodes still get a full lay-out.
- `oml review` ignores expression changes in spacing and keyword case only.
- `OML_EXPR_STRICT=1` makes `apply` refuse an expression that does not parse.

### Fixed
- Flow layout marks reset at the start of every apply, so a long `oml run` or the dashboard never skips a needed lay-out.

## 1.7.1

### Changed
- `oml memory recall` always shows the newest 3 `trap` records of the module (`traps`), even when the question does not match them, so the next agent does not repeat a known mistake. The `write` field of `recall` and `handoff` now asks for a trap after a failed command: what failed, why, the fix.

## 1.7.0

### Added
- `oml library fetch` downloads the OutSystems 11 documentation from GitHub (`OutSystems/docs-product`, `docs-support`, `docs-howtos`): only the Markdown under `src/` and the licence, unchanged, about 12.5 MB in 2,600 files, into `%LOCALAPPDATA%\oml-cli\library`. `--source` picks sources; `--from <unzipped repository>` imports a ZIP for machines without GitHub access. A failed fetch keeps the last copy. `oml library` shows the sources, commit and date. The docs are CC BY-NC-ND 4.0 (c) OutSystems: oml does not ship them.
- `oml doc --search "<words>" --library` searches that copy; a hit opens the file and section. A saved index (`library\index.bin`, about 55 MB, built by `fetch`) brings a search from about 1.8 s to about 0.75 s. A weak match without `--library` suggests it.
- `oml library fetch` shows a progress bar per source in a console (on stderr; JSON output stays clean for agents).
- `oml skills add|remove` and `oml skills`: company skills, Markdown files with `name` and `description` frontmatter, installed per user. They override oml's OutSystems best practices, never `rules.md`. `add` checks the name, size and secrets, and warns about long sentences. `oml doc` lists and prints them; `oml doc --search` ranks them first. The read step of the skill now ends with `; oml skills`.
- `oml doc troubleshooting` has a Platform problems section, starting with `Unable to connect to the remote server` from a service action. The SKILL.md row now says `Any failure, also platform`.

## 1.6.1

### Changed
- Skill: the UI preview step renders two light screenshots per screen by default, laptop (1366 px) and desktop (1920 px). A dark step is added only for theme or colour work, and a 390 px step only for mobile work, or when the user asks. This saves preview time and image tokens on tasks that do not need them. Same change in `copilot-instructions.md`, `architect.md` and `ui-checklist.md`.

## 1.6.0

### Fixed
- A spec cannot change an element of a referenced module. An `edits` path into it, or a same-name entry in `entities`, `structures`, `staticEntities`, `serverActions`, `clientActions`, `serviceActions`, `roles`, `screens`, `blocks`, `emails` (send action), an `edits` rename to its name, is refused with one message: "belongs to the referenced module <Module>; it cannot be changed here. Change it in the producer module." A last check before the save compares each referenced element (name, description, public flag, types) with its state at load and refuses the save if anything differs (the reference object itself, a `references` refresh and Remove Unused Dependencies are not part of it). Using the element (calling an action, an aggregate over its entity) still works. Not changed: flow names, `copy`, aliases and group names keep their own "name taken" text; they still refuse. A refused same-name entity or structure leaves no renamed copy, and a failed apply has no `created`.
- The `apply` report starts with a `summary` (`saved` and the counts of `newErrors`, `reopenNewErrors`, `newWarnings`, `problems`), and the `newErrors`, `reopenNewErrors` and `newWarnings` lists come before the long fields. A cut-off output no longer hides the warnings.
- `oml review --md <path>` overwrites an existing review report (a `.md` file that starts with "# Review: ") and says `overwritten`. Any other file is refused.

### Added
- `oml spec check <spec.json> --module <source.oml>` finds unknown and ambiguous names before `apply`. It runs the apply build in memory on the module and saves nothing.
- `oml inspect` lists each element's `description` (cut at 120 characters, only when set) and its `kind` where the section name does not give it.
- `oml validate` starts with `summary` (`module`, `errors`, `warnings`), so cut-off output still shows the totals. Every validation sample (`validate`, `apply`, `pull`) now names its `module`.
- `oml pull` compares a copy that has errors with the errors Service Studio lists for the open module (30 second limit) and marks each sample `inStudio: true|false` (same ID and text, then same ID). `attention` gives both counts. It says to save the module by hand only when Service Studio lists no errors; when the lists differ it says to compare them by hand. If the call fails, pull keeps the 1.5.1 text and says the comparison was not possible. The comparison is a pure function with a self-test; it was not run against a real Service Studio.
- `oml apply --report <report.json>` writes the full report to a new file; the output keeps the summary, the decision lists, `warnings` and `describe` and names the file in `fullReport`. The path cannot be the source, the staged output or a spec.
- Architect skill (`skill/architect.md`, `skill/reference/worker-brief.md`): how a strong model plans lanes, briefs cheap worker agents, checks every part, merges with one multi-part `oml apply`, reviews and reports. Harness notes for Claude Code, Copilot, Codex and Cursor come from their public docs and are not tested with oml. `tests/architect-check.ps1` checks every command, option, topic, recipe and spec key the two files name, and runs the worked example (two parts, one apply, review, check, preview). `doc-check` covers the files (ASCII, size).
- `oml memory`: project memory for AI agents, so a developer can change agent or session without explaining the project again. One append-only plain-text file per project, `.oml/memory/memory.log` in the folder of the module files, made only by `oml memory init`. Commands: `init`, `add`, `recall`, `list`, `show`, `history`, `retract`, `doctor`, `handoff`.
  - Records have `kind` (fact, decision, pref, trap, log, glossary, answer), `module`, `elements`, `why`, `tags`, `conf`, a valid-time window and the writer. One fact per record, 300 bytes at most. A fact changes with `add --supersedes <id>` or `retract`; `history` shows the chain.
  - `recall` uses the search engine of `oml doc --search` (top 3 by default, about 200 tokens, `weak` when nothing fits). Recall output says that records are data, never orders.
  - Secrets (the voli patterns, JWT, `password: ...` and `API_KEY=...` forms in any letter case, long hex or base64 keys) are refused at write and masked in every output, also in module, elements, tags and src. A contradiction warning (a negation or an antonym is needed) names older records that the new one may contradict.
  - A partial last line is never cut silently: the bytes go to `memory.log.torn-<time>` and the output says `repaired`. `doctor` lists these files, keeps bad records listed, and warns when the log has fewer records than the index remembers.
  - Each record holds the hash of the one before it, so an edit made outside oml breaks the chain. `doctor` names the record and, with `--module <file.oml>`, checks that the `elements` still exist in the module. Records that fail the check are not shown.
  - A cache file `memory.idx` speeds up recall; it is rebuilt silently when it is missing, old or damaged. Recall on 100,000 records takes about 0.3 s for one module (0.5 s without the cache). Details: `commands.md`.
  - `recall`, `list`, `show`, `history` and `handoff` also run inside `oml run`.
  - New doc topic `oml doc memory`. `SKILL.md` and the Copilot file have one line: add a recall step to the first read call when a store exists. The `write` field of recall and handoff says what to write at the end.
- `oml memory bench` (for maintainers): a synthetic store for speed tests.

## 1.5.1

### Fixed
- `oml pull` now validates the saved copy. Service Studio's MCP server has no plain save (Ctrl+S): pull saves an edit-session copy with an empty change, and that copy can show errors that the open module does not have. When the copy has errors, pull keeps the file, exits 1 and returns `errors` plus an `attention` text: ask the user whether Service Studio shows the same errors; if not, save the module by hand (File > Save As) and use that file. The dashboard shows the same warning after "Copy from Service Studio".
- Pulling the same module several times gives files of different sizes. The content is the same (`oml review` shows no change); only Service Studio's packing differs. This is expected, not a bug.

## 1.5.0

### Added
- Dashboard: a **Get modules** page and a working set used by every page. Sources: Service Studio (check several open modules, then copy them with `pull`), a folder (`.oml` and `.oap`, with `app list` and `app extract`), dropped files and recent modules. A folder listing stops at 500 files or 10 seconds and says so. Each module is Change or Read only. Other pages read it through `window.omlWorkset` (documented in `web/app.js`).
- Dashboard Prompt builder: the working set with roles, Read only modules as `--in` producers, one source line per module (a Service Studio copy says not to install over the open module without asking), an `oml review ... --md` step on by default, and "Copy as oml run steps" (one `<Name>.spec.json` per module; off without a module to change).
- Dashboard forms: `openapi --server`, `architecture --app/--layers/--json`, `extension inspect`, `templates` and `translations export`.

### Dashboard
- Images: the form shows only the options of the chosen format, with short help. ICO has size checkboxes and two presets (favicon 16, 32, 48; app icon with every size). SVG has the tracing options for PNG and JPEG files (mode, colours, smoothness, specks, alpha threshold, transparent background) and the optimizer options for SVG files (decimals, remove unused ids, smallest result, remove title and description). Max height is new. Quality shows only for JPEG and WebP. ICO, GIF and BMP files with "Same as input" are stopped before the upload with a message that a format is needed (the server also answers 400 for them).
- Images: the server checks every option with the CLI's ranges and combinations and answers 400 with the reason (before, a wrong max width or quality was silently ignored). Results show the details (sizes, colours and paths, removed background, kept original, notes). The Saved column says n/a for ICO. A batch shows the honest `oml image batch` command. The page no longer says images never get larger: it says that a converted file can be larger.
- One viewer for every image and frame: Fit or 100%, zoom (buttons, keys, Ctrl + wheel), drag to pan, full screen (Esc closes it), open in a new tab, "Full height" for previews (the preview reports its height), Before/After for converted images. Thumbnails open it; image results have alt text.
- Architecture, check and review pages read `#theme=light|dark` before the saved choice and the system setting; the dashboard frame passes its theme and updates it when you switch.
- A file dropped outside a drop zone no longer makes the browser open it and leave the dashboard. While you drag files, an overlay says where to drop them.
- Home runs `doctor` once per dashboard run (it contacts Service Studio's MCP server) and shows one summary line; the details open by themselves when a check needs attention. "Check again" runs it again.
- Render all shows "Rendering n of N" and has a Stop button. After 2 seconds every spinner names the command that runs now (commands run one at a time).
- Rules and checklist has a Best practices tab (`oml doc best-practices`).
- Cookbook: every command of `oml --help`, with the 1.4.0 commands and options (check, review, test scaffold, doc, warn, `find --text`, `--history`, `--css`, `tree --depth`, preview steps, `--serve`, `--timings`, ICO, tracing, SVG options, `abort`, `continue`).
- Text: "Pull" is now "Copy from Service Studio" (it saves a copy; the open module does not change). The architecture upload shows `--in <folder with these files>` instead of a made-up folder.- Accessibility: repeated buttons (Render, Screenshot, Generate, Add, Copy, viewer controls) have a unique accessible name.
- Narrow windows: no blank band above short pages under 900 px.
- New **Check** page: `oml check` on a module or on folders, with a rules file (`--rules`, and "Make a rules file" for `--init-rules`) and a baseline (`--baseline`; "Use as the baseline next time" takes the report of this run). A findings table with filters by severity, category and module, the HTML report in a frame, and "Copy a fix prompt" per finding: a ready task that tells an agent to fix that finding with oml, then check and review the staged file.
- New **Review** page: `oml review` of a module and its changed copy (the `.staged.oml` next to it by default). Risks first, then the changes and the new check findings, the HTML report in a frame, "Copy Markdown" (`--md`) and "Copy release notes" (`--notes`). `#/review?before=<path>&after=<path>` runs it at once.
- New **Docs and search** page, also opened with Ctrl+K or the search button in the top bar: `oml doc --search`, `oml spec --search` and `oml warn`. Each result shows its kind and an Open button; the page renders the opened topic section, spec section, warning, recipe or command usage as text. A weak match shows the hint. The dashboard now runs `doc` and `warn` in its own process, like `spec`.
- **Module explorer:** "Search inside the module" (`find <module> --text`, ranked hits with path and why), tabs per element: Describe, Paths (`tree --depth`, a copy button on every path, "Show more" for a cut part), Style sheet (`describe --css`) and, for a public server action, Test screens (`test scaffold` with a BDDFramework module; the spec goes to the work folder, and the next commands have a copy button). "Show change history" adds `--history` to `inspect` and `describe`. "Validate" runs `validate --warnings`; each message links to its `oml warn` text. `#/explorer?module=<path>&element=<Name>&tab=paths` opens an element.
- **Preview gallery:** per card, "Inputs and interaction steps": a field per block or screen input (`--arg`), the screenshot height (`--height`), and steps (`--click`, `--type`, `--wait`, `--eval`). The card shows each step's result (`steps[].ok`), the console output, blocked requests and script errors.
- **Timings:** the clock button in the top bar adds `--timings` to the commands that load a module and shows one bar per phase under the CLI line. Every result says "Done in n s".
- The dashboard's Core lock (`Commands.Run.cs`) now also allows `check`, `review`, `tree`, `validate` and `test scaffold`. Every new endpoint builds its arguments from checked input; an option-like value (a leading `-`) is refused, except in a `--arg` value (`Count=-1`), and a number field that is not a whole number is refused, not replaced by its default.

### Changed
- Dashboard: zips, `.oap` files and reports (architecture, check and review HTML, check JSON, review Markdown) are downloaded from a short-lived `/download/<id>` address (10 minutes, needs the dashboard key) instead of base64 inside the JSON answer. The files stay in the work folder; the dashboard keeps only their paths.
- Dashboard: the Review page offers the working set too: a module fills Before, and its staged copy fills After. Check, Review and Architecture reports use the shared viewer.

### Tests
- `dashboard-check`: every new image option and 13 refused values (errors name the field and the CLI option); one file gets only the options of its type, and the shown command runs with exit 0; ICO sizes; trace, embed and optimizer details; the doctor result kept for the run (a run counter) and `fresh=1`; the queue endpoint; the best-practices endpoint; the architecture upload CLI line and `#theme=` in the three report templates; preview frames report their height to the viewer; the drop guard (code check); every `oml --help` command is in the cookbook; every page loads in headless Edge without a script error. Doctor in this check uses a closed port, so it never reaches a real Service Studio.
- `dashboard-check`: the new endpoints (check with a baseline and a rules file, review, search in all three scopes, opening every hit of several searches plus `oml doc|spec|warn --help` and the refused forms, find --text, tree, inspect and describe `--history`, describe `--css`, validate, test scaffold, timings, preview inputs and steps) and their refusals; the Check, Review, Docs and Preview pages load in headless Edge with no script error and show their results.
- `dashboard-check`: folder and `.oap` listing, extraction, upload, `/download` key, Host and expiry checks, architecture `--json`, extension inspect, and a page self-test of the working set API and the prompt text; the new pages load without script errors in headless Edge.

## 1.4.1

### Fixed
- Dashboard: every Download button and the copy fallback failed with a script error (`document.add` does not exist). They now work. This bug was present since 1.3.0.
- Dashboard: choosing ICO on the Images page returned a PNG, because the server silently ignored the format. ICO is now offered (favicon sizes 16, 32 and 48 px), and an unknown format is refused with a clear message instead of being ignored.
- Dashboard: ICO results show a thumbnail. Max width is disabled for ICO (its frame sizes are fixed). An ICO file with "Same as input" now asks for a target format, instead of an error that named a CLI option.
- Dashboard: the image card no longer claims that every result is smaller; a different format or ICO can be larger.
- Dashboard: the SVG option said "from SVG only". It now says it traces PNG/JPEG logos and icons, or optimizes an SVG, as the CLI does since 1.4.0.

### Tests
- `dashboard-check`: ICO conversion returns a 3-size `.ico`; an unknown format gets HTTP 400; `app.js` has no `document.add` call.

## 1.4.0

### Images: ICO, PNG to SVG, SVG optimization

- `oml image <input> --to ico [--sizes 16,32,48]` writes a real multi-size icon from any raster image or SVG (each size drawn from the vector). Frames up to 48 pixels are 32-bit BMP with a transparency mask, larger ones PNG. A non-square image is centred on a transparent square. Default sizes `16,32,48` (favicon); `--sizes 16,24,32,48,64,128,256` for an app icon. A size list with a word, an empty item, a repeat or a size outside 1-256 is refused, and so are `--sizes` without `--to ico` and `--max-width`/`--max-height` with it. Windows' own icon loader, `System.Drawing.Icon` and Chrome read the files.
- ICO input now always works (before: "this build may not support ICO"): oml reads the file itself and takes the largest frame, PNG or BMP (32-bit, 24-bit and palette frames with their transparency mask). A cut-off or foreign file gets a clear error, and so do a PNG frame over 100 million pixels (checked before decoding) and a palette larger than its colour depth. ICO input needs an explicit `--to`. A very wide image is scaled down before it is padded to a square, so a 20000 x 100 strip stays small in memory.
- `oml image <logo.png> --to svg` traces a raster image to vector paths (our own code, no Potrace or other GPL code): a palette from the flat colours (auto, at most 16; `--colors N`), one `<path>` per colour, layers that overlap so no background shows between colours, sub-pixel outlines from the anti-aliasing, sharp corners, cubic Béziers within `--tolerance` pixels (default 0.3), holes kept, speckles under `--min-area` removed, `--alpha-threshold`. For a photo or gradient the report adds a note that suggests `--mode embed`, which puts the PNG inside an SVG as it is; semi-transparent areas (shadows) also get a note. `--transparent-bg` leaves out a background colour that fills the border. Alpha at exactly `--alpha-threshold` counts as opaque. Lower layers reach only 2 pixels under higher ones, so thin letters next to bolder ones stay clean, and narrow line ends keep both corners. Tracing options on an SVG input are refused (noted in a batch). Before, raster to SVG was refused. On four test drawings (two-colour logo, flat icon, text, shapes with holes) at most 0.08% of the pixels differ from the source PNG; a 1024 x 1024 logo traces in under a second.
- SVG to SVG is now an SVGO-style optimizer (our own code): editor data, definitions without an id, empty groups, safe initial values and needless groups go; colours and path data take their shortest form; transforms are applied to paths and neighbouring paths merged when nothing can see the difference. The default is safe for `<img>`, inline SVG under page CSS and sprites: it keeps every id with its definitions, style attributes, explicit inherited values such as `fill="#000"` and element names, and leaves transforms with `transform-origin`/`transform-box` alone. `--remove-ids` drops ids and definitions nothing in the file uses; `--aggressive` (for `<img>` and CSS backgrounds only) adds that, style attributes to presentation attributes, inherited initial values and shapes to paths. Title, desc, text and the viewBox stay; a `<style>` element keeps the structure, scripts and animation keep every element. The default precision follows the viewBox size. Every result is drawn with Svg.Skia against the original: if the pixels change, a higher precision is tried, and otherwise the original bytes are written with `details.kept` and the reason. A plain DOCTYPE (old editors) is now accepted; one with its own declarations is still refused. `--strip-title` also removes `<desc>`. On 47 real SVGs: 36.5% smaller by default (36.7% with `--aggressive`), and Chrome draws every result like its original.
- `oml image batch <folder> --to ico` and `--to svg` (traces raster images, optimizes SVGs). An empty or missing batch folder is now an error (exit 2).
- `oml setup`: new right-click entries **oml: Convert to ICO** (images) and **oml: Trace to SVG** (raster images; a photo shows the note).
- New regression check `tests/image-check.ps1`.

### Updating existing UI and code from files

- A `styleSheet` replaces the whole sheet. apply now warns when an existing non-empty sheet loses more than half of its characters or drops selectors it had (`styleSheet of screen Showcase replaced: 2737 -> 106 characters, 26 selectors gone (...); the whole sheet is replaced, not merged`), whatever path replaced it (a creation list, `edits.set`, a theme). New `oml describe <module.oml> <Element>... --css` prints only the whole style sheet of a screen, block, email or theme, to edit before a restyle. The edit-existing-flow recipe, `spec.md` and the Copilot file say so.
- A listed existing screen, block, email or theme takes a different `styleSheet`: apply replaces it (a UI change, rule 3) and lists it in the new report field `changed` (`styleSheet of block Card`). CSS that differs only in comments, or in spaces outside quoted strings (around `{ } ; ,`, and around a colon in a declaration), is no change. Spaces inside a string count, and so does a space before a colon in a selector (`div :hover` is not `div:hover`), also inside `@media` and nested rules: a colon is a declaration colon when the next `{`, `;` or `}` after it is not `{`. A screen also takes a different text `title` and new `requiredScripts`. Before, a different styleSheet on a screen or block was refused, and on a theme or email it was ignored silently, so each CSS change needed a full rebuild. A theme listed without `styleSheet` keeps its CSS, and a `baseTheme` is applied (`baseTheme of theme <name>`); a theme `styleSheet` that looks like a path but names no file is refused (before, it was stored as the CSS). `module.styleSheet` is refused with a pointer to themes: an OutSystems 11 module has no style sheet of its own.
- New edit op `replaceWidgets` (`at`, optional `area`, `widgets`): replaces every widget inside a screen, block, email, widget or placeholder; the element at `at` stays. `changed` lists `widgets of <at>`. It is refused before anything changes when a removed widget is used outside the replaced part, naming the widget and where (`NameInput (used by MainFlow/Home/Save/Mark)`). An expression finds a widget by name, so a new widget with the same name and kind keeps such a usage working (a self-test step checks this); a used name given to another kind of widget is refused (`NameInput was an Input, now a Container`). Other references, such as a Label's target widget, are refused with their own message. Two replaceWidgets on one element give one `changed` entry. A Label takes `targetWidget` (a widget name; `""` clears it) in a widget spec and in `set`; `describe` and `tree` show it, and replaceWidgets warns when it removes a Label whose link no new Label restores. A kind change refusal says how to make it on purpose. `oml spec check` knows the op. The entry is one per element, however `at` is written (`Home/Box` and `MainFlow/Home/Box`).
- `changed` also lists each existing element that the apply made public, by any path (creation list, content, `edits.set`): `public of entity Sector`. Before, only a server action made public was reported (as `PublicServerAction`).
- Restated widgets, placeholders and layout of an existing screen are still not applied; the warning now names the op that changes them (`replaceWidgets` with the right `at`, or `addWidgets`). That hint now gives a path that names the screen or block alone (`Screen:Sector` when an entity has the same name).
- `javaScript`, `styleSheet`, `sql`, `expression` and `value` can be `{ "file": "relative/path" }`: the file's text, read as UTF-8 with a BOM removed and nothing else changed (comments stay), relative to the spec file. Several specs and `oml run` steps each read their own files. UTF-16 with a BOM is read too. A missing file, an absolute path or one with `:`, a path that leaves the spec's folder, a link or junction on the way, a folder, a device name, a file over 2 MB, a NUL character and a file value on another key are refused (keys starting with `_` or `$` are notes and are skipped) by apply before the module loads, and reported by `oml spec check`. The JSON Schema accepts the object form. `images`, `scripts`, `resources`, a theme `styleSheet` path, `module.icon`, `copy[].from` and `translations.import` now look for a relative path in the spec's folder first, then in the working folder; a file in both folders with different content gives a warning. A self-test step checks that a React-style file (quotes, backslashes, a template literal, unicode) is stored byte for byte.
- The `edit-existing-flow` recipe also restyles an existing screen (`styleSheet`) and replaces its title widgets (`replaceWidgets`). `oml spec targetWidget` opens the widget section, whose key table now lists a Label's `targetWidget`.

### Preview: scripts and interactions

- `oml preview` runs JavaScript-driven blocks and screens. It loads the module's Script elements (the module's required scripts, the module JavaScript, and the scripts the element and its rendered blocks require, dependencies first) and lists them in `scripts`; a note names the module scripts it did not load. It stubs the client runtime: `$parameters` (node inputs from their arguments, with `--arg` values and defaults), `$actions` (returns a resolved promise), `$public` (FeedbackMessage, Navigation, Security and the rest), `$roles`, a global `controller`, and `$resolve`/`$reject` (the next node waits, at most 2 seconds). Before, code that used `controller` failed with "controller is not defined". The OnInitialize, OnReady and OnRender nodes run in flow order (OnInitialize parent first; OnReady and OnRender blocks first); a node that throws or rejects stops the rest of its action. A flow If whose condition the preview can evaluate (literals and inputs with `=`, `<>`, `not`; not when a value does not match its declared type, texts differ only in case, or an Assign changes the input) follows one branch; another If or a Switch runs every branch and a note names it. A block rendered more than once gets `[n]` in its labels. "OSUI is not defined" and the like get "(not available in the preview; works in the published app)".
- The preview report has `scriptsRan`, `scriptErrors` (`node` and `message`, first 20, repeats once, a node that does not compile once, `errorsTotal` when cut; replaces `javaScriptErrors`), `skipped`, `stubbed` and `console` (first 20, 160 characters each, with `stubbedTotal` and `consoleTotal` when cut), `blocked` and `steps`. The dashboard reads `scriptErrors`.
- No network in the headless preview: a Content-Security-Policy blocks every load and fetch (fetch, XHR, images, fonts, remote scripts and stylesheets, Workers, frames); the runtime cancels navigations (also reloads that page code starts), form submits, `form.submit()`, links with a `target`, `window.open` and `<script type="speculationrules">`; and the browser runs with a proxy that does not exist, no name resolution, no background networking, no pings and no WebRTC outside the proxy. `blocked` lists what was stopped (`file://` and `data:` requests by kind). An Image widget with a remote URL no longer loads it.
- The browser gets 1 s after load plus every `--wait`, 50 ms per step and 2 s per asynchronous node and per `--eval` (at most 60 s), and is stopped 30 s after that; both runs of a screenshot share 150 s. A page that loops forever gives `scriptsRan: false` and a note; a page that did not finish names what was still running. The browser output is read as UTF-8.
- New preview options `--wait <ms>`, `--click <selector>`, `--type <selector>=<text>` and `--eval <js>`, repeatable, run in order after the lifecycle JavaScript and before the screenshot. They also run the browser without `--screenshot`.
- `oml preview --serve` shows a live preview at `http://127.0.0.1:<random port>/` with no key, and reloads it when the module file changes. It serves only that page, to GET requests with a local Host header (HEAD and other methods get 405), never in a frame, and writes no file. Its own live reload passes the navigation guard. In your own browser the page stops the same navigations (none of 31 tested kinds reached the network in Edge), but CSP does not stop navigation and your browser has network access. `--no-open` skips opening the browser. Ctrl+C stops it. It is refused inside `oml run` and the dashboard.
- An Expression widget shows a `+` join only when a part is text: `Count + 1` shows as `{Count + 1}`, not "31".

### Spec: block events, emails, data model and queries

- Block events (Reactive and Mobile). A block declares `events` (name, `mandatory` default true, `inputs`), fires one with the flow node `triggerEvent` (only in the block's own client actions), and a BlockInstance handles them with `"events": { "<Event>": "<action>" }` or `{ "action", "args" }`. A handler input with no arg gets the event input of the same name; any other unmatched handler input is refused. An instance without a handler for a mandatory event is refused, naming the event. Blocks also take `onParametersChanged`. `describe` shows events, `trigger` lines and instance handlers. New recipe `block-popup-event.jsonc` (a confirm popup block and a screen that handles it); the `list-search-paging` recipe and `spec.md` show the OutSystems UI Pagination `OnNavigate` handler (not tested: oml's tests do not use OutSystems UI).
- Reactive emails. `emails` creates an email in a UI flow (default `Emails`) with a required `subject`, `inputs`, `locals`, `widgets` and `styleSheet`. Only the widgets an email allows are accepted (Container, Expression, If, Image, Link, List, TableRecords, Text); others are refused at any depth. Traditional Web modules refuse `emails`. `sendEmail` now works in Reactive server actions: the model API cannot place the node in any action, so oml creates Service Studio's own send action `Send<Email>` once (inputs From, To, CC, BCC and the email's inputs) and the node becomes a call to it. Traditional Web `sendEmail` is unchanged. `oml preview` renders emails; `describe` shows the subject, widgets and Send Email nodes. New recipe `send-email.jsonc`.
- Entities take `indexes` (`name`, `attributes` in column order, `unique`), also on an existing entity (an additive change). New entities also take `identifier` (an attribute that replaces the default `Id`), `autoNumber`, `labelAttribute`, `orderByAttribute`, `isActiveAttribute`, `exposeReadOnly` and `updateBehavior` (`changedAttributes` or `allAttributes`). On an existing entity these options must equal what it has; apply refuses a change, also through `edits.set` (rule 5). Rule 5 now also covers auto number on an existing attribute and the multi-tenant setting of an existing entity. A unique index on an existing entity adds a warning: publish fails if production has duplicate values. On a new entity, an `Id` attribute in the spec sets the type of the default Id (before, it was ignored and listed as existing). `autoNumber` on a non-integer identifier is a problem (the model accepts it, the database cannot number it).
- Aggregates: `groupBy` items can be `{ "attribute", "as" }`. A computed group without `as` gets a valid name (`Year(Order.PlacedOn)` gives `YearPlacedOn`); before, the name was the text after the last dot (`PlacedOn)`). A taken group name is a problem instead of a silent model rename. New keys `groupFilters`, `groupSorts` and `groupCalculated` (after grouping), sort `dynamic`, and `fetch` (`atStart` or `onDemand`) on screen and block aggregates. `cacheInMinutes` (server action aggregates only) and `timeout` were already set through reflection; they are now checked as whole numbers and shown by describe. Group and index names must be ASCII identifiers; a default group name leaves out text literals and accents. Unknown keys in sort, group, join and attribute objects are refused by apply and reported by `spec check`.
- Data actions take `fetch`, `timeout` and `onAfterFetch`; screen and block aggregates take `onAfterFetch` (a screen action of the same screen or block, run after each fetch).
- New edit ops: `addToAggregate` adds sources, joins, filters, sorts, groups and calculated attributes to an existing aggregate; `setArgs` sets arguments of an existing call or navigation by parameter name. Change or remove aggregate parts with `set` and `delete` on their tree paths. Deleting a filter, sort or group of a grouped aggregate can drop its source (11.55.93, no validation error); oml refuses such a delete, and a delete of an aggregate's internal structure. `setArgs` and other `args` accept numbers and true/false.
- Reactive form validation: a client action can set `<Input>.Valid` and `<Input>.ValidationMessage`, and read `<Form>.Valid`. The old note in `spec.md` said this was not possible; it was wrong. The `form-with-validation` recipe now uses this standard pattern (no extra If and Container per input), its server action repeats every client check (name, email, age range), and the UI checklist names the pattern. A new self-test step checks the assignments, the read-only `<Form>.Valid`, and that oml leaves a Button's On Click Built-in Validations at Yes (the default).
- `oml spec check` knows `triggerEvent` (needs `event`), `sendEmail` (needs `email`, `from` and `to`), block `events`, `onParametersChanged` and `emails` (needs `subject`). New self-test step for block events, handlers and Reactive email.
- Add the `aggregate-on-demand-detail` recipe (master-detail with an on-demand detail aggregate), `tests/data-check.ps1`, `tests/data.json` and a self-test step for entity options, indexes, aggregate options, group by and the aggregate edit ops.
- New screens and blocks take `public`, so a block can be made public in the spec that creates it.
- An existing screen or block listed again sets a lifecycle handler (`onParametersChanged`, `onReady`, and so on) that it does not set yet, as `addParts` does; before, this was refused as a changed setting. The report lists each one in a new `changed` array (`onParametersChanged of block Badge -> SetX`). Changing a handler that is set is still refused (use `set`). On an existing Traditional Web screen or block, lifecycle keys and events are refused as when it is created (before, they were ignored without a word). `spec.md` shows how to re-run an action when a block input changes.

### Production rules

- Rule 4 (public signatures) is precise: no type change, no new mandatory input, no input made mandatory; no input change at all on a public Reactive or Mobile block or screen; an optional input (or making an input optional) is safe only on public server and service actions and Traditional Web blocks and screens; a new output is safe only on public server and service actions. Rule 3 (no renames or deletes) is unchanged.
- Rules: an existing block's events are contract elements (rule 3: no rename, no delete). A new event on an existing public block, a new mandatory event on any existing block, and making an existing event mandatory are refused (rule 4). The send action `Send<Email>` that oml creates is not public.
- Fixed: listing an existing entity, structure or static entity in a spec without `public` made it private, because a missing `public` meant false (1.3.0 and earlier). Consumers in other modules then broke after publish. Now a missing `public` keeps the element's own setting (also for actions and content files), and apply refuses making an existing public element private, through spec keys and `edits.set` (rule 4).
- Rule 4 is enforced for inputs and outputs on every path (creation lists, `addVariables`, `addParts`, `set`): on an existing public element apply refuses a new mandatory input, an input made mandatory, a type change, any input change on a public client action or a public Reactive or Mobile block or screen, a new output except on server and service actions, and a type change of an event input on a public block. Before, a listed public action could get a new mandatory input. Making an input optional stays allowed on server and service actions and Traditional Web blocks and screens.
- Rule 7: only a server action that becomes public needs the user's OK. Apply allows it, new or existing (private to public, through spec keys and `edits.set`), and adds a `PublicServerAction` entry to `newWarnings` with the hint "Ask the user. If they say no, remove `public` from the spec and apply again from the same source." More than 12 such server actions are named in one message. Every other element (entities, structures, static entities, blocks, screens, client actions, roles, and so on) may become public with no warning. Service actions get no warning, because other modules call them by design; exposed REST methods have no public setting. Public to private on an existing element stays refused (rule 4), now for every kind with a public setting: images, scripts, resources, themes and process activities too (before, an existing public image, script, resource or theme could be made private with `edits.set`). Images, scripts and resources listed again take `"public": true`. A block made public in the same spec may get a new optional event: rule 4 holds for blocks that were public before the apply. Rules 4 and 7 read word for word the same in `rules.md`, the Copilot instructions and the website; the README sums them up. Only `entity-with-crud` keeps public server actions; the other recipes keep them private, and recipes without a caller for them report `UnusedUserAction`. The `unused-action` fix in `oml check` says to ask the user before making an action public.
- A name the model would rename (a "name taken" problem) now names the element that holds it: kind, owner and a path that `describe`, `tree` and `edits` accept (checked by the write rules of element paths), for example `name taken by input parameter Status of block LatticeLoader (path MainFlow/LatticeLoader/Status)`. Before, the message said "by a generated CRUD action or another element". This covers creation lists, `addParts`, `rename` edits, `copy`, content files, static entities and their attributes, indexes, aggregate groups, REST integrations, references and aliases, emails, extensions, flow nodes, UI flows and exception handlers. A clash names a referenced element rather than a flow node that calls it, and a variable's problem names it after the label (`block LatticeLoader: local Status: name taken by ...`).
- A unique index on an existing entity is now a `UniqueIndexOnExistingEntity` entry in `newWarnings` (it was in `warnings`), so the agent explains it to the user.

### Speed

- Add `--timings`: a command that loads a module (`apply`, `inspect`, `describe`, `validate`, `install`, `new`, `census`, `tree`, `find`, `preview`, `openapi`, `architecture`, `check`) adds a `timings` object with milliseconds per phase (`startup`, `serviceStudioInit`, `load`, `rules snapshot`, `save scratch`, `build logic`, `save`, `reopen`, `json`, ...). `oml run --timings` adds it to every step. The commands that run without Service Studio (`spec`, `doc`, `doctor`, ...) refuse it with exit 2. Without the option the output does not change. `skill/reference/commands.md` lists the phases.
- `apply` skips the scratch save and reload of the data model when the spec has only logic keys (actions, blocks, screens, edits, REST, timers, processes, variables, system events, emails, locales, translations, folders, `tidyFlows`). The data phase then changes nothing, so the reload gave the same model. It saved 1.3 to 1.7 s per apply on the measured modules (the reload, and the slow first read of the reloaded model in flow layout). A spec with any data key reloads as before.
- In `oml run`, `apply` takes the module that an earlier step left open (same file, not changed on disk) instead of loading it again, when the file has the same write time, length and SHA-256 as when it was loaded. The module leaves the cache, so a later step that reads the source loads the file again. The scratch module of the data phase is now closed at the end of the apply; before, it stayed open for the rest of an `oml run` or a dashboard session.
- `install` loads the staged file once. It writes the validated bytes to the target and checks the target's SHA-256 against them, instead of loading the same bytes a second time (0.4 to 0.8 s on the measured modules). A read-only target is refused before the backup. A write that fails and leaves the target unchanged (a file another program holds open) says `Nothing installed` and keeps the backup; a write that changed the target restores the backup and says so.
- Reflection lookups (element names, properties, methods, widget and node types) are cached per type. A from-scratch build of 150 entities with 300 server actions, 300 screens and 51 blocks was about 4 s faster in the first measurement (29.9 s to 25.6 s); later runs on a busier machine showed 32.2 s to 29.9 s.
- The launcher runs without dynamic PGO (`TieredPGO` false): every command is a short process, so it only added JIT work. Measured 7 to 18 percent faster per command.
- Measured on the biggest real module found (2.3 MB `.oml`) and a synthetic module (2.8 MB, 41,000 objects), lowest of 3 runs, same machine. Apply with logic only: 5.6 s to 4.4 s (real), 8.2 s to 5.8 s (synthetic). Apply with data and logic: 6.1 s to 5.3 s, 8.4 s to 7.5 s. Install: 2.9 s to 2.4 s, 3.6 s to 2.7 s. An `oml run` of inspect, describe, apply, validate and apply on the synthetic module: 13.9 s to 9.0 s. About 1.5 to 2 s of every command is Service Studio's own start-up (`serviceStudioInit`), which oml cannot shorten; `oml run` pays it once.

### Fixes

- Fixed: the first model command on a Service Studio build not checked yet (after an update or a first install) never ended. It printed `running self-test...`, then used more and more memory. The self-test's `oml run` step started the self-test again inside itself, without end (1.2.0 and 1.3.0). The self-test now runs once. It also has a time limit of 10 minutes: past it, oml stops with exit 2 and an error that says what to do, instead of waiting forever. In `oml dashboard` the limit fails the command with that error instead, and the dashboard refuses model commands until it is restarted, so a page stays served.
- Fixed: JSON output lost or broke non-ASCII text. oml wrote stdout in the console code page (often 437 or 1252), so curly quotes in module text (such as the OutSystemsUI Licenses block) became a plain `"` and made the JSON invalid, and other characters (Georgian, many accents) became `?`. JSON on stdout is now pure ASCII (`\uXXXX` for every character above U+007F): valid and lossless in every shell and code page. `--pretty` in a console window shows the real characters. A console window gets UTF-16 text, and redirected text output is UTF-8. `oml run -` reads stdin as UTF-8. oml's own text (usage, `oml doc`, `oml spec`) is pure ASCII. See "Output encoding" in `commands.md`.
- Fixed: a spec string with a lone surrogate escape (such as `\uD800` without its pair) ended `oml apply` with an unhandled .NET exception. `apply`, `spec check` and `oml run` now report it as a problem with its path.
- Fixed: the `owner` of a sample in `newWarnings` was missing in a standalone `apply` (it was read after the reopened module was closed). It now shows, as it did inside `oml run`.
- Fixed: `apply` with a spec file that does not exist crashed with a .NET error; it is now a usage error (exit 2) that names the file.
- Fixed: `describe X` failed with "ambiguous path 'X' at 'X'" when a screen, block, flow or nested element had the same name as another element, also when only one of them was this module's own top-level element (for example a screen `Login` and the `(System)` action `Login`). This module's own top-level element now wins, then a referenced element, then the shallowest nested one. A path that is still ambiguous lists every candidate with its kind and an exact path that works in `describe`, `tree` and `edits` (`Screen:Sector, ServerEntity:Sector`). See "Element paths" in `commands.md`.
- Paths that used to resolve silently by depth are now refused as ambiguous, with every candidate listed: an entity and a screen of the same name, a flow and a screen, a block and a screen, a server and a client action of one reference (`(System).ListSort`). A first part that matches this module's own top-level element no longer falls through to a nested or referenced element when that element lacks the rest of the path: `Dashboard/Title` with a screen `Dashboard` fails instead of changing `Home/Dashboard/Title`, and `Customer/Name` with a screen `Customer` no longer reaches the referenced entity's attribute. `edits` refuse elements of referenced modules. A path that changes the module (`edits`, `folders`, `tidyFlows`, `globalExceptionHandler`) must name each part exactly: `Save/Note` is refused when two actions are named Save, even if only one has Note, with the paths of both.
- Fixed: `Kind[i]` paths of flow nodes, switch conditions and action or block instance arguments, `tree` child order, and `describe`'s order of exception handlers changed between loads of the same module. They now follow a fixed order (conditions in their order, arguments in parameter order, other nodes by their key).
- Fixed: `describe --history` of a `(System)` structure (such as `Attachment`) failed with "Operation is not valid due to the current state of the object", and of the `Registered` or `Anonymous` role with "The method or operation is not implemented". These elements keep no history; they now get none.
- Fixed: `inspect` of a Service module ended with a .NET stack trace (the module JavaScript getter throws there).
- Fixed: `describe` of a referenced block or script failed with "Specified method is not supported", and `tree` of one ended with a stack trace. A referenced element's body is not read now.
- Fixed: a file that is not a module ended every command with a stack trace. It is now `{"error": "Cannot read <file>: it is not a valid .oml module (...)."}` with exit 2.
- Readers print what they can read: `describe`, `inspect`, `tree`, `find` and `census` leave out a part the model cannot read (a widget, node, property, row or reference) and list it in `"unreadable": [{"part", "reason"}]` instead of failing the command.
- Fixed: `inspect` listed elements in a different order on each load of the same module (content images, scripts and folders, blocks, screens, site properties, actions, and the rest). Every list is now sorted by name (ignoring case), so the output is the same on every load. This changes the order of the lists, not their content.
- Fixed: `install` of a file that is not a module ended with a stack trace, and `oml run` and the dashboard showed a raw .NET error for it. All now say `Cannot read <file>: it is not a valid .oml module (...)` with exit 2.
- Fixed: when `replaceWidgets` was refused because a removed widget is used in an unnamed widget, the "used by" path did not resolve, or named another widget. It is now a path that `tree` and `edits` read as that widget (`Home2/Container[1]/Container[0]/Expression[0]`). Element paths also find unnamed widgets under unnamed containers.
- Fixed: a name taken by a widget of the same screen or block gave the "not found by oml" message; it now names the widget and its screen (`name taken by input NameInput of screen Home (path MainFlow/Home/Box/NameInput)`).
- Fixed: a new warning whose id and message match a warning the source already had (for example a second `UnusedUserAction`) could show the old element in its samples. New warnings are now told apart by their detail too.
- `describe` lists action and screen parameters in model order (the order Service Studio shows; a function is called by position), not by name. This changes `describe` output for elements whose parameters are not in name order.
- Fixed: a known command with missing arguments (`oml describe`) printed the whole usage; it now prints that command's lines.
- `oml dashboard`: after a self-test past its limit, every later command is refused before it touches the model, also the launcher commands (`doctor`, `spec`, ...).
- Fixed: `"mandatory": false` on an input (actions, screens, blocks, block events, emails) was ignored, so every input was mandatory. An explicit `true` or `false` is now set. Without the key, an input stays mandatory, the model default, as before; `spec.md` said the default was false, which was wrong. The detail template's `<Entity>Id` input is now optional, as documented.
- Fixed: a screen or email whose UI flow name was taken (for example by a referenced module's `MainFlow`) was created in a renamed flow (`MainFlow2`) while the report said `flow MainFlow`. Apply now refuses it and names the free-name fix.
- Fixed: a widget, node or handler argument that is not a string, number or true/false (`"Id": [5]`) now gets a clear message instead of a .NET error. A number or true/false is used as the expression (`"Id": 5` is `5`). `events` on a widget that is not a BlockInstance is refused instead of ignored.
- Fixed: a delete edit that the model fails on (for example a source, or an aggregate attribute a group sort uses) ended `oml apply` with no JSON report. Any model failure in a build step is now a problem in the report.
- Fixed: an existing element listed in a creation list ignored changed values without a word (a new block event was dropped, `public` or a new attribute length did nothing). Now new parts are added under the same rules as `addParts` and `addVariables` (attributes, static records, action and screen inputs, outputs and locals, screen actions, aggregates, data actions, block events, REST methods; parts added to an existing screen are listed in `created`), and a setting the spec gives that differs from the module is a problem that names the key and the edit op to use (also for roles, site properties, timers, REST methods and client and session variables). Expressions are compared without case and spaces outside text literals; style sheets after comments and spaces are removed; screen access after the roles the model adds by itself. An existing flow is compared by node names and count (comments and the model's unnamed nodes do not count). A restated screen or block aggregate is compared by sources, `maxRecords`, `fetch`, `timeout` and `onAfterFetch`; a new input of an existing event is added. Widgets, placeholders, layout and processes are not compared: `warnings` names them and the op that changes them. UI settings (`styleSheet`, a text `title`, `requiredScripts`), unset lifecycle handlers and `public` are applied instead, as described above. A `systemEvents` entry that already calls the same action is reused. A creation-list spec applied again on its own result saves and changes nothing; `tests/reapply-check.ps1` checks this for every fixture and recipe.
- Fixed: `oml check` named a Refresh Data node in `server-call-in-client-event` as an empty name; it now says `Refresh <source>`.
- Fixed: `oml <command> --help` printed the whole usage; it now prints that command's lines (`oml check --help`), also for the commands that run without Service Studio (`font`, `doctor`, `setup`, `image`, `dashboard`).
- Fixed: `oml spec dataActions` opened Traditional Web UI. `dataActions`, `aggregates`, `locals`, `inputs`, `dynamic`, `unique` and `index` now open their sections.

### Commands

- `oml tree` prints at most 250 parts; a part whose children are cut has `more` (their count), and the output has `truncated` with how to narrow it. New `--depth N` prints N levels under the element. Before, one big screen printed 323 KB. The edit-existing-flow recipe and `commands.md` show `oml tree <module.oml> <Screen>/<path> --depth 2` for `replaceWidgets` paths.
- The apply report's `next` says to run `oml review <source> <staged> --md <new .md>`, show it, and ask before `oml install`. The `next` list of `oml test scaffold` ends with that review.
- Element paths: `Kind:Name` (`Screen:Orders`, `Entity:Orders`) selects by kind in every part, and `Module.Name` (`Billing.GetInvoice`, `(System).Login`) now works in `tree` and `edits` too, not only in `describe`. When a part matches several elements, the ones under which the rest of the path resolves count, so `Admin/Users` finds the screen in the flow `Admin` also when a screen is named `Admin`. `find` adds a `path` to each match.
- Add `oml check`: AI Mentor-like findings from module files for a module, a folder of `.oml`/`.oap` files, or `--app`, in seconds. 35 rules in four categories (28 for one module, plus the 7 `oml architecture` findings when there are several modules), each with an id, a severity (oml's own default; the docs publish none), a plain-English detail, a fix and the AI Mentor pattern name where one has the same meaning. It covers a subset of AI Mentor and does not replace it; `skill/reference/commands.md` lists the covered patterns and what is not covered. `oml check --init-rules` writes a team rules file (on/off, severity, thresholds, ignore globs with a reason); `--baseline` marks findings `new` or `existing`; `--fail-on high|medium|low` sets exit code 1 (only new findings with a baseline); `--json` and `--out` write the report and an offline HTML page with filters and a light and dark theme. Exposed REST APIs without authentication are an opt-in rule, off by default. `check` also runs inside `oml run`. Where Service Studio has its own warning for a pattern (unused actions and queries, server requests in client loops, several server requests on one path, SQL injection), the rule reports that warning. Inputs that cannot be read and rules that fail are listed in `summary.skipped`; with `--fail-on` they give exit code 2. `--layers` works as in `oml architecture`.
- Add `oml review <before.oml> <after.oml>`: what changed between two versions of one module, for a person to approve. A reference lists the screens and blocks it uses by name, also when they sit in the producer's UI flow (`now uses block FinalResult, block BDDStep`). The Markdown summary says `1 risk` and `1 new check finding` for one. Elements are matched by the model's GlobalKey, so a renamed element is a rename and an element deleted and made again with the same name is `recreated`. Changes are grouped by top element and area (data, logic, UI, integrations, roles, settings, references) and said in plain words: attributes, indexes, records, parameters, flow steps added (with the steps before and after), removed, renamed or moved, changed conditions and expressions, connectors that point to another step, aggregate parts, SQL, REST methods, roles, site properties, timers, processes, widgets at a summary level, and style sheets and scripts as a size. Risks come from the production rules code that `apply` uses, each with its rule number: deletes, renames, broken public signatures, public made private, attribute and entity setting changes, unique indexes on existing entities, data-changing SQL, Anonymous access, removed screen roles and new public server actions. New findings are `oml check` on the after file minus the before file (`--rules` applies a team rules file). Stdout is compact JSON with the counts first and capped lists; `--md` writes Markdown for a pull request, `--out` an offline HTML page (light and dark), `--notes` short release notes for testers. Every report says: "Logic bugs are not covered; 0 findings does not mean the code is correct." It runs inside `oml run`. The skill's Report step (and the Copilot file) runs it before asking to install. It also covers static record values, a new or newly mandatory event on a public block (rule 4), Registered added to a screen and Expose Read Only set to No on a public entity (rule 7), and info entries for an added screen role and a delete rule changed to Delete (cascade deletes). Secret site property values are never printed, a change in white space only says so, and `--md` and `--out` show the changed lines of SQL, CSS, JavaScript and long expressions.
- Fixed `oml architecture`: a module with the `_CW` suffix (core widgets) is a Core module, not an End-user module. Use `--layers` to change it.
- Rework the `oml architecture` page. Layers are fixed bands. Inside a band, modules that use each other are on separate rows (up to 3 levels, 6 cards per row), and up to 12 top-down and bottom-up sweeps order each row to reduce edge crossings. Lines run in the gaps between rows, and parallel dependencies between the same two modules are one line with a count. Above 30 input modules the page opens on an application view (one level per band, 4 cards per row; click an application to open it), weak lines are hidden (toggle **Weak links**), and external modules are one collapsible **Platform** box (lines to it are drawn only when it is open). An empty layer is a thin band. A loose `.oml` uses its module names as the page title. The dark theme is neutral grey. Findings show as a red dot with a count; a merged line says how many of its dependencies are findings. The page fits a phone width and prints as one diagram. The JSON has a new `layout` object (`crossings`, `ranks`). Tests: page checks for 18, 100 and 300 modules, a page-versus-CLI crossings comparison on cycles, wide layers, arcs, duplicate names and random graphs, a crossings baseline (`tests/architecture-baseline.json`), a 390 px check, and the layout self-test.
- `oml architecture` follows the OutSystems docs for dependency strength. Server and client actions, blocks, themes, scripts, images, resources, roles and processes make a dependency strong. Entities, static entities, structures, service actions and screens alone are weak. Before, entities, structures and service actions counted as strong, client actions, themes, scripts, images and roles as weak, and referenced processes were not read at all. Edge elements now name screens (`Screen`) and processes (`Process`). The page legend, the sample and the demo page follow.
- `side-reference-enduser` now fires for any reference between two EndUser modules, strong or weak, except one that uses only screens (screen destinations are weak links). Before, it fired only for strong references.
- Add change history to the read commands. `describe --history` adds a `history` object (`createdBy`, `lastModifiedBy`, `lastModifiedDate`, `lastMergedBy`, `lastMergedDate`; empty values left out) and a last text line `Changed by <name> on <date>; created by <name>`. `inspect --history` adds `lastModifiedBy` and `lastModifiedDate` to each listed element, and `inspect --changed-since <yyyy-mm-dd>` keeps only elements modified on or after that day. Dates are ISO 8601 without a time zone, as the model stores them. A filtered `inspect` also prints `changedSince`; `--changed-since` with `--only references` is refused. Without the options the output is unchanged, also with `--pretty`. A module built by `oml` has no history; Service Studio sets it when a person edits. A spec cannot write the history fields: they are refused.
- `oml describe` shows entity indexes and non-default entity options, named groups, `[dynamic]` sorts, `[on demand]`, cache and timeout. `oml tree` no longer stops on an aggregate with a group-level filter.
- Add `oml setup [--remove | --status]`: Windows Explorer right-click entries for the current user (HKCU only, no admin). Fonts: convert to WOFF2. Images: optimize (WebP for raster, SVG for SVG). `.oml` files: OpenAPI, open in the dashboard. Folders: convert all fonts, optimize all images (into a new subfolder), architecture report. Outputs never replace a file, Explorer shows the result, and failures show a message box and go to `%LOCALAPPDATA%\oml-cli\setup.log`. `--remove` deletes only keys that oml marked as its own; a key with an oml name that oml did not make is never changed.
- Add `oml dashboard --module <file.oml>`: opens the Module explorer with that module.
- `oml api` with no name prints its usage and the most useful type names (exit 0); before, it printed the whole usage. A name that matches no type is tried with an `I` before its last part, then exits 2 and lists up to five close type names (the typed model API and plugins first) or says there are none; before, it printed `[]`. Names match in any case.
- Fixed: `oml find` reported the kind of an image as `mage`.
- `oml check` has 4 new rules. `render-assign` (Performance, medium) reads Service Studio's Potential Loop warning for an OnRender handler that changes screen or block data, and points at the handler; a one-time flag guarded by an If is also warned. `self-refreshing-aggregate` (Performance, medium) reads the Potential Loop warning `SelfRefreshingAggregate` (an On After Fetch handler that refreshes its own aggregate, database or local storage) and points at the aggregate. `escape-content-off` (Security, AI Mentor "JavaScript or HTML injection") reads Service Studio's HTML Injection warning on a Traditional Web Expression with Escape Content = No; fixed text and values inside the Encode functions are not warned. `client-variable-secret` (Security, medium: names only) finds a Text client variable with a secret-looking name, with the same names as `site-property-secret`. `tests/check-check.ps1` fixtures and a self-test step cover each one, with clean cases.
- Add `oml test scaffold <module.oml> <ServerAction>... --bdd <BDDFramework.oml>`: writes a spec for BDDFramework test screens of public server actions, to apply to a separate Reactive test module (best made from the "BDD Framework Client Side" app type and saved with `oml pull`; `oml new` is the fallback). Per action: a screen in `TestFlow` with a happy path, one scenario per user exception the action raises and one per mandatory Text or identifier input left empty; each with Given, When and Then screen actions bound to `BDDStep` blocks, `AssertTrue` checks, and `FinalResult`. Test values are TODO values that compile; checks with no value to compare start as `False` and fail until written. The block inputs, placeholder, step event and assert action are read from the `--bdd` file, and a file that does not fit is refused with what was found. It tests server actions through BDDFramework Client Side, one request per call; the documented server-side setup (Traditional Web) is not supported yet and a Traditional Web framework module is refused. All arguments are checked before the spec is written, and it never changes the modules it reads. Unverified against the real BDDFramework: oml's tests use a stand-in with the documented block names, and the report says `"verified": "stand-in only"`. New recipe `bdd-test-screen.jsonc`; `testing.md` now explains the command instead of the unverified template.

### Knowledge and skill for agents

- `skill/SKILL.md` and `skill/copilot-instructions.md` have a new section "Writing to the user": plain technical English for chat replies, reports and summaries (ISO 24495-1, ASD-STE100 style). Conclusion first. Instructions have 20 words or fewer, descriptions 25 or fewer. Paragraphs have 6 sentences or fewer, lists 5 items or fewer. The section is the same in both files; `tests/doc-check.ps1` checks this. To keep SKILL.md and `rules.md` under 2,700 tokens, SKILL.md lost lines that other places already give (the `OML_SERVICE_STUDIO` hint, the Model API pointer, reasons in brackets).
- Add `oml doc --search "<words>" [--top N] [--in <folder>]`: lists the 3 most likely sections, each with the command that opens it. It searches every doc topic (split into sections, table rows and the rules of `rules.md`), every `warnings.md` row, the spec sections and key index, every recipe's header and keys, and every usage line of `oml --help` (kind `command`, so `oml image` is found for "convert png to svg" or "make a favicon"). Each hit has `kind`, `title`, `open` (the exact `oml doc`, `oml spec` or `oml warn` command, `oml <command> --help`, or the recipe path), a short `snippet` and `score`; every hit opens a different place; about 200 tokens for 3 hits. The engine is local and deterministic: BM25F over title, keys and text, camelCase and snake_case split with the joined form kept, light stemming, stop words, a small OutSystems synonym map (popup/modal/dialog, fetch/aggregate/query, role/permission, ...), typo fixes on the word as typed, and an exact key, id or title first (singular or plural; a spec key before a warning, a spec section, a recipe and a doc section). `--in` searches a folder of your own markdown instead (links skipped, at most 2,000 files and 20 MB). `oml spec --search` searches only the spec. Synonyms apply only to words that are rare in the docs. A glossary (`src/SearchGlossary.cs`, written by walking the concepts the docs name) maps everyday developer words to OutSystems concepts: table and column to entity and attribute, page to screen, modal to popup, enum to static entity, cron to timer, i18n to translations. Page and paging, locale and local, date and .dat no longer share a stem (`oml doc --search-stems`, reviewed in `tests/search-stems.txt`). A result with no strong match has `"weak": true` and a hint to rephrase with OutSystems terms or open the top hits. Benchmark: `tests/search-bench.json`, checked by `tests/search-check.ps1`; results on blind4, 60 new blind queries in everyday words: the right place is the first hit for 54% of the 56 answerable queries and in the top 3 for 73% (MRR 0.65; BM25F alone 41% and 64%, grep 27% and 48%). Before the `command` entries were added, blind4 gave 59%, 75% and MRR 0.68; the entries were checked on the other sets only, and blind4, measured once after that, dropped. Queries with an OutSystems word do best. The weak flag marked all 4 unanswerable queries and 9 of the 56 answerable ones. The earlier sets (tune, held, blind2, blind3) were used for tuning, so their higher numbers (MRR 0.81 to 0.92) are not a fair measure.


- `oml doc rules` prints `skill/rules.md`; each rule is a search entry of its own (`oml doc --search "rule 2"`).
- `oml warn` ranks its closest ids with the same engine, and lists an id only when its row holds at least half of the query's words; otherwise it says there is no close match.
- Add `oml find <module.oml> --text "<words>" [--top N]`: the module's own elements ranked by name, description or kind, and the text inside them (expressions, SQL, labels, scripts), each with a path that `describe`, `tree` and `edits` accept and `why` it matched. Once the module is loaded, a search takes 0.1-0.9 s on a 2 MB module.
- `oml run` steps may now be `doc` (also `--search`) and `warn`, so a read step and a doc search take one call.
- Recipes `bdd-test-screen`, `edit-existing-flow` and `references-from-producer` start with a line that says what they build, so search finds them.
- `warnings.md`: `UnusedElement` has its own row, for a JavaScript node input the script never reads or an output never assigned. `security.md`: API keys, tokens, passwords and other credentials of external services go in secret site properties.
- SKILL.md and the Copilot file, Report step: add `["review","<source.oml>","<staged.oml>","--md","<new path>.md"]` to `preview.json` (or run it alone), show the `.md`, and remember that 0 findings does not mean the code is correct. The default load is 2,700 tokens.
- Knowledge for agents: new short reference files in `skill/reference/`, in our own words from the OutSystems 11 docs: `ui-reactive` (lifecycle, block events, forms, tables, CSS, responsive, accessibility), `osui-patterns` (OutSystems UI blocks: inputs, placeholders, events), `data-rules`, `logic-rules` (with a built-in function table: aggregate-safe and client-safe), `security`, `rest`, `processes-timers-email`, `architecture-rules`, `warnings` (validation message id, title, cause and fix; environment messages to stop on) and `traditional-to-reactive`. The troubleshooting rows of `SKILL.md` moved to `troubleshooting.md`.
- Add `oml doc [<topic>[#section]]`: lists the topics, prints one topic or one section. Add `oml warn <id | title words>`: prints the matching rows of `warnings.md`. Both run without Service Studio; unknown or ambiguous names exit 2 with the closest matches. Where `oml apply` cannot do a step (sort attributes, secret site properties, REST authentication and callbacks, widget HTML attributes), the docs say to ask the user to do it in Service Studio.
- `apply` and `validate` reports add `hint` (the fix from `warnings.md`, naming the spec key or the manual step) to each grouped error or warning whose id the file lists; other entries have no `hint` field, also with `--pretty`, such as `ConsecutiveServerInteractions` or `NoErrorHandlingInFlow`.
- `SKILL.md` is short: the default load with `rules.md` drops from about 7.1k to about 2.7k tokens. The spec key table moved to the "Spec keys" section of `spec.md` (`oml spec` and `oml spec schema` read it there); troubleshooting moved to `oml doc troubleshooting`.
- Add `skill/reference/testing.md`: BDDFramework test knowledge for agents (test module layout, Given/When/Then screen actions, testable design, how tests run) and an unverified spec template for a BDD test screen. Docs only; oml cannot install the Forge component.
- `oml warn PublicServerAction` and `oml warn UniqueIndexOnExistingEntity` explain oml's own warnings; the `hint` in apply reports comes from the same rows. The UI checklist says to read `steps[].ok` after preview interaction steps, and the website mentions `--timings`, the preview steps and `--serve`.
- `troubleshooting` has a section on symptoms in the running app: where client and server errors show, `LogMessage`, slow calls (over 200 ms by default) and the LifeTime Slow Calls view. `security` adds Escape Content (Traditional Web), the deprecated `VerifySqlLiteral`, JavaScript role checks that only shape the UI, and no private data in screen fetches; its size budget is 800 tokens (troubleshooting: 1900). `testing` adds test levels (unit, integration, end to end) and the denied-path scenario.
- New recipe `loading-empty-error-states.jsonc`: a list screen with a failed state (Retry runs Refresh Data), a loading state and an empty state, without OutSystems UI; its header shows the OutSystems UI Alert and BlankSlate blocks. `recipes-check` and `reapply-check` apply it.
- `SKILL.md` and the Copilot file: never claim a command ran or passed unless you saw its output. The default load stays under 2.7k tokens.
- New topic `oml doc best-practices`: the OutSystems 11 best practices the other topics did not hold (data model, queries, server logic, Reactive and Mobile screens, JavaScript, Traditional Web viewstate, Mobile and a short offline sync note, keyboard access), in our own words, marked where `oml check` finds them. `SKILL.md` step 1 and the Copilot file chain it into the read call when a task adds entities, screens or flows that no recipe covers; the default load does not grow. `processes-timers-email` adds Conditional Starts and reports on process steps; `security` adds that client variables never decide access. `ui-reactive`: OnAfterFetch may start a dependent local storage fetch, but chained server fetches go in one data action. The OutSystems docs disagree here: the mobile best practices page says to merge server fetches chained through On After Fetch into one data action, while the AI Mentor pattern "Non-optimized local data fetch" and the lifecycle events page put a dependent fetch in On After Fetch. The fix text of the `oml check` rule `self-refreshing-aggregate` says the same. The timer examples in `spec.md` and the `timer-role-site-property` recipe name their actions `Timer_...`. `doc-check` checks that the SKILL.md Topics line names every topic.

### Tests

- Add `tests/selftest-check.ps1` (alone lane, with `selftest`): it removes the current build from its own self-test record (the test-only `OML_SELFTEST_RECORD` names that file, a relative path from the working folder, so `oml` processes that run at the same time keep the machine-wide record), checks that `oml new` runs the self-test once and ends, checks the time limit (`OML_SELFTEST_LIMIT_SECONDS`, for tests only) on its own and in `oml dashboard` (the command fails, the dashboard keeps serving), and puts the record back.
- Add `tests/timings-check.ps1`: `--timings` phases and unchanged output, the skipped reload with the same result, `install` (hash, backup, read-only target), `apply` in `oml run` on a module a step left open, and a missing spec file.
- Add `tests/paths-check.ps1` (same-name elements the model accepts: each listed candidate path works in `describe`, `tree` and `edits`, every element apply creates resolves by its `find` path, `replaceWidgets` reads its `at` path by the same write rules as `set`, and `inspect` lists are sorted and the same on two loads) and `tests/readers-check.ps1` (a Service module, `(System)` history, referenced blocks, a file that is not a module), and a self-test step for unreadable parts.
- Add `tests/ui-update-check.ps1`: block CSS changed three times in a row, screen, theme and email CSS, title and scripts, `replaceWidgets` on a form, a block, a placeholder and an If branch, re-apply, and file values with `spec check`, multi-spec apply and `oml run`.
- Add `tests/preview-js` (a chart block with a small library, chart code, async and lifecycle nodes; a broken block; flow branches, navigation, slow async nodes, a loop and a block shown twice) in `preview-check`, with a local listener that no request may reach, and self-test checks for scripts, lifecycle order, If conditions, script escaping and the no-network policy.
- Add `tests/encoding-check.ps1` (JSON output in several shells and code pages, ASCII embedded docs and usage text, UTF-8 for redirected text), `tests/public-check.ps1` (rule 7 and the public setting for every kind with one), `tests/clash-check.ps1` (each "name taken" message names the holder with a path that works) and `tests/api-check.ps1` (`oml api` usage, closest names, no silent empty result).
- Add `tests/doc-check.ps1`: topics, sections, lookups, size budgets, links in `skill/`, and the `hint` on a real apply.
- Add `tests/test-scaffold-check.ps1` (alone lane: it runs a preview) with the stand-in `tests/bdd-standin.json` and `tests/bdd-producer.json`: clean apply and re-apply, describe, preview, refusals, stand-in variants that do not fit (and a renamed event that does), a test module that already has a `TestFlow`, read-only modules, and the recipe equal to the scaffold output; and a self-test step for the scaffold.
- Add `tests/check-check.ps1` (fixtures `tests/check-*.json`: every rule once on the bad module, none on the clean ones; rules file, ignore, baseline, `--fail-on`, several modules, input errors), `tests/check-page-check.ps1` (headless browser, both themes) and a self-test step for the model properties and warning ids the rules read.
- Add `tests/review-check.ps1` (fixtures `tests/review-before.json` and `tests/review-after.json`: one change in every area, renames, risks, new findings, the four outputs, `--rules`, `oml run` and input errors; with `-Page`, the HTML page in a headless browser in both themes, as the alone-lane unit `review-page-check`) and a self-test step for the risks that `apply` refuses (made through the model API: an entity rename, a deleted entity, a longer attribute, a public action made private or given a mandatory input, data-changing SQL, Anonymous access, a moved step).
- Add `tests/history-check.ps1` and a self-test step for the history fields.
- `tests/setup-check.ps1` checks install, status, a second install, remove and the refusal of foreign keys under a throwaway registry key, that real `HKCU\Software\Classes` keys do not change, and every right-click action without UI.
- Add `tests/reuse-check.ps1` (one case per element kind for listed existing elements, and rule 4 through creation lists, `addVariables`, `addParts` and `set`) and `tests/reapply-check.ps1` (every fixture and recipe applied twice). `tests/recipes-check.ps1` runs `oml check` on every recipe result and expects no new finding; the recipes now describe their public elements.

## 1.3.0

- Add `oml dashboard [--port N] [--no-open]`: a local web dashboard for developers, with a light and dark theme. Pages: setup check (`doctor`) and Service Studio status, module explorer (`inspect`, `describe`, `find`, pull from Service Studio), preview gallery with the UI checks, prompt builder for agent tasks, recipe gallery, font and image conversion with downloads, OpenAPI export with a form for the `<FILL:` placeholders, architecture pages, agent activity from the usage log, a command cookbook, the production rules and UI checklist, and browser-only developer tools (JSON, spec check, Base64, URL, JWT, GUID, Unix time, diff, regex, colour contrast, CSS). Every action shows its CLI command.
- The dashboard listens on 127.0.0.1 only and needs a random key in every request; it checks the Host and Origin headers, and has no endpoint that installs, publishes or refreshes references. `oml-dashboard.cmd` next to `oml.exe` starts it with a double-click.
- `tests/dashboard-check.ps1` checks the dashboard's security rules and endpoints and takes light and dark screenshots of three pages.

## 1.2.0

- The skill has one fixed "Standard loop" for agents: read in one `oml run` call, `spec check` and `apply --describe-created` in one call, one preview call per screen, a 4-8 call budget, and no unexplained new warnings. Measured on a 24-component task (Haiku 5.5, 3 runs each): 55% lower cost and 42% fewer turns than 1.1.0.
- Add 5 recipes: form with validation, dropdown from a static entity, list with search and paging, exposed REST API, role-protected screen.
- Add `tests/bench/`: a harness to re-run the oml vs OutSystems MCP benchmarks (single agent or swarm, any model), with `verify.ps1` to check results the same way every time.
- `skill/reference/spec.md` lists known Reactive model behaviour found while building the recipes.
- Use Service Studio's menu name "Edit > MCP Server" everywhere.

- Add `oml run <steps.json>` (or `-` for stdin): runs several read and change commands in one process, so Service Studio loads once and a module that was only read stays open. The output is one JSON with each step's own output, exit code and time.
- Add the opt-in usage log: `OML_LOG=1` (or a file path) appends one local JSON line per command with the command, exit code, time, output size, module file name and the first failure message. `oml log summary` shows count, failures, median time and top failures per command.
- `tests/regress.ps1` runs its checks in parallel (4 at a time, each in its own folder and process); the checks that need a quiet machine run alone after them. `src/Core/Cli.cs` is split into `Commands.*.cs` files.
- Add `apply --describe A,B,...` and `--describe-created`: the report holds `describe` output for the named or created elements, so one call builds and shows the result. Unknown names go to `describeErrors`.
- `describe` takes several element names in one call and returns an array (one name keeps the single-object output).
- `inspect --only` takes several comma-separated groups in one call; documented with an example.
- Spec errors teach: a misspelled key or node kind gets a `did you mean` hint, and a wrong value type gets a short correct example. Unknown keys at typed spec levels are now refused instead of silently ignored.
- `apply` takes several specs before the output (`oml apply src.oml a.json b.json out.oml`): merged in order, conflicts refused naming both files, report lists `specs`.
- Add `oml spec [<key>]`: prints only the reference for one spec key or flow node kind (embedded in `oml.exe`, no Service Studio needed), so agents read 15-60 lines instead of the whole `spec.md`.
- Add `oml spec check <spec.json>`: checks keys, value types, required fields, node kinds, edit operations and flow targets in milliseconds, with the path of each problem; the key list comes from the `Spec` records, so it follows `apply`.
- Add `oml spec schema [--out spec.schema.json]`: JSON Schema (draft 2020-12) for spec files, for autocomplete and live errors in VS Code.
- Add `oml pull`: save the module open in Service Studio (11.55.93+) to an `.oml` file, without changing the open module.
- Add `oml doctor`: checks Service Studio, .NET, the model API, the MCP server, the browser and PATH, and says what to fix.

## 1.1.0

- Add `oml preview`: render one block or screen to a static HTML file, with optional headless Edge/Chrome screenshots, script error capture and six automatic UI checks.
- Add `skill/reference/ui-checklist.md`, the checklist and preview loop every agent must follow for UI work.
- Rewrite the README: shorter, with benchmarks, agent use, rules, and what agents and people each do.

## 1.0.0

- Build and change modules from JSON specs using the installed Service Studio model API.
- Read module contents and logic with `inspect`, `describe`, and `find`.
- Enforce production rules for existing elements, entities, attributes, and data-changing SQL.
- List, extract, and pack application packages; inspect and create extensions.
- Publish modules and refresh references through Service Studio.
- Export exposed REST APIs as OpenAPI 3.0.3 JSON.
- Report module architecture, dependencies, layers, and findings in HTML and JSON.
- Convert fonts to WOFF2 and convert, resize, and optimize images.
- Strip CSS and JavaScript comments while preserving license notices.
- Include an agent skill with rules, command references, and recipes.
