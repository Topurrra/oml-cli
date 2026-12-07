# oml commands

Full usage and details for every command. [SKILL.md](../SKILL.md) has the short table.

#### CLI usage

The following block matches the usage constant in `src/Core/Cli.cs`. `oml help --all` (also `oml --help --all`) prints all of it, under 11 areas (Project, Read a module, The whole system, Change a module, Quality, Service Studio, Test, Agents, Look things up, Other files, For people); `oml` alone, `oml help` and `oml --help` print the overview (`CliUsage.Overview`, grouped by area, with the commands to ask for more); `oml <command> --help` prints only that command's lines (`architecture-render`, used by the dashboard, has none and prints all).

```text
oml version
oml new <out.oml> [--name N] [--kind WebResponsive|Mobile|Service|ReactiveLibrary|...]
oml new <out.oml> --template <name-or-exported.oml> [--name N]
oml new <out.oml> --from-template <template.oml> [--name N] [--kind K]
oml new --templates   (local template/sample modules and bundles)
oml migrate plan <old.oml> --name <NewModule> [--in <folder|file.oml>]... [--out <folder>] [--template <reactive.oml>] [--migrated <Old>=<New>]... [--copy-exposed]   (a Traditional Web module's move to Reactive: plan, specs for old and new module, screens translated or listed; changes no module)
oml migrate status <old.oml> <new.oml> [--plan <folder>]   (by name: done, still to do, only in new, duplicates, screens by status)
oml app list <file.oap|file.osp>
oml app extract <file.oap|file.osp> <outdir>
oml app check <file.oap|file.osp> --producers <folder|package> [--deep]
oml app pack <out.oap> --name <AppName> <module.oml|extension.xif>...
oml extension inspect <file.xif>
oml extension new <out.xif> --name <Name> [--spec <spec.json>]
oml inspect <module.oml> [--own] [--only entities,structures,actions,screens,blocks,references,timers,roles,processes,rest,static,siteProperties,uiFlows] [--history] [--changed-since <yyyy-mm-dd>]
oml inspect --in <folder> [--recursive] [--own] [--only ...]   (every .oml in the folder in one process: {modules:[{file,...}]}, a broken file gives an error entry)
oml describe <module.oml> <Element>... [--depth N] [--in <folder|file.oml>]... [--history] [--css|--js|--sql [--out <file>]]
oml export <module.oml> <Element>...   (a screen, web block, email, server action or OnException action as JSON for tools; read with describe)
oml query <module.oml> "<ModelQL>" [--limit N] [--max-chars N] [--live] | --fields <Type>   (read-only model questions: "Root { Entities { Name } }"; Studio may be closed)
oml find <Name|Pat*> [module.oml]... [--in <folder|file.oml>]...  (which module has it; none given: the project's; callers: oml map uses)
oml find <module.oml>... [--in <folder|file.oml>]... --text "<words>" [--top N]  (elements ranked by name, description, expressions, SQL, labels; several modules in one ranking)
oml inspect <module.oml> --stats [--own]   (how many of each element kind)
oml inspect --header <file.oml>...   (the module header without loading the model: name, version, upgrade level, key, hashes, signature, type)
oml inspect --header --diff <a.oml> <b.oml>   (which header fields differ)
oml architecture [--in <folder|file.oml|file.oap>]... [--app <Name>]... [--layers <layers.json>] [--out <file.html>] [--json <file.json>] [--force]
oml architecture --in <folder|file.oml|file.oap>... --publish-order [--changed <names file|folder>] [--app <Name>]... [--layers <layers.json>]   (JSON: the modules producers first, cycles; writes no file)
oml check [<module.oml>] [--in <folder|file.oml|file.oap>]... [--app <Name>]... [--layers <layers.json>] [--rules <oml-rules.json>] [--baseline <old-check.json>] [--out <report.html>] [--json <report.json>] [--fail-on high|medium|low] [--by-rule]   (one entry per finding; --by-rule: grouped by rule, rules[f.rule] has title, fix, detail)
oml check --init-rules [--out <oml-rules.json>]   (team rules file)
oml check --diff <before.oml> <after.oml> [--rules <oml-rules.json>] [--by-rule]   (findings fixed and introduced per rule; exit 1 if one is introduced)
oml review <before.oml> <after.oml> [--md <file.md>] [--out <file.html>] [--notes <file.md>] [--rules <oml-rules.json>]   (what changed, rule risks, new findings)
oml review <before.oml> <after.oml> --prepare <folder> | --import <findings.json>   (blind logic review: a packet for a reviewer agent; its findings checked)
oml openapi <module.oml> [--api <RestServiceName>] [--out <file.json|folder>] [--server <url>]...
oml test bdd <module.oml> <ServerAction>... --bdd <BDDFramework.oml> [--out <spec.json>] [--module-name <TestModule>] [--producer <path>]   (spec for BDD test screens in a separate test module)
oml tree <module.oml> <ElementName> [--depth N]   (object tree of one action, screen, entity, ...; the whole tree)
oml validate <module.oml> [--warnings]
oml apply <source.oml> <spec.json>... [<staged-out.oml>] [--describe A,B,...] [--describe-created] [--report <report.json>] [--user-approved]   (no staged path: in place, with autoApprove.install)
oml apply --batch <index.json>   (many modules in one process: {items:[{source,spec,staged}]}; no staged: in place; one combined summary; exit 1 if any item failed)
oml tidy <module.oml> [<staged-out.oml>] [--flows <pattern>[,<pattern>...]]   (redraws whole flows, no spec file: apply with tidyFlows; no --flows: every flow; no staged path: in place)
oml spec [<key>]                   (reference for one spec key; no key lists them. Runs without Service Studio)
oml spec --search "<words>" [--top N]   (ranked search of the spec keys and sections)
oml spec check <spec.json> [--module <source.oml>]   (checks a spec's shape without Service Studio; with --module also its names; exit 1 on problems)
oml spec schema [--out <file.json>] [--force]   (JSON Schema for spec files)
oml spec model-types [<TypeName>...]   (members of model/plugin types on the installed build; no name lists the useful types)
oml spec widget-types   (registered widget descriptors)
oml spec expr "<text>"   (parse an expression: ok and its canonical form, or the parse error; exit 1 on invalid)
oml doc [<topic>[#section]]       (OutSystems rules for agents by topic; no topic lists them. Runs without Service Studio)
oml doc --search "<words>" [--top N] [--in <folder> | --library]   (ranked search of doc sections, spec keys, recipes, warnings and commands; --in searches the .md files and documents of a folder; --library searches the OutSystems 11 docs instead; compact JSON)
oml doc read <file> [--out <file.md> [--force]] [--assets <folder>] [--format <fmt>] [--anydoc-compat] [--hidden] [--formulas] [--no-front-matter]   (the whole of a Word, Excel, PowerPoint, OpenDocument, RTF, EPUB, PDF (text layer), HTML, email, CSV or text file as Markdown; compact JSON)
oml doc library [status]   (the local copy of the OutSystems 11 docs for doc --search --library: sources, commit, files)
oml doc library fetch [--source product|support|howtos]... [--from <unzipped repository>]   (download or update the OutSystems 11 docs from GitHub: Markdown only, about 15 MB)
oml team-rules [list]   (your company skills: Markdown rules that override OutSystems best practices; oml doc <name> prints one)
oml team-rules add <file.md> [--force]   (check a skill file (name and description frontmatter, size, secrets) and install it for this user)
oml team-rules remove <name>   (uninstall one company skill; the source file stays)
oml doc warning <id | title words>   (cause and fix of a validation message, such as NoErrorHandlingInFlow)
oml doc warning --catalog [<prefix>]   (list the verification ids oml knows; a prefix narrows, such as Entity_)
oml memory init [--module <file.oml> | --dir <folder>] [--force]   (create .oml/memory/memory.wal in the project root, the current folder; only init does)
oml memory add "<one fact>" [--kind fact|decision|pref|trap|log|glossary|answer] [--module <Name>] [--elements A,B] [--why "<reason>"] [--tags a,b] [--supersedes <id>] [--conf 0-100] [--src <agent>] [--valid-from <date>] [--valid-until <date>]   (one record, 300 bytes at most; secrets are refused)
oml memory recall "<question>" [--module <Name>] [--kind K] [--top N] [--include-stale]   (the best records for a question, ranked by use; read only)
oml memory list [--module <Name>] [--kind K] [--top N] [--all]   (records, newest first; --all adds replaced ones; read only)
oml memory show <id>   (one record in full, with its status; read only)
oml memory history <id>   (what replaced what; read only)
oml memory retract <id> --why "<reason>"   (mark a record no longer true; it stays)
oml memory doctor [--module <file.oml>] [--file <usage.jsonl>]   (check the chain and index; with a module, that elements exist; repeated failures)
oml memory handoff [--module <Name>] [--top N]   (a brief for the next agent; read only)
oml memory traps [--command "<command>"] [--module <Name>] [--top N]   (live traps; --command: those it may hit; read only)
oml memory pack "<question>" [--module <Name>]   (packed records, lossy)
oml memory graph <Entity>   (records sharing it)
oml memory dream --prepare [<folder>] | --import <ops.json> | --status   (end-of-day tidy: a packet, then checked ops)
oml context <Module> [--task "<words>"] [--budget N] [--dir <folder>] [--project <map>]   (a module's facts in a token budget; see Context)
oml batch <steps.json> [--continue]   (several commands in one process, so Service Studio loads once; "-" reads the steps from stdin)
oml mcp   (MCP server on stdio: tools read, write, gated; Service Studio loads once)
oml code run [-f <program.py> | -] [--arg <name>=<value>]... [--detach] [--json]   (a Python program calls oml many times, in parallel, and returns only what it needs; exit 3: waits for approval)
oml code get | wait | approve | reject | cancel <id> | doctor | init | prompt | instructions | serve | ...   (code mode; approve is for a person at a terminal)
oml upskill collect [--dir <project folder>] [--match <name>,...] [--since <date>] [--file <usage.jsonl>]... [--examples N] [--top N|all] [--example-chars N|all] [--long-output <chars>] [--write | --out <folder>]   (what you typed to coding agents on this project, from every harness on this machine, and oml's usage log: counts per costly pattern with redacted examples; --write saves the redacted prompts to .upskill/; local, only when asked)
oml translations export <module.oml> <file> [--format Excel|xlsx|ResX]
oml install <staged.oml> <target.oml> [--allow-existing-errors]
oml install --batch <index.json> [--allow-existing-errors]   (items {staged,target}; checks all first, installs none if any is refused)

oml studio                          (Service Studio's MCP server and oml studio: reachable? open modules)
oml studio tabs | focus | close <Module> | open <Module> [--environment <host>]   (module tabs; bring it forward; close a saved tab; open from the server)
oml studio start | setup [--remove]   (Service Studio with oml studio inside; a Start-menu shortcut)
oml studio status   (oml studio inside Service Studio and the update canary: the build last seen, which oml studio tools are off and why; exit 1 when some are)
oml studio apps [--filter <text>] | modules [--app <Name>] [--filter <text>] | versions <Module> | deps <App>   (the environment through oml studio, no login; lists take --limit N, --refresh)
oml studio consumers <Module>[,<Module>...] [--element <Name>[,<Name>...] [--kind <Kind>]] | search "<text>" [--producer <Module>] [--kind <Kind>]   (modules that reference it, not uses: oml map uses; public elements)
oml studio uses <Element>[,<Element>...] [--producer <Module>] [--kind <Kind>] [--project <name>] [--no-count]   (references and uses in one answer: modules that reference it with their usage counts, flows that call it from oml map, safeToDelete; without Service Studio the map half alone)
oml studio layout <Module> [--flows <path>[,<path>...]]   (where every node and comment of the open module's logic flows sits, whole; no width or height in the model)
oml studio api <App> | changes [--since <date>] [--app <Name>]   (what an application exposes, who uses it (consumedBy), what it uses (consumes), its live URL; what was published lately: module, version, who, when, commit message; exit 1 when a part has problems)
oml studio pull <Module> [--version N|published|latest] --out <file.oml> | --app <Name>[,<Name>...] | --all --out <folder>   (a folder: <App>/<Module>.oml and a manifest; a rerun downloads only what changed)
oml watch [--dir <project>] [--app <Name>[,<Name>...]] [--since <date>]   (one run, no scheduler: download what changed since the last run, review each changed module, new findings, broken references, change feed (--since moves only its start); report in .oml/watch; changes nothing)
oml publish <Module | file.oml> [--close]   (1-Click Publish through Service Studio)
oml publish --in <folder> --order <order.json>   (publish many modules in that order; stops at the first failure)
oml references <Module | file.oml>  (Refresh All references through Service Studio)
oml font woff2 <input> [output.woff2] [--force]
oml font batch <folder> [--out folder] [--force]
oml image <input> [--to png|jpeg|webp|svg|ico] [--max-width N] [--max-height N] [--quality 1-100] [--out file] [--force] [--precision 0-10] [--strip-title] [--remove-ids] [--aggressive]   (convert, resize or optimize a raster image or SVG)
oml image <logo.png> --to svg [--mode trace|embed] [--colors 1-32] [--tolerance 0.1-5] [--min-area N] [--alpha-threshold 1-255] [--transparent-bg]   (trace a logo or icon to vector paths)
oml image <input> --to ico [--sizes 16,32,48]   (multi-size Windows icon or favicon; sizes 1-256)
oml image batch <folder> [same options] [--out folder]

oml doctor [--text] [--selftest]   (checks the setup and says what to fix)
oml doctor --selftest --show   (the whole self-test report; it also runs by itself on a new Service Studio build; stops with exit 2 after 10 minutes)
oml menu   (for people: an interactive menu of everyday tasks that shows the command it runs; agents never use it)
oml dashboard [--port N] [--no-open] [--module <file.oml>]   (local web dashboard for developers; reads only, on 127.0.0.1)
oml dashboard --change <file.md> [--port N] [--no-open]   (an agent's change walkthrough on the dashboard)
oml menu explorer [--remove | --status]   (Explorer right-click entries for the current user: fonts, images, .oml files, folders)
oml learn usage [--hours N] [--file <usage.jsonl>]   (the usage log per command: count, failures, median ms, top failures; --hours: oml vs agent time per session)
Output is compact JSON on stdout. Global --pretty includes empty fields and indents. Exit 0 ok, 1 model/validation failure, 2 usage/environment, 4 oml crashed (a bug).
--timings on a command that loads a module (apply, inspect, describe, validate, install, batch, ...) adds "timings": milliseconds per phase.
```

All commands use compact JSON by default. Null fields and empty arrays or objects are omitted.

**An option a command does not have** exits 2 with the closest real one and its usage lines, whole: `Unknown option --output for oml check. Did you mean --out?`. The closest is a known other word for it first (`--html`, `--output`, `--file` for `--out`; `--module` for `--in`; `--folder` for `--dir` or `--in`; `--max` for `--limit` or `--top`), else the nearest spelling; with none close, every option of the command (or subcommand: `map uses` has `--project` only), never the refused option itself. `--module` where the module is the first argument (`describe`, `tree`, `flow`) gives the call in that order; an option without its value says so; an option of another form of the command (`find <Name> --top`) gives that form's line. One guess is simply accepted: `--html <file>` where the command writes its HTML page with `--out` (check, architecture, review, afk report), and `--out <file.html>` where it takes `--html` (map impact). A name that is not in the module lists the close names with their kinds (`Close names in MCP_API: PolicyEnsure (ServerAction)`), else where to look (`oml find <Name> --in <the module's folder>`); `flow`, `tree`, `describe` and `find` with the module where the name goes say the order; `inspect <module.oml> entities` (no `--only`) says `--only entities`.

**Old names.** Commands were renamed to say what they do. The old name still works, with the same output and exit code (also as a step of `oml batch`, in the usage log and in the Explorer entries made earlier), but it is not shown in help or search: `census` -> `stats`, `meta` -> `header`, `expr` -> `expression`, `api` -> `model-types`, `widgets` -> `widget-types`, `setup` -> `explorer-menu`, `run` -> `batch`, `evolve` -> `learn`, `skills` -> `team-rules`, `library` -> `outsystems-docs`, `warn` -> `explain-warning`, `dif` -> `show-change`, `test scaffold` -> `test bdd`. The usage log always records the new name.
**Merged commands.** Thirteen commands became a form of another one; the old name still works the same way (output, exit code, `oml batch` step, `oml mcp` tool) and keeps its own `--help` (whose usage text and messages name the new form), but help, search and this file show the new form: `stats` -> `inspect <m> --stats`, `header` -> `inspect --header`, `outsystems-docs` -> `doc library`, `explain-warning` -> `doc warning`, `model-types` -> `spec model-types`, `widget-types` -> `spec widget-types`, `expression` -> `spec expr`, `templates` -> `new --templates`, `log summary` -> `learn usage`, `explorer-menu` -> `menu explorer`, `selftest` -> `doctor --selftest --show`, `show-change` -> `dashboard --change`, `mock` -> `map mock`. The usage log records the old name for both. `oml doc warning` alone is still the warnings topic, and `oml spec types` and `oml spec widgets` are still spec keys.
Use `--pretty` at any position for indented JSON with empty fields.
Two outputs keep empty fields in compact JSON, so a script can read them without a missing-field check: `architecture --publish-order` (`cycles`, `warnings`) and batch `publish --in --order` (`stoppedAt`, `notRun`).

**Output encoding.** JSON on stdout is pure ASCII: every character above U+007F is written as `\uXXXX` (c-cedilla is `\u00E7`). This is a JSON escape: any JSON parser reads it back as the same text, so the JSON stays valid and nothing is lost in every shell and code page (PowerShell 5.1 and 7, cmd.exe, Git Bash, a file, a pipe). Decode the JSON before you use a value as an argument, such as a path in the next command; never copy `\u00E7` from the raw text. Exception: `--pretty` output to a console window shows the real characters, for people. A console window gets UTF-16 text, so every character reaches the console intact (whether it shows depends on the font), and the console code page does not change. oml's own text (usage, `oml doc`, `oml spec <key>`) is pure ASCII. Other redirected text, such as a message on stderr with a path in it, is UTF-8. PowerShell decodes a program's output with `[Console]::OutputEncoding`, often code page 437, 850 or 1252. To read such text there, run `[Console]::OutputEncoding = [Text.UTF8Encoding]::new()` first. JSON needs nothing. PowerShell 5.1 sends text to a program's stdin as ASCII, so `... | oml batch -` loses non-ASCII paths there: use `oml batch steps.json` instead. Files that oml writes (HTML reports, JSON and OpenAPI files) are UTF-8.

**Output in a terminal.** Every command prints JSON by default, in a console too: an agent's shell is often a real console (Copilot in VS Code, Cursor, Qwen Code), so oml never guesses who reads it. A person asks for the human view with the global `--human` (`oml doctor --human`), or with `OML_OUTPUT=human` for every command; `--json` forces JSON over both, and inside `oml batch` it is always JSON. The menu shows its commands in the human view. The human view has: titled sections, aligned key/value lines, tables for arrays of objects, indented lists, and the `error`, `hint`, `warning` and `attention` fields first and highlighted. Long values wrap to the window width; paths and commands are never cut, so they can be copied. A wrapped line of a multi-line text is indented two columns. A table whose cells would be cut, or whose rows hold nested lists (such as warning samples), prints each row as its own block instead. Every row, cell and nested value is shown; nothing is cut. A null field shows `null`; a text keeps its line breaks and each line's leading indentation. The JSON contract does not change: a pipe, a file, `--json`, `OML_OUTPUT=json` or `oml batch` still get today's exact JSON. Colors are ANSI virtual-terminal sequences, only on a console that supports them; `NO_COLOR` and `TERM=dumb` disable them, and no meaning relies on color. Box and bar characters fall back to ASCII when the output encoding cannot show them. Progress of slow commands (`pull`, `publish`, `app extract`) prints on stderr in a console only, like `oml doc library fetch`.
Each listed element has `description` when it is not empty (whole, on one line), and `kind` when the section name does not already say it (a static entity under `entities`). `inspect --own` omits references. `--only` keeps the named sections; give several in one call, comma separated: `oml inspect m.oml --own --only entities,actions,screens`. Names are not case-sensitive. A group name (`actions`, `rest`, `static`) or an output key selects sections: `actions` gives `serverActions`, `serviceActions` and `clientActions`; `serverActions`, `serviceActions`, `clientActions`, `restClients`, `restServices` and `staticEntities` select one each; `siteproperties` gives `siteProperties`. Also valid: `exceptions`, `sessionVariables`.

Every parameter of an action, service action, client action or process has `description` when it is not empty (whole, on one line, as above). A screen or block keeps `inputs` as a list of names and adds `inputDescriptions` (name to text) when an input has a description. `sessionVariables` lists name, type and description of the session variables of a Traditional Web module. It is not in the output when there are none.

`oml inspect --in <folder>` reads every `.oml` file in the folder (add `--recursive` for sub folders) in one process, so Service Studio's model loads once. It takes `--own`, `--only`, `--history` and `--changed-since`. The output is `{"modules": [{"file": "A.oml", ...the usual inspect output...}]}`. A file that cannot be read gives `{"file", "error"}`, the rest continue, and the exit code is 1. Ten modules took about 2 seconds, against about 20 seconds for ten separate commands.
`actions` includes server, service, and client actions. `rest` includes clients and services. `static` means static entities.
Public flags use `public` where the model supports them. Action and exception entries are objects with names.
`inspect --history` adds `lastModifiedBy` and `lastModifiedDate` to each listed element. `inspect --changed-since 2025-01-31` keeps only the elements modified on or after that day (works with `--own` and `--only`). It leaves out the sections that are not elements (`module`, `content`, `defaultScreen`, `references`) and adds `"changedSince": "<date>"` so you can see the output is filtered; `--only references` with it is refused (exit 2). Add `--history` to see the dates of what it kept. Without these options the output does not change, also with `--pretty`.

Use `describe` to understand an element before you change it. Use `tree` when you need exact object paths.

`describe` shows what Service Studio shows. By default (depth 1) it prints the element and the bodies of the actions it calls in the same module; `--depth N` goes N calls deep, `--depth 0` prints called actions as signatures. A called action that is not printed says why: `[signature only: --depth 2 shows it]`, or `[signature only: in <Module>; add --in <Module.oml or its folder>]` for a producer. It prints:
- JavaScript nodes with their code, outputs and `[async]`; a JavaScript node, Script element or SQL node described on its own prints its code too.
- data action bodies on a screen, `message <Type>: <expression>` nodes, `on exception <Name>` with `[keep transaction]` or `[no log]` when those differ from the default, and flow comments (`comment: ...`).
- for widgets: `style=` (Style Classes), `inlineStyle=`, `tag=` (HTML element), `attr <name>=<value>` (attributes), `type=`, `prompt=`, `mandatory=`, `enabled=` when not True, `[default button]`, `confirm=`, `image=`/`url=` and `onChange=`. Empty block slots are left out. A screen prints up to 500 widget lines; an argument longer than 500 characters is cut (`oml tree` shows it whole).
`describe --css` prints only `element`, `kind` and the whole `styleSheet` of each named screen, block, email or theme (an array for several names; no `--depth`, `--in` or `--history`). Read it before a restyle: a `styleSheet` in a spec replaces the whole sheet.

`describe --js` prints only `element`, `kind` and the whole `javaScript` of each named Script element or JavaScript node, byte for byte (the normal describe view re-indents it); `--out <file>` writes one body to a UTF-8 file and prints `{ element, kind, out, chars }`. `inspect` does not print a script's JavaScript or a theme's style sheet longer than 8192 characters: its entry has `javaScriptChars` (or `styleSheetChars`), `javaScriptSha256` of the UTF-8 bytes and `javaScriptCommand` (or `styleSheetCommand`), the exact `oml describe <module.oml> <Name> --js` (or `--css`) that returns all of it. Bodies up to 8192 characters stay inline. For a library script of megabytes add `--out <file>` and read the file in parts.

`describe --sql` prints the whole statement of each named SQL node, or of every SQL node inside the named actions, screens or blocks, as plain text (`-- <path>` before each when there are several). The normal describe line holds the statement whole, on one line. A long statement: `--sql --out <file.sql>` writes it to a UTF-8 file and prints `{ file, statements, characters, lines, paths }`; read the file in parts.
`tree` prints every part. `--depth N` prints N levels under the element; a part whose children are not printed because of it has `more` (their count). To read one part of a big screen, `oml tree <module.oml> <Screen>/<path>` (for example the `at` path of `replaceWidgets`) (for example the `at` path of `replaceWidgets`).
`describe` follows saved connectors and marks repeated nodes with `-> continue at Name`.
It shows signatures, locals, calls, exceptions, data sources, and a widget outline.
The widget outline stops after 80 lines and reports the remaining count. SQL text stops after 200 characters.
`--depth` defaults to `0`: called actions have signatures only. A positive depth adds available bodies.
Use repeated `--in` options for producer files or folders. Missing bodies stay as signatures.
Give several names to describe them in one call: `oml describe m.oml Order SaveOrder Orders`. The module loads once and the output is an array, one entry per name. A name that does not resolve gives an entry `{"element", "error"}` and exit 1. One name keeps the single-object output.
Unknown node kinds keep their kind and name. The output describes the model; it does not run the logic.
A block lists its events (`event OnSelect(Id: Integer) [mandatory]`) and `OnParametersChanged`. A Trigger Event node prints `trigger <Event>(args)`. A block instance prints each handler as `event <Event>=<Action>(args)`. An email prints its subject and widgets; a Send Email node prints `send email <Email> from <From> to <To>(args)`.
Entities list their custom indexes and the options that differ from the defaults of an entity created by oml (identifier, label attribute, Expose Read Only, ...).
Entities created by oml get Expose Read Only Yes and Update Behavior All Attributes (the model API defaults on 11.55.93). The OutSystems docs list No and Changed Attributes as the defaults, so entities made in Service Studio may differ; set both keys when it matters.
Queries show named groups (`group by Year = Year(Order.PlacedOn)`), `having`, `[dynamic]` sorts, `[on demand]`, `cache N min`, `timeout N s` and `on after fetch -> Action`; data actions show the same fetch, timeout and handler.
`describe --history` adds a `history` object to each described element and one line to `text`, right after the element's own text (before any called body that `--depth` adds): `Changed by <name> on <date>; created by <name>`. The object has `createdBy`, `lastModifiedBy`, `lastModifiedDate`, `lastMergedBy` and `lastMergedDate`; empty values are left out, and an element without history gets no object and no line. Only the element you named has history, not the called actions printed after it. Without `--history` the output does not change, also with `--pretty`.

#### Export: oml export

`oml export <module.oml> <Element>...` prints a screen, web block, email, server action (function, inputs, locals, outputs, flow) or a UI flow's OnException action (`uiFlow`, locals, flow) as JSON that code can transform; `oml describe` prints the same facts as text. Agents should read with `describe`; `export` is for tools, first of all `oml migrate`. `Kind:Name` and tree paths work as in `describe`. One element prints one object; several print an array in the order asked, and a name that fails is `{ "element", "error" }` in its place with exit 1. It is a step of `oml batch`.

```json
{ "kind": "Screen", "name": "Orders", "flow": "MainFlow", "inputs": [], "locals": [], "styleSheet": "", "preparation": { "nodes": [], "complete": true, "unsupported": [] },
  "actions": [{ "name": "Save", "flow": { "nodes": [{ "kind": "execute", "action": "CreateOrUpdateOrder", "_ref": "CreateOrUpdateOrder" }] } }],
  "widgets": [{ "kind": "Button", "name": "SaveButton", "props": { "text": "\"Save\"" } }], "notes": [] }
```

Flow nodes are written as the spec `flow` list takes them; facts a spec does not take start with `_`. A node kind a spec cannot express keeps its real kind name and is listed in `unsupported` (then `complete` is false); a property that cannot be read is named in `notes`. `oml inspect` also has `otherContent`: `{ kind, name }` for every module element no other section lists (consumed SOAP references, emails, entry points, web services).

#### Model queries: oml query

`oml query <module.oml> "<ModelQL>"` answers read-only questions on a module's model graph, for example `oml query App.oml "Root { Entities { Name Attributes { Name } } }"`. It runs Service Studio's own query engine (ModelQL) through `oml-tool.exe` in `runtimes\win-x64` of the Service Studio folder; Service Studio may be closed. Each query starts one oml-tool process (about 4 s). The module file is only read. Use `describe` or `inspect` for the usual questions; `query` is for a question they do not answer, or for one field across many elements. It is a step of `oml batch`.

ModelQL is GraphQL over the Model API, without the outer braces:
- `Root` is the module (type `ESpace`). Field names are the Model API names: `Entities`, `Structures`, `ServerActions`, `ClientActions`, `ServiceActions`, `MobileFlows` (Reactive and Mobile UI flows; screens and blocks are their `Nodes`), `WebFlows` (Traditional), `Roles`, `SiteProperties`, `References`, `Timers`, `Name`, `Description`, `Kind`.
- A list takes `(name: "Order")`, `(globalKey: "...")` and `(limit: 5)`.
- `AllDescendants(ofType: "IMobileScreen")` lists every element of one Model API type in the module (`IWebScreen` for Traditional screens, `IEntityAttribute`, ...).
- `@filter(condition: "...")` on a list keeps the items for which a C# condition over `_` (the item) is true: `Entities @filter(condition: "_.Name.StartsWith(\"Order\")") { Name }`. oml allows only `_` and its properties, literals, `== != < > <= >= && || !` and the methods StartsWith, EndsWith, Contains, Equals, ToLower, ToUpper, Trim and ToString, because the engine compiles the condition as code; anything else is refused before the query runs (exit 2).
- `__typename` names an object's type; `... on MobileScreen { Name }` selects fields of one type in a mixed list such as `Nodes`.
- A bare object with no `{ }` returns all its plain fields; name only the fields you need. `ModelAPICode` returns the element as Model API code.
- `oml query <module.oml> --fields <Type>` lists a type's fields as `Name: Type (arguments)`, for example `--fields ESpace` or `--fields IEntity`. An interface type also lists its `implementations`.

Output: `{ "module", "data": { "Root": ... }, "chars" }`, with nulls and empty lists kept. The answer comes back whole. Only when you pass `--limit N` is every list cut to N items, and when you pass `--max-chars N` and the result is still over it, the limit halves down to 1 per list. A cut you asked for adds `limit`, `cut` (`path` and `total` of each cut list) and `next`. A result over the cap even then is exit 2 with what to change. A query the engine refuses is exit 2 with its message after `ModelQL:` and a `next`: for a field the type lacks, the `--fields` command for that type. A missing oml-tool is exit 2: set `OML_SERVICE_STUDIO` to the Service Studio folder or `OML_TOOL` to `oml-tool.exe`.

`--live` runs the query through Service Studio's MCP tool `runQuery` on the module open there (give the module name, or its `.oml` file to take the name from its header). It needs the MCP server, as `oml studio` does, and is not allowed inside `oml batch`. Not yet tested against a running Service Studio.

#### Element paths

One path syntax names an element in `describe`, `tree`, the `edits` keys `element`, `action`, `screen`, `aggregate`, `parent` and `after`, and the spec keys `copy[].elements`, `folders[].elements`, `tidyFlows` and `globalExceptionHandler`.

| Form | Meaning |
|---|---|
| `Name` | From the module: this module's own top-level element with that name (entity, structure, action, screen, block, flow, role, theme, and so on). Else an element of a referenced module. Else the shallowest nested element (a node, widget or local). |
| `A/B/C` | Each part is searched under the part before it, breadth first: `MainFlow/Orders`, `Orders/Save/Start`. |
| `Kind:Name` | Only elements of that kind: `Screen:Orders`, `Entity:Orders`, `Block:Card`, `MobileFlow:Admin`. The kind is the one `describe` prints, the type `tree` prints, or a model interface name. It works in every part. |
| `Module.Name` | First part only: the element of that module, this module or a reference: `Billing.GetInvoice`, `(System).Login`. |
| `Kind[i]` | The i-th child of that kind, from zero, as `tree` prints unnamed parts: `Orders/Header/Button[0]`. Widgets count in screen order; flow nodes and action or instance arguments in a fixed order (switch conditions in their order, arguments in parameter order, other nodes by their key), the same on every load. Entity, role and process actions, static records and their values, indexes, aggregate operations and join sources, and event handlers sort by kind, attribute position, name, then key (2.4.0: such a path saved under 2.2.2 may name another element; get it again with `tree`). The index can change after edits; name the part to keep the path stable. |

Each part takes the first group with a match: from the module, this module's own top-level elements, then referenced elements, then each breadth-first level; under an element, each breadth-first level. Inside that group, the rest of the path chooses: `Admin/Users` finds the screen Users in the flow Admin, also when a screen is named Admin, because both are top-level. The path never falls through to a later group. When the group's elements do not hold the rest of the path, the path fails: `no element 'Title' under 'Dashboard' (Screen) in path 'Dashboard/Title'`, also when a deeper element named Dashboard has a Title. Write that deeper path in full (`Home/Dashboard/Title`).
At the end of a path, directly under an action, an input or output parameter wins over a flow node with the same name: `Pick/Response` means the output parameter `Response`, also when an Assign node is named `Response`. Reach the node with its kind: `Pick/Assign:Response`. Before another part, as in `Pick/Response/Assignment[0]`, the rest of the path chooses, as before. Two flow nodes with one name stay ambiguous.
A path that changes the module (`edits`, `folders`, `tidyFlows`, `globalExceptionHandler`) is stricter: every part must match one element of its group, so the rest of the path never chooses. `Save/Note` is refused when two screens each have an action Save, even if only one has Note: `ambiguous path 'Save/Note': 'Save' matches 2 elements, and a change must name one. Use one of these exact paths for 'Save': Alpha/Save (ScreenAction), Beta/Save (ScreenAction)`. Likewise `Admin/Users` with a flow and a screen named Admin: write `MobileFlow:Admin/Users`. Such a path may not name an element of a referenced module either (`it cannot be edited here. Change it in the producer module.`); `copy` refuses one too. Reads (`describe`, `tree`) may let the rest of the path choose and may name referenced elements. The paths that errors and `find` list work for both.
A path that still matches several elements fails with exit 2. The error lists every candidate with its kind and an exact path: `ambiguous path 'Sector': 2 elements match. Use one of these exact paths: Screen:Sector, ServerEntity:Sector`. A nested candidate shows its kind in brackets: `Other/Shared (LocalVariable)`. Every listed path works in `describe`, `tree` and `edits`. `find` gives each match a `path` in the same form.

#### Per-field record mappings

When a record goes to an input of another record type (an Execute action argument, a block or screen input, the right side of an assignment), Service Studio keeps one mapping per target field. `tree` shows each as a child of the argument or assignment: kind `FieldMapping`, `name` and `ref` the target field, and the source expression below it: `Collect/Add/Argument[0]/LastCode/ParsedExpression[0]`. A field that both records share by name is left out. `describe` prints `Item = Rec { LastCode = GetApplicants.List.Current.Applicant.Code }`.
`edits` `set` changes one field: `{"op": "set", "element": "Collect/Add/Argument[0]/LastCode", "properties": {"value": "Rec.Code"}}`. A mapping exists after the argument value is saved, so set it in a second apply. `delete` of a mapping is refused.
Every usage check counts the mappings. Deleting a flow node with outputs (aggregate, SQL, action call) is refused while any expression of its action, mappings included, still reads `Node.`. The refusal lists the path and the text of each reader. A node without outputs (Assign, If, Switch, Raise exception, Refresh, End) can go. `oml review` compares each mapping as `argument Item.LastCode`.

#### Unreadable parts

`describe`, `inspect`, `tree`, `find` and `stats` print everything they can read. When the model fails to read one part (a widget, flow node, property, row or reference), the command leaves that part out and lists it in `"unreadable": [{"part": "...", "reason": "<exception>: <message>"}]`. The command still exits 0. In `describe` text the part is one line, `<part> [unreadable]`. The field is absent when everything was read, also with `--pretty`. Each `part` names the element's path. It lists every part that failed, once. With `inspect --only` or `--changed-since`, only the entries of the sections in the output count.
A referenced module's element holds only its signature. `oml` does not read its body (a referenced block's widgets) and does not list it as unreadable.
A file that is not a module fails with exit 2: `{"error": "Cannot read <file>: it is not a valid .oml module (...)."}`.

#### Change history (`--history`, `--changed-since`)
Most top-level elements keep who created and last changed them: entities, structures, actions, screens, blocks, timers, processes, roles, site properties, exceptions, REST integrations and more. Service Studio writes these values when a person edits the module. A module that `oml` builds or edits has none: the fields are empty and left out. A spec cannot write them either: `edits` `set` of `createdBy`, `lastModifiedBy`, `lastModifiedDate`, `lastMergedBy` or `lastMergedDate` is refused, so authorship cannot be forged. Dates are ISO 8601 (`2025-01-31T14:05:09`) **without a time zone**: the model stores the date as written and does not say which zone it is, so `oml` does not convert it. `--changed-since` compares the day only, so a change at any time on that day counts. An element without a modified date never matches `--changed-since`.

#### Several commands in one process: oml batch

Every `oml` command loads Service Studio's model again, 2 to 4 seconds each. `oml batch` runs a list of commands in one process: the model loads once, and a module that a step only reads stays open for the next step.

```json
{ "steps": [
  ["inspect", "App.oml", "--own", "--only", "entities"],
  ["describe", "App.oml", "Order_Save"],
  ["apply", "App.oml", "spec.json", "App.staged.oml", "--describe", "Order"],
  ["validate", "App.staged.oml", "--warnings"]
] }
```

`oml batch steps.json` reads the file. `oml batch -` reads the same JSON from stdin, as UTF-8 (or as its byte order mark says). Each step is exactly the argument list of a normal command. Comments and trailing commas are allowed in the file.

The output is compact JSON: `{"results": [{"step": 1, "args": [...], "exitCode": 0, "output": <the command's own JSON>, "ms": 123}], "ms": <total>}`. A step that prints text (such as `spec <key>`) has a string `output`. Text on stderr goes to `stderr` in the result.

- **Chained applies.** In `apply A spec1 B` then `apply B spec2 C`, where B is named in no other step, B is not saved and opened again between the two steps (about 1 s each on a 2 MB module): the next step takes it from memory, and only the last output of the chain is a file. The step results are the same as with every file written; the step that made B carries `"staged not written"`. Name B in another step (such as `validate B`), or set `OML_NO_CHAIN=1`, to have the file. If the step that reads B does not run, or its spec is refused before it starts, B is written when the run ends; if it fails after it started, nothing of the chain before it is written, those steps report `saved: false` with a note, and the run result has `notWritten`.
- **Cache.** Modules are kept by full path, file write time and file length. A file whose write time or length changed loads again. A module that `apply` wrote is new to the next step. When an earlier step left the source of `apply` open and the file did not change (same write time, length and SHA-256 of its bytes), `apply` takes that module instead of loading the file again. The module then leaves the cache, so a later step that reads the source loads the file again and does not see the change.
- **Exit codes.** A step with exit code 2 (usage or environment) or 4 (oml crashed) stops the run, unless you add `--continue`; the output then has `stoppedAfterStep`. A step with exit code 1 does not stop it. The exit code of `oml batch` is the highest step code. Note that `describe` with one unknown name exits 2 (with several names it exits 1), so add `--continue` when a later step does not depend on it.
- **Allowed:** `inspect`, `describe`, `find`, `stats`, `tree`, `validate`, `apply`, `tidy`, `openapi`, `architecture`, `check`, `review`, `spec`, `doc` (also `doc --search`), `explain-warning`, `test bdd`. `spec`, `doc` and `explain-warning` run in the launcher; only `spec check --module` reads a module. They take no `--timings`.
- **Refused with exit code 2:** `install`, `publish`, `references`, `pull` and `batch` itself. They need a person's confirmation or are not model work. Run them as their own commands. Any other command is refused as not supported.

#### MCP server: oml mcp

`oml mcp` is an MCP server on stdin and stdout (JSON-RPC 2.0, one message per line; protocol versions 2024-11-05 to 2025-11-25). An agent's MCP client starts it once: `{"command": "oml", "args": ["mcp"]}`. Let the client start oml itself: an `oml mcp` that a shell started (`cmd /c oml mcp`, powershell, bash, also through a listed wrapper such as `env`, `timeout`, `nohup` or `xargs`) is no person's approval, so its gated calls that open or start Service Studio are refused. It runs oml commands in its own process, so Service Studio's model and the self-test load once, not once per call (about 2 s each). A module that a command only reads stays open for the next call, with the cache rule of `oml batch`: a file whose write time or length changed is read again. Paths are relative to the folder it started in. It ends when stdin closes.

Three tools. Each takes `{"args": [...]}`, an oml command line such as `["inspect", "App.oml", "--own"]`:

- `read`: commands that only read: `inspect`, `describe`, `find`, `tree`, `flow`, `stats`, `header`, `expression`, `export`, `check`, `architecture --publish-order`, `map`, `doc`, `spec`, `explain-warning`, `version`, `doctor`, `review`, `memory` (`recall`, `list`, ...), `team-rules`, `studio`, `test data` (not `module`), `app list`, `query`, `validate`, `batch`, `help` and a command's `--help`.
- `write`: `apply` (with `--user-approved`: gated), `tidy`, `new`, `spec`, `migrate`, `browser`, `memory add`/`retract`/`dream`/`init`, `map build`, `team-rules add`/`remove`, what writes a file by default (`architecture`, `app extract`/`pack`, `openapi`, `test bdd`, `test scenarios`, `test data module`), a read command with a file output (`--out`, `--html`, `--md`, `--notes`, `--save`, `--prepare`, `--assets`, `--init-rules`, `--force`, `check --json <file>`), and a `batch` with a step that writes.
- `gated`: `install`, `publish`, `references`, `pull`, `apply --user-approved`, `studio open`, `test data allow`/`create`/`update`/`cleanup`. The client asks a person before it calls this tool.

A result is `{"exit": <code>, "output": <the command's JSON, or its text>, "stderr": "<the whole stderr>"}`. A command that fails is still a normal result. `isError` is true only when oml did not run the command: a command in the wrong tool (`output.useTool` names the right one), an unknown command or bad args. A `batch` through `read` may only have read steps, a gated step is never allowed in a batch, and `batch -` is refused.

Commands run one at a time in the server's process, because they share the console and Service Studio's model. These run in a child oml process, at the same time as the others: every gated command (it may wait for a person, Service Studio or the network), `browser` (its session lives on, and a handoff waits for Enter) and `doctor` (it checks a fresh process, and its self-test has no time limit).

#### Warm workers: oml warm

A model command from a shell normally pays Service Studio's start-up (2 to 5 s) and the module load in every process. With warm workers (on by default) it goes to a background oml process that has the model loaded already, and a module it read before is still open (the cache rule of `oml batch`: a file whose write time or length changed is read again). A repeated `inspect` or `describe` then takes about 0.1 s instead of 2 to 5 s. The output, stderr and exit code are the same as a cold run, and the usage log has one line per command as before.

- **What goes warm:** `inspect` (also `--stats` and `--header`), `describe`, `find`, `query` (not `--live`), `tree`, `flow`, `export`, `openapi`, `validate`, `check`, `architecture`, `review`, `apply`, `tidy`, `new`, `batch` (not steps from stdin), `spec check`, `test bdd` and `test scenarios`. `migrate` runs on its own and its child commands go warm. Everything else always runs in its own process: whatever is interactive, long-running, networked or signs in (`browser`, `studio`, `pull`, `install`, `publish`, `references`, `mcp`, `code`, `dashboard`, `menu` itself, `create`, `config`, `doctor`, `selftest`, `test data`, `memory`, `learn`), `--help`, and any command until the self-test of the installed Service Studio build has passed once.
- **Pool:** `performance.warmWorkers` workers (default 2, at most 8). A worker runs one command at a time; a command that finds every worker busy runs in its own process at once, so parallel agents never wait in line. The first command starts a worker in the background and runs on its own; the next ones use it.
- **Lifetime:** a worker stops after `performance.warmIdleMinutes` without a command (default 20), on `oml warm stop`, or when its memory stays high. It belongs to one oml build and one Service Studio build: another build starts its own. It runs from a copy of oml's files (`%LOCALAPPDATA%\oml-cli\warm\bin-<build>`), so rebuilding or updating oml is never blocked.
- **Safety:** anything that goes wrong on the warm path runs the command in its own process instead. A worker that dies in the middle of a command that already printed part of its answer is reported as a crash (exit 4, `hint`), like a crash of a normal run. The worker gets the caller's folder, environment and console (human view, colors, width).
- `performance.warm false` in `.oml/oml-config.json` turns it off for a project. `--timings` still works: `startup` is the calling process's, and `serviceStudioInit` is 0.

```text
oml warm [status]      the settings and the running workers (build, busy, commands, idle seconds, memory)
oml warm stop [--all]  stop the workers of this oml build (--all: of every build); a running command finishes first
```

`oml doctor` names the running workers (`warm` in its JSON).
#### Code mode

`oml code run` runs one Python program that calls oml many times and returns only what it needs. Use it instead of single `oml` calls when a step needs logic between commands (filter, compare, decide), the same reads over many modules, or a few fields out of a large output. A fixed list of commands with no logic between them: `oml batch`. One command: run it directly.

It needs Python 3.9 or newer, nothing else: oml looks at `OML_PYTHON`, then `py -3`, then `python` and `python3` on PATH. The runtime is the standard-library code-mode runtime in `codemode/`, next to oml's `bin` folder.

```text
oml code run --json -f .oml/code/<name>.py [--arg <name>=<value>]...   (-f: the program from a file; -: from stdin)
oml code get <executionId> --json
oml code prompt          (the description of the execute tool, with the oml tools)
oml code instructions    (a block for AGENTS.md or CLAUDE.md)
oml code doctor          (Python, the config, the sandbox, the tool server, the policy)
```

Write the program with your file tool in `.oml/code/`. Never pass it through a shell heredoc, `-c` or `echo`: shells change backslashes. Inside the program, three tools take `args`, the oml command line as a list:

| Tool | Commands | Policy |
|---|---|---|
| `oml.read` | inspect, describe, find, query, tree, flow, stats, header, export, check, review, architecture --publish-order, map, doc, spec, memory recall | runs |
| `oml.write` | new, apply (to a staged copy), migrate, memory add and retract, architecture, app extract/pack, openapi, test bdd, test scenarios, test data module, and any read command with a file output (`--out`, `--html`, `--md`, `--notes`, `--save`, `--prepare`, `--assets`, `--init-rules`, `--force`, `check --json <file>`) | runs |
| `oml.gated` | install, publish, references, pull, apply --user-approved | pauses for the user's approval |

Each returns `{exit, output, stderr}`, with oml's JSON in `output` (sometimes as text). `helpers.oml` parses it and raises `ToolError` when a command failed:

```python
oml = helpers.oml
files = ["modules/Orders.oml", "modules/Customers.oml"]
infos = oml.many([("read", ["inspect", f, "--only", "entities", "--own"]) for f in files])   # in parallel
{f: [e["name"] for e in i.get("entities", [])] for f, i in zip(files, infos)}               # the result
```

The result is the program's last expression, or `return value` at the top level (`if not hits: return []` works too). `oml.read("describe", "A.oml", "X")` runs one command, and so does `oml.read(["describe", "A.oml", "X"])` (one list; the same for `write` and `gated`); `oml.J(text)` parses JSON text. Without the helpers, these forms work: `tools.oml.read(args=[...])`, `call("oml.read", {"args": [...]})` and `parallel([("oml.read", {"args": [...]}), ...])` (pairs, never lambdas). The server keeps a module open after its first read. Return counts, names and the few fields you use, never a whole `inspect` or `export`.

**Arguments.** `--arg name=value` is `args["name"]` in the program. A value that is valid JSON is read as JSON (`--arg n=40` is the number 40, `--arg dry=false` the boolean `False`, `--arg ids=[1,2]` a list); anything else is text, so a path (`--arg file=modules/A.oml`), a module name or a list joined by `|` arrives as it is typed. For a typed value use `--arg-json name=<JSON>` (always JSON, an error when it is not); for text that could look like JSON (`true`, `40`, `[x]`) use `--arg-text name=value`. A number given with `--arg` still remembers its text: `str(args["n"])` is what was typed.

The answer is one JSON object: `status` is `completed` (read `result`), `error` (`error.type`, `message`, `hint`), `paused` (`pending`) or `running`. Exit 0 completed, 1 failed or rejected, 2 usage or config, 3 paused, 5 not found, 6 still running.

**Approvals.** A gated call pauses the program before it runs (exit 3). Tell the user what is pending; they run `oml code approve <executionId>` in their own terminal, and the program goes on from its log, so nothing runs twice. `oml code reject <executionId>` refuses. An agent never approves: `approve` needs a console on stdin and refuses a pipe, a file and NUL. One approve covers every call pending at that moment: independent gated calls in one `many()` or `parallel()` are approved together; gated calls one after another pause once each, unless the person adds `--same-tool` (later calls of that tool in this execution run without asking) or `--all-remaining` (every later call the policy asks about runs); deny rules still win, and the approval ends with the execution. A person can also run `oml code run --interactive -f <file>` in a terminal and answer each call as it comes.

**Config.** oml writes `.oml/codemode/config.json` on every run; do not edit it. The project root is the nearest folder upwards with `.oml/oml-config.json` or `.oml/codemode.json`, else the current folder; records stay in `.oml/codemode/`. oml's defaults: connector `oml` (this oml.exe's `mcp` server, started in the project root, at most 4 calls at once), policy `oml.read` and `oml.write` allowed, `oml.gated` asks, everything else asks; limits 1800 s a program, 300 s a call (1800 s a gated call), 64 MB for one tool result or value inside the program (`max_value_bytes`: a large module's `inspect` is several MB, and what stays in the program costs the agent nothing), the whole value up to `max_value_bytes` for result and printed output (`max_result_chars` and `max_log_chars` 0 = no cut; a number a person sets cuts there, see below); `approve` needs a terminal (`approval.require_terminal`: an agent cannot approve its own gated calls); programs go in `.oml/code/` (`work_dir`). `.oml/codemode.json` can add `guidance`, the project's own words for its agents (a text or `{"file": "<path>"}`), which goes into the `execute` tool and `oml code instructions`. The server gets oml's own variables (`OML_*` except `OML_OUTPUT`, `DOTNET_*`) as `${NAME}` references: their values are never written to the file.

`.oml/codemode.json` adds to these, with the same keys as the runtime's config (`oml code init` writes one from the project's `.mcp.json`, leaving out a server called oml):

- `connectors`: by name, such as a task board; a connector named like one of oml's is merged key by key (yours win), `null` removes it.
- `policy`: `allow`, `ask` and `deny` add to oml's rules (deny beats ask, ask beats allow); `mode` and `default` replace; `"replace": true` leaves oml's three rules out.
- `limits`, `approval`, `retention`, `executor`, `llm`: key by key. `helpers` and `agent`: replaced (your helpers folder replaces `helpers.oml`).

`.oml/codemode.json` wins over oml's defaults and over `oml config` for the limits (`code.maxResultChars` and `code.maxValueBytes` set two of them; `limits.max_guidance_chars`, the project's own `guidance`, is `max_value_bytes`: never cut), but it can only tighten approval: while `code.requireTerminal` is on (a person's setting, `oml config`), `approval.require_terminal: false`, `policy.replace`, a `policy.mode` other than `enforce` and `policy.default: "allow"` in the file are ignored, `oml.gated` always asks, and `oml code` prints a one-line warning. The settings a person changes most, here with oml's defaults: `{"limits": {"max_result_chars": 67108864, "max_value_bytes": 67108864}, "approval": {"require_terminal": true}}`. oml never cuts a program's result or what it printed: `code.maxResultChars` 0 (the default) sets both limits to `max_value_bytes`. A number a person sets cuts there, and the answer says so (`resultTruncated`, `resultChars`). A project that approves from scripts on purpose turns the setting off itself (`oml config set code.requireTerminal off`): that lets a script approve, and so an agent too. `oml code config --json` shows the merged result.

**Sandbox.** A program runs in the code-mode engine's sandbox (`codemode/engine/`), started while oml builds the host, so a small run takes about 0.15 s. It can write files and start processes as before, in its own scratch folder per command, with a clean environment. The daemon is retired: `code.daemon` has no effect, `--daemon` runs in the command's own process, `oml code daemon start` refuses, and `oml code daemon stop` still stops a daemon an older oml left running. A run paused by an older oml (before the engine sandbox) cannot be approved: run the program again.

**MCP.** `{"command": "oml", "args": ["code", "serve"]}` serves one tool, `execute`, with the same description as `oml code prompt`. There is no approve tool.

#### Usage log

oml appends one JSON line per command to `%LOCALAPPDATA%\oml-cli\usage.jsonl`, unless `OML_LOG=0` (or `off`, `false`): memory recall and `oml learn` learn from it. With `OML_LOG=0`, `oml memory` reads no log either (recall ranking, `list`, `doctor`, `dream`); `oml learn` still reads the default file. Set `OML_LOG=<file>` to write to another file. At 20 MB the file moves to `<file>.1` (one older file is kept) and a new one starts; memory recall reads both, `oml learn` the current one (add the other with `--file`). The log stays on your machine; oml sends nothing. The test suite sets `OML_LOG=0`.

A line has `ts` (UTC), `cmd` (the command, with the verb for `app`, `spec check` and similar), `exit`, `ms`, `bytes` (size of the output), `module` (the file name of the first `.oml`, `.oap`, `.osp` or `.xif` argument, no folder) and, for a failure, `error`: the first problem message, folders and secrets removed, cut to 200 characters. Steps inside `oml batch` get their own lines with `run: true`. Arguments, spec contents, tokens, environment values and folders are never written. A message can repeat an element name that you typed.

For `oml learn` and memory recall a line can also hold: `session` (a hash of `OML_SESSION`, `CLAUDE_SESSION_ID` or `CLAUDE_CODE_SESSION_ID`, never the value; without one, a gap of 30 minutes starts a new session), `opts` (the option names, such as `--module`, never their values), `recalled` (the record ids a `memory recall` returned), `specKey` (the key path of the first spec problem, letters only, such as `entities.attributes`), `topic` (the id of `oml doc warning <id>`) and, for a `doc --search` or `spec --search` with no good hit, `query` (its words, secrets masked, cut to 100 characters) with `found: false`.

`oml learn usage [--file <usage.jsonl>]` prints, per command: `count`, `failures`, `medianMs` and every failure message, most common first (`topFailures`). It shows where turns are lost, such as a command that fails again and again with the same message. Without `--file` it reads `OML_LOG` (when that is a file) or the default file. `--hours N` keeps only the last N hours, adds `totalSeconds` per command (sorted by it) and `sessions`: per session, `omlSeconds` (oml running commands), `betweenCommandsSeconds` (the rest: the agent thinking, or the user away) and the three `slowest` commands. It answers "was the agent slow, or oml?". A gap of 30 minutes starts a new session.
Old name, still works: `oml log summary`.

#### Module header and expressions: oml inspect --header, oml spec expr

Two lightweight, model-free readers for agents. Both run in the launcher, need no Service Studio and answer in milliseconds.

```text
oml inspect --header app.oml               the module header: format, name, version, last upgrade version, key, hashes, signature, eSpace type
oml inspect --header --diff a.oml b.oml   which header fields differ between two files
oml spec expr "Amount > 100"         parse an expression; ok + canonical form, or the parse error
```

- `oml inspect --header <file.oml>...` reads the module header **without loading the model**: the `OML` magic, then the header fields (name, description, version, last upgrade version, module key, content/general hashes, signature, element-order version, eSpace type, product, last-changed-by, last modified UTC, features). It never touches the compressed module fragments, so it is fast on folders with many modules (the same header read `app check` uses for producer keys). An older XML module is read through its root attributes; an old ZIP module (pre-OML11) reports its format and nothing else. Each file prints `path` and `info` (the fields above, plus `summary`); a file that is not a readable module prints `error` and gives exit 1. `hasLuvUpgrade` is true when the module's last upgrade version is older than its own version (it will be upgraded on the next open in Service Studio).
- `oml inspect --header --diff <a.oml> <b.oml>` compares the two headers field by field and prints `same` plus the `differing` fields (`left` and `right`). This is the quick way to see what a save, a pull, or a round trip changed: a bumped `lastUpgradeVersion`, a new `elementsOrderVersion`, a regenerated `signature`, or a changed `contentHash`. Compare the open module's manual Save As against a pulled copy to see why the copy opens differently.
- `oml spec expr "<text>"` parses an expression with the same parser `oml spec check` uses. Ok: `{"ok":true,"canonical":"<normalized text>"}` - keyword casing and spacing are normalized (`NOT A AND B` -> `not A and B`, `A+B` -> `A + B`), which is also how review reads expressions so whitespace changes are not edits. Invalid: `{"ok":false,"error":{...}}` with the parser's error id and position, and exit 1. It accepts the operators (`+ - * /`, comparisons, `and or not like`), literals (string, number, `#yyyy-M-d#`/`#H:m:s#` dates and times), identifiers, indexers, calls with named arguments, and record/list literals. It is a syntax check: it does not know whether a name or function exists (that needs a module).
- The same parser powers the expression checks in `oml spec check` (below) and the optional strict write guard `OML_EXPR_STRICT=1` (refuses an apply that writes an unparsable expression to a module property).
- Old names, still work: `oml header`, `oml expression`. `oml inspect <module.oml> --stats` (old name `oml stats`) counts the elements of each kind; it loads the model. `--own` leaves out what the references bring in (the `Reference*` kinds), so the counts are the module's own.

#### Migrate: oml migrate

`oml migrate plan` prepares the move of a Traditional Web module to a new Reactive module. It runs in the launcher and starts `oml inspect`, `oml inspect --header`, `oml batch` (`tree`, `export` steps), `oml describe` and `oml export` as child processes, so it needs Service Studio like they do. It never changes a module and refuses an `--out` folder that has files (default `migrate/<NewModule>`). A module that is not Traditional Web is refused. Every refusal that needs no module (missing file, missing `--name`, existing folder, a `--template` that is not an `.oml` file) comes before any child process.

```text
oml migrate plan Orders.oml --name OrdersApp --in C:\producers --template C:\templates\Starter.oml
oml migrate status Orders.oml OrdersApp.oml --plan migrate\OrdersApp
```

- `--in` (folder or `.oml`, repeatable): producer files, matched to the old module's references by module name (one `oml inspect --header` call). A reference with no file is `unresolved`; `System` is `builtin`; a reference that only uses web blocks, screens or themes is `skip-ui`.
- `--migrated <Old>=<New>` (repeatable): the Traditional producer `Old` was migrated earlier to the Reactive module `New`, whose `.oml` is under `--in`. Without it the plan uses the one Reactive module under `--in` whose public blocks include every block the old module uses from `Old` (several: a note asks for `--migrated`). Instances of those blocks become instances of the same block of `New` (inputs it lacks and a Notify handler without a Notify event are Todos), and `3-new-module.json` references them, so `New` must be published first. UI libraries keep their map.
- `--template <reactive.oml>`: a Reactive template. The plan picks its layout block (a block named `Layout...`: `LayoutTopMenu`, then `LayoutSideMenu`, then the first), exports it to read its placeholders and gives both to the translator; the `oml new` line in `next` uses it. Without it the screens are built without a layout block, and a note says so.
- Entities, static entities and roles stay in the old module and are referenced. Logic and data definitions (server and service actions, structures, exceptions, site properties, timers, processes, REST) are copied with the `copy` spec key.
- The old module's entities stay read only for other modules (`exposeReadOnly` is never changed). For each entity action (CreateX, CreateOrUpdateX, UpdateX, DeleteX) that a copied element or a screen or block calls, `1-prepare-old.json` creates a public wrapper server action `<Entity>_<Create|CreateOrUpdate|Update|Delete>` with the same inputs and outputs (`Source`, `Id`); an action of that name that exists is kept. Calls in copied logic are found in its `oml tree`; calls in screens come from the translation. `2-source.json` has one `repoint` edit per call in copied logic (`element` the node path from `tree`, `action` the plain wrapper name); applied to the prepared module it makes `<OldModule>.migrate-source.oml`, a working copy that is only copied from and never installed. `3-new-module.json` references the wrappers and copies from that working copy, with no edits.
- Screens, web blocks and emails are exported (`oml export`, one `oml batch` call) and translated by code (`ScreenTranslator`): each is `translated`, `partial` (built, with TODO stubs) or `worklist` (not built). The order is: analyse the copied logic, export, a first translation pass to learn the entity actions and session variables, decide the wrappers and client variables, then the real pass. `4-screens.json` (clientVariables, then blocks and screens) is applied to the new module after `3-new-module.json`.
- Session variables: `client` (a client variable of the same name, type and default in `4-screens.json`) when only screens and blocks use it (not the copied server logic: its `oml describe` text is searched for `Session.<Name>`), its type is basic (Text, Integer, Long Integer, Decimal, Boolean, Date, Time, Date Time, Phone Number, Email, Currency or an Identifier) and its name does not look sensitive (password, secret, token, api key, private key, credential, pin, ssn, card); else `manual`, with the reason in plain words in `plan.json` and the notes.
- Style sheets: screens and blocks keep their own sheet (the translation carries it). The theme sheets target Traditional markup and are not added to the new module: `css/<Element>.css` per sheet (`oml describe --css --all`) and `css/README.md` (size per sheet; a person or agent ports the theme sheets by hand).
- `otherContent` of `oml inspect`: a SOAP, web reference or other integration element is `copy` (by name; its Service Center configuration does not follow); an email is exported and translated like a screen (`worklist` for now); an entry point is `manual` (Reactive has none: a screen URL or a redirect screen replaces it); anything else is `manual`, named by kind. An older Core without the key gets a note.
- Files written: `plan.json` (elements, `screens` with status and todo count, `otherContent`, `layout`, `coverage`, wrappers, references, notes; `migrateSource` names the working copy), `1-prepare-old.json` (absent when nothing is needed), `2-source.json` (absent when nothing is re-pointed), `3-new-module.json`, `4-screens.json` (absent when nothing was built), `4-screens.md` (summary table, then a section per `partial` or `worklist` element with its todo as checkboxes), `screens/<Name>.txt` (the `describe` text), `screens/<Name>.json` (the raw export) and `css/`. The JSON result has `counts`, `screens` (per status), `coverage` (for example `screens: 7 translated, 3 partial, 1 worklist of 11`), `clientVariables`, `wrappers`, `references`, `files`, `next` (the commands in order) and `notes`.
- `oml migrate check <old.oml> <new.oml>` checks that the new module is a correct copy, beyond names. Each check is `pass`, `warn` or `fail`, with `details`: `validation` (errors fail, warnings warn), `signatures` (a server or service action in both keeps every input and output with its type; a removed or retyped one fails, a new input warns, as the session variables the plan threads through add some), `screens` (a screen in both keeps its inputs; a screen that lets in someone the old one did not, such as Anonymous added or Registered where only custom roles were, fails; a role that can no longer open it warns), `blocks` (missing inputs warn) and `todos` (the `TODO migrate` stubs per screen and block). `ok`, a one-line `line` and `next`. Exit 1 when a check fails.
- `oml migrate status <old.oml> <new.oml> [--plan <folder>]` compares both by name: per kind (`screens`, `blocks`, `serverActions`, `serviceActions`, `structures`, `exceptions`, `siteProperties`, `timers`, `processes`, `roles`, `rest`) the names in both, `onlyOld` (still to do) and `onlyNew`; `duplicates` (timers and processes in both); `wrappers.presentInOld`; and one `progress` line. A role the new module references counts as present. With `--plan` (the `--out` folder of `plan`) it adds `screensProgress`: per status how many of those elements exist in the new module. Exit 0.

See `oml doc traditional-to-reactive` for how to rebuild the screens.

#### Spec reference, check and schema

These three commands run in the launcher and need no Service Studio. They answer in milliseconds.
Use them to read less and to catch spec mistakes before `apply`.

```text
oml spec                       list every spec key, one line each
oml spec entities              print only the "Data model" section of skill/reference/spec.md
oml spec aggregate             also: screens, edits, sql, restClients, tidyFlows, keepComments, assign, forEach, ...
oml spec check my-spec.json    check the shape of a spec
oml spec schema --out spec.schema.json
```

- `oml spec <key>` prints plain Markdown for one key, node kind or section title (case-insensitive), then a last line `Full reference: skill/reference/spec.md#<anchor>`.
  An unknown key exits 2 and lists the closest names. The text is embedded in `oml.exe` at build time, so the docs folder does not have to be present.
- `oml spec check <spec.json> --module <source.oml>` also finds unknown and ambiguous names before `apply`. It runs the same build as `apply` on the loaded module, in memory: nothing is saved and the module file does not change. It needs Service Studio and runs as long as `apply` does. It skips the "validate reopened" step, so rare errors that show only after a save and reopen are caught by `apply` only. In `oml batch`, it takes the module out of the run cache like `apply`, so later steps load it again. A candidate in an ambiguous name shows its kind, such as `NamesCore.Badge (Block)`. Without `--module`, a green result has `checked`: the check covered the shape and the names the spec defines, and it names the command for the full check. Those names include the outputs of calls the spec can judge on its own: the entity actions of its entities (`GetOrder` gives `Record`, `CreateOrder` gives `Id`, `UpdateOrder` none) and its own actions, so `Found.Order` for `Found.Record` and an assignment to a call's output are problems. So are a built-in function called with more arguments than it has (`Trim(T, 1)`) and a name one letter off a built-in (`Lenght`: did you mean Length?), from OutSystems' table of built-ins; fewer arguments pass, as the table has no optional flag. Problems use the same `path` and `message` format; an ambiguous name lists its candidates (`Module.Name`). A name that the spec creates earlier is not unknown. Limit: the build stops at its first failing phase, so a bad type in `entities` hides name problems in `edits` until you fix it and run the check again.
- `oml spec check <spec.json>` prints `{"ok":true,"problems":[]}` and exits 0, or lists problems and exits 1. Each problem has a `path` such as `entities[0].attributes[2].lenght` and a `message` such as `unknown key 'lenght'; did you mean 'length'?`.
  It parses JSONC like `apply` (comments allowed, trailing commas refused) and checks that every key exists at its level, value types match, required fields are present (`name` for entities, attributes, actions, screens, ...), flow node `kind` values and edit `op` values are known, and `next`, `true`, `false`, `cycle`, `otherwise` and switch `cases[].next` name a node in the same flow.
  It also parses the expressions a spec carries: `if` and switch-case `condition`s, assignment values, `args` values, Expression widget `value`s, If-widget `condition`s, BlockInstance `args` values, aggregate `filters` and `groupFilters` strings, `joins[].condition`, `calculated[].expression` and `groupCalculated[].expression`, and `setArgs` values. An unparsable expression is a problem (with the parser's error message), the same check `oml expression` runs.
  It does not need a module, so it cannot tell whether an entity, action or screen named in an expression exists; `apply` checks that.
  A `{ "file": "relative/path" }` value (see `oml spec file`) must name a file that exists inside the spec's folder; the shape check then reads its text.
- The key and type knowledge is read by reflection from the `Spec` record types in `src/Core`, so it follows `apply`. `oml spec --verify` checks that every key in the key index (the "Spec keys" section of `spec.md`) still leads to a heading in `spec.md`.
- `oml spec schema` prints a JSON Schema (draft 2020-12) for spec files, or writes it with `--out` (an existing file needs `--force`). It is built from the same record types.
  Top-level keys carry the one-line description from that key index.

JSON Schema in VS Code gives autocomplete and live errors for unknown keys and wrong types. Either add `"$schema"` to the first level of a spec (`apply` ignores it):

```json
{ "$schema": "./spec.schema.json", "entities": [] }
```

or map spec files in `.vscode/settings.json`:

```json
{ "json.schemas": [ { "fileMatch": ["*.spec.json", "specs/*.jsonc"], "url": "./spec.schema.json" } ] }
```

Regenerate the schema after you update `oml`. The schema checks shape only; `oml spec check` also checks node targets, node kinds and edit operations.

#### Knowledge for agents: oml doc, oml doc warning and search

Short OutSystems rules for agents, in `skill/reference/` and `skill/rules.md`, embedded in `oml.exe` like the spec reference. `oml doc` and `oml doc warning` run in the launcher, need no Service Studio and answer in milliseconds.

```text
oml doc                          list the topics, one line each
oml doc ui-reactive              print one topic (data-rules, logic-rules, security, rest, osui-patterns, warnings, rules, ...)
oml doc ui-reactive#forms        print one section of a topic
oml doc best-practices           best practices to follow for new elements
oml doc warning NoErrorHandlingInFlow   cause and fix of one validation message, by id
oml doc warning security warning        or by words of its title
oml doc --search "confirm popup before delete"   the 3 most likely sections, spec keys, recipes, warnings or commands
oml spec --search "load detail on click"   the same, spec only
```

- `oml doc <topic>` prints the Markdown file. The name is case-insensitive, may end in `.md`, and a unique start (`ui-react`) is enough. `#<section>` prints one section: from its heading to the next heading of the same level. The section is a heading anchor (`forms-and-validation`) or part of its title (`forms`). `oml doc rules` prints `skill/rules.md`, the rules every change follows.
- An unknown topic or section exits 2 and lists the closest topics or all sections of the topic. A section name that matches several headings exits 2 and lists them.
- `oml doc warning <id>` (old name, still works: `oml explain-warning`) prints the rows of `warnings.md` whose id matches (case-insensitive), under their group heading. When no id matches, it prints the rows whose title or ids contain every word. Nothing found exits 2 with up to five close ids, ranked by the search engine below. An id is close only when its row holds at least half of the query's words (or their typo fixes); when none is, the message says there is no close match.
- `oml doc warning --catalog [<prefix>]` lists the verification ids oml knows (the ids the IDE can emit: `Entity_*`, `InvalidFlow_*`, `Expression*`, `Parser*`, `Operator*`, `SQL_*`, ...). A prefix narrows the list (`oml doc warning --catalog SQL`). An id in the catalog but without a `warnings.md` page prints a short note instead of "no match": it is a real verification id, just one oml ships no fix text for. The catalog is built into `oml.exe`; it has no model or network.
- `apply` and `validate` add `hint` (the Fix cell of `warnings.md`) to each entry of `newErrors`, `reopenNewErrors`, `newWarnings`, `errors` and `warnings` whose `id` the file lists (other entries have no `hint` field, also with `--pretty`), so an agent seldom needs `oml doc warning`. The generic plugin ids `CustomObjectWarning` and `CustomObjectError` get no hint; look up their `message`.

**Search.** `oml doc --search "<words>"` lists the 3 most likely sections, each with the command that opens it. It searches every topic (split into its `##` and `###` sections; table rows and the rules of `rules.md` are entries of their own), every row of `warnings.md`, the spec sections and the spec key index, every recipe (its header comment and the keys it uses), and every usage line of `oml help --all` (so "convert png to svg" finds `oml image`). The words may be one quoted argument or several. Output is compact JSON, about 200 tokens for 3 hits (here with `--top 1`):

```json
{"query":"confirm popup before delete","hits":[{"kind":"recipe","title":"block-popup-event","open":"skill/recipes/block-popup-event.jsonc","snippet":"Build a reusable confirm popup block that fires events, and a screen that opens it and handles them.","score":7.2}]}
```

- `kind` is `doc` (a topic section, table row or rule), `spec` (a spec section or its table row), `key` (a row of the spec key index), `warning` (a `warnings.md` row), `recipe` or `command` (a usage line of `oml help --all`; its `title` is `oml <command>`).
- `open` is the exact command that prints the whole answer (`oml doc ui-reactive#forms-and-validation`, `oml spec "Reactive UI and Mobile UI"`, `oml explain-warning SQLInjection`, `oml image --help`) or the recipe path. A key opens the section of its own row: `screens` has one row for Reactive and Mobile and one for Traditional Web.
- Every hit opens a different place: a hit with the same `open` as a better one (any case) is left out, so a table row and its section are not both listed.
- `snippet` is the best matching line, at most about 160 characters.
- `--top N` (1 to 20, default 3). No match: empty `hits` and a `hint`. An empty query exits 2.
- `"weak": true` (with a `hint`) means no hit is a strong match: the best hit holds less than 60% of the query's words and scores low. Rephrase with OutSystems terms (entity, screen, aggregate, ...) or open the top hits; the docs may not cover the question. It is calibrated to flag few answerable questions (8% on the benchmark) and catches about half of the unanswerable ones, because such a question often shares all its words with the docs.

- `--in <folder>` searches the `.md` files of that folder and its subfolders instead (kind `file`, `open` is the file path and the heading anchor). The files are read when the command runs; nothing is stored. Links and junctions, hidden and system entries, and folders it may not read are skipped. It reads at most 10,000 files and 64 MB of text (about 5 seconds; a limit on how far it looks, never on what it returns), and skips a file with a NUL byte. Each limit it hits and each file it skips is listed in `notes`.
- `--in` also searches the documents there (Word, Excel, PowerPoint and OpenDocument files and templates, `.ppt`, `.rtf`, `.epub`, `.pdf`, `.html`, `.htm`, `.eml`, `.msg`, `.csv`, `.tsv`, `.txt`) as their Markdown; a hit on one opens `oml doc read "<path>"`. Each document is converted once into `%LOCALAPPDATA%\oml-cli\doc-cache\<parser version>-<sha256 of its bytes>.md`, so the next search reads the cache, and a changed file is converted again. The 64 MB limit counts the Markdown. A document that does not convert (a scanned PDF: `needsOcr`; damaged, encrypted, or over a size limit of the converter) is skipped with a line `<path>: <code>` in `notes`; the search goes on.

**Documents.** `oml doc read <file>` prints a document as GitHub-Flavored Markdown: Word (`.docx`, `.docm`, `.doc`), Excel (`.xlsx`, `.xlsm`, `.xls`, `.xlsb`; one `##` section per sheet), PowerPoint (`.pptx`, `.ppt`), OpenDocument (`.odt`, `.ods`, `.odp`), RTF, EPUB, PDF (the text layer), HTML, email (`.eml`, `.msg`), CSV, TSV and text, for example a requirements document or a test-data sheet. It runs in the launcher (no Service Studio) through OmlDoc 3.3, a C# document parser (`src/OmlDoc`). Default output keeps what the document holds: front matter (title, author, dates), comments as notes, headers and footers, `[colspan=N]`/`[rowspan=N]` on merged cells, and one line naming hidden content or deleted tracked changes it left out; `--hidden` includes hidden sheets, rows, columns and slides, `--formulas` adds formulas beside cached values, `--no-front-matter` drops the front matter, `--anydoc-compat` gives the 2.2.2 output (none of these extras). Output is compact JSON `{"file","format","chars","markdown"}`, the Markdown whole at any length (`--full` is still accepted and changes nothing). `--out <file.md>` writes the whole Markdown (UTF-8) and prints `{"written","format","chars"}`; an existing file is refused (exit 2) unless `--force`. `--assets <folder>` also writes the embedded images and objects as `<file name>-<id>.<ext>` and adds `"assets": <count>`. The format comes from the content, then the extension; `--format <fmt>` (`docx`, `xlsx`, `csv`, `excel`, ...) names it for a file whose content and name do not. A file that does not convert exits 1 with `{"error","code"}`: `code` is `unsupported` (an unknown format), `needsOcr` (a PDF of scanned images: no text layer), `malformed`, `encrypted`, `resourceLimit` (a fixed size limit: never a partial result), `missingPart` or `io`. A bad option exits 2 with the usage line.
- `oml spec --search` searches only `spec` and `key` entries.
- How it ranks:
  - BM25F over three fields (title, keys, text) with weights tuned on the benchmark below.
  - Words are lower-cased and split at camelCase, PascalCase, `_`, `.`, `#` and `-`, keeping the joined form (`OnAfterFetch` is `on`, `after`, `fetch` and `onafterfetch`). Plurals, `-ing`, `-ed` and a final `e` are removed, except where that would meet an unrelated word (`logged` is not `log`, `paging` is not `page`, `locale` is not `local`). `oml doc --search-stems 5` lists every stem that merges words; `tests/search-stems.txt` holds the reviewed list. Common English words are dropped.
  - A glossary (`src/SearchGlossary.cs`) maps the everyday words of web, database and .NET developers to OutSystems concepts: table and column to entity and attribute, page to screen, modal to popup, enum to static entity, cron to timer, i18n to translations, screen reader to accessibility. It was written by walking the concepts the docs name, not from failed queries. Each concept is a search entry of its own, so an everyday word alone ("enum") finds the concept's main section, and a phrase of two words or more ("several steps", "logged in user") also adds the concept's own words to the query.
  - A small OutSystems synonym map adds related words to the query at a lower weight (popup, modal, dialog; fetch, aggregate, query; role, permission, access; ...), but only for a word that is rare in the docs: a common word has enough matches of its own.
  - A word the index does not have is compared, as typed, with the index's words, and matched to those one or two letters away (`unsed` finds `unused`).
  - A query equal to a key, id, recipe name or title (any case, singular or plural) puts that entry first, like grep. When several entries match, a spec key comes first, then a warning, a spec section, a recipe and a doc section.
  - The index is built in memory from the embedded files in about 50 ms. Equal scores sort by id, so a query always gives the same answer. No model and no network.
- `tests/search-check.ps1` runs the benchmark `tests/search-bench.json` in every mode against the baselines, checks that every heading and recipe is found by its title, that every spec key and warning id is first when searched alone, and checks normalization, `--in` limits, output size and speed. Results on blind4, 60 blind queries: first hit right 54%, top 3 73%, MRR 0.65 (BM25F 41%, 64%, 0.54; grep 27%, 48%, 0.39). Before the `command` entries, blind4 gave 59%, 75% and 0.68; the entries were checked on the other sets, and blind4, measured once after that, dropped. The weak flag marked 4 of 4 unanswerable and 9 of 56 answerable blind4 queries. So open the top 3 hits, and rephrase with OutSystems words when the first hit does not fit. The tune, held, blind2 and blind3 sets were used while tuning; their higher numbers (MRR 0.81 to 0.92) are not a fair measure.
 The speed check allows 500 ms for the index build plus one query on a loaded machine; on a quiet machine it is about 50 ms.

`oml find <Name> <module.oml>` matches a whole name (any case) or a `Pat*` pattern. When a whole name finds nothing (`Dispatch` where the module has `DispatchRpc`), `matches` stays empty and `close` lists every name that starts with or contains it (`module`, `qualified`, `kind`; names that start with it first), with `hint` and `next`: the exact `oml find` to run for the first. Every miss has a `hint` that starts `No match:` (compact JSON leaves the empty `matches` out); with nothing close, it says the name is free. When something could not be read (`problems`, `unreadable`), the hint starts `No match in what could be read:` instead: the name may be there, so it is not known to be free. Without a module or `--in`, it searches every module of the project (the `.oml` files under the profile's `modules/` folder, else the current folder's) and says so in `searched` (`from`, `modules`); `find --text` does the same. Several modules after the name are searched like `--in`. `matches` keep one order on every run: this module's, then referenced, then other files' (`source`), each by module, name, kind, path, then file. When an action is found, `callers` gives the fast route to who calls it: `oml map uses <Name> --project <name>` (each action by its own name, never the pattern) once the project's map is built, else the `oml map build <project> --in <modules folder>` to run first, with a map name it accepts and a folder that works from where you are; never read every flow one by one.

`oml find <module.oml> --text "<words>" [--top N]` ranks the module's own elements (not its references) with the same engine: the name weighs most, then the description and kind, then the text inside the element (expressions, SQL statements, labels, scripts). Each hit has `kind`, `name` (absent for an unnamed widget), `path` (the form `describe`, `tree` and `edits` accept), `why` (the fields that matched, with the matching text) and `score`; the output also has `searched` (elements read) and `ms`. Default 5 hits, at most 50. Several modules (names, `--in <folder>` for every `.oml` in it, or both) are read one after another and ranked together: each hit also has `module` and `file`, the output has `modules` (read), `located` (paths worked out: only the hits) and `errors` for a file that could not be read. It needs the model, so it runs through Service Studio's libraries like `find`. Once the module is loaded, a search takes 0.1-0.9 s on a 2 MB module.

- `tests/doc-check.ps1` checks the topic list, sections, unknown names, lookups, the size budget of every topic (characters / 4, at most 15% over), the default skill load, the Topics line of `SKILL.md`, the links in `skill/`, and the `hint` on a real apply.

#### Font and image assets

These commands edit standalone assets. They do not open modules, initialize the model, run model self-tests, or contact Service Studio.
Font conversion runs in the launcher using .NET built-ins. Images run in Core only to resolve the installed SkiaSharp/Svg.Skia libraries through ServiceStudioContext.
No extra packages or downloads are required.

```text
oml font woff2 Brand.ttf Brand.woff2
oml font batch fonts --out web-fonts
oml image Hero.png --to webp --max-width 1280 --quality 85
oml image Logo.svg --to svg --precision 3 --out Logo.min.svg
oml image Logo.svg --to png --max-width 256
oml image batch images --to webp --max-height 800 --out web-images
oml image batch icons --to ico --out icons-ico
```

Never overwrite an input. Existing outputs require `--force`, which replaces the output file only.
Default font output changes the extension to `.woff2`. Default image output is `<name>.optimized.<format>`.
Batches scan one folder without recursion and report per-file errors; any failure gives exit 1, an oml crash 4 (with the bug hint). Name collisions fail rather than silently replacing another result.
JSON reports input/output bytes and ratio (output divided by input); fonts include table tags and sizes, images include formats and dimensions.
Global `--pretty` works for both command groups.

Fonts accept TTF, OTF with CFF, and WOFF1 with zlib tables. TTC collections are refused; WOFF2 reports `already woff2` without writing.
WOFF2 uses a single Brotli stream and null transforms (version 3 for glyf/loca; version 0 for hmtx).
Only reconstructed sfnt tables have four-byte padding, not the Brotli stream.
W3C requires removal of DSIG, head.flags bit 11, and a recomputed head.checkSumAdjustment; all other table bytes are preserved.
Tests independently decode WOFF2, compare all table bytes after those required changes, and verify sfnt checksums.
WOFF1 metadata/private blocks are omitted.

Images decode PNG, JPEG, GIF first frame, BMP, WebP, SVG and ICO. oml reads ICO itself: the largest frame, PNG or BMP (32-bit, 24-bit and palette frames with their transparency mask).
Default output uses the same format. GIF, BMP and ICO input need an explicit `--to`.
Raster output strips metadata and animation. EXIF orientation is not applied. JPEG transparency becomes white.
Resize bounds are positive integers; images shrink with aspect ratio preserved and never grow. Decode and output allocations are capped at 100 million pixels.
JPEG/WebP quality is 1-100 (default 85); PNG stays lossless. Indexed PNG is skipped because SkiaSharp 2.88 has no indexed encoder.
File size can grow; inspect the ratio before using an output.

**ICO** (`--to ico`, from any raster image or SVG): one file with every size in `--sizes` (comma-separated, each 1-256, no repeats; default `16,32,48`, enough for a favicon). For an app icon use `--sizes 16,24,32,48,64,128,256`.
Frames up to 48 pixels are 32-bit BMP with a transparency mask (every icon reader accepts them). Larger frames are PNG (small files; Windows Vista and later and all current browsers read them).
A non-square image is centred on a transparent square, never stretched. Raster input is scaled down in halves (a very wide or tall image before it is padded, so a 20000 x 100 strip needs little memory), then with SkiaSharp's high-quality filter. SVG input is drawn at each size from the vector.
`--max-width` and `--max-height` are refused with ICO output. The report lists `details.sizes` and `details.frames` (`bmp` or `png` per size).
Reading an ICO checks every header before decoding: a frame outside the file, a PNG frame whose own header says more than 100 million pixels, a BMP palette larger than its colour depth allows, and 16-bit or compressed BMP frames are refused with a clear error.

```text
oml image logo.png --to ico --out favicon.ico
oml image logo.svg --to ico --sizes 16,24,32,48,64,128,256 --out app.ico
oml image app.ico --to png --out app.png
```

**PNG (or any raster) to SVG** has two modes. `trace` (the default) makes real vector paths, for logos and icons. `embed` puts the PNG inside an SVG file as it is: not a vector (it does not stay sharp when scaled up), but the right choice for photos.
Tracing is our own code (no Potrace). The colours of flat areas become the palette (auto: at most 16; `--colors N`: at most N). Anti-aliased edge pixels are read as a mix of two palette colours, so they never become colours of their own.
Each colour is one `<path>`. The largest area comes first. Each layer reaches up to 2 pixels under the layers drawn after it, so neighbouring colours overlap and no gap shows between them; at the outer edge of a shape nothing lies under it, so no dark rim shows either.
Outlines follow the anti-aliasing to a fraction of a pixel. Corners stay sharp (also the two corners of a narrow line end); the rest is fitted with lines and cubic Beziers within `--tolerance` pixels (default 0.3, or 0.6 for an image without anti-aliasing). Holes stay holes.
`--min-area` drops shapes and holes smaller than this many square pixels (default: the larger of 4 and width x height / 50000). When nothing is left, the command fails and says so.
`--alpha-threshold` (default 128) is the alpha from which a pixel counts as opaque (128 itself counts). Semi-transparent areas become solid or go; when a shadow or a see-through shape covers more than 5% of the visible area, `details.note` says so.
A background colour stays a shape: a logo on white gives a white rectangle under the logo. `--transparent-bg` leaves out the colour that fills at least half of the border and touches all four edges (`details.removedBackground` names it); when no colour does, the note says that nothing was left out.
The SVG has the `viewBox="0 0 <width> <height>"` of the source and goes through the SVG optimizer below (default profile). `--max-width` and `--max-height` shrink the image before tracing. Tracing is limited to 16 million pixels and needs about 50 bytes per pixel (800 MB at the limit); a 1024 x 1024 logo takes under a second, 4096 x 4096 about 10 seconds.
The report has `details.mode`, `colors`, `paths` and `decimals`. When flat colours cannot match the image (a photo or a gradient), `details.note` says so and suggests `--mode embed`; the SVG is still written.
Thin lines survive down to about 1 pixel wide; for small icons, trace a 2x rendering. Text is traced as shapes.
Tracing options (`--mode`, `--colors`, `--tolerance`, `--min-area`, `--alpha-threshold`, `--transparent-bg`) are refused for an SVG input. In a batch they apply to the raster files, and each SVG result says in `details.note` that they were not used.

```text
oml image logo.png --to svg --out logo.svg
oml image logo-on-white.png --to svg --transparent-bg
oml image icon.png --to svg --colors 3 --tolerance 0.5
oml image photo.jpg --to svg --mode embed --max-width 1200
```

**SVG optimization** (`--to svg` on an SVG) is our own code, written after the ideas of SVGO (MIT). The default is safe wherever the SVG is used: as `<img>` or a CSS background, inlined in a page and styled by page CSS, or as a sprite that other files point into (`icons.svg#home`). It removes:

- comments (except `<!--!` notices), the XML declaration, a plain DOCTYPE, metadata, editor elements and attributes (Inkscape, Sodipodi, Illustrator, Sketch, Figma) and unused namespace declarations;
- definitions without an id (nothing can use them), empty groups without an id, empty attributes, and initial values that page CSS cannot see through (such as `opacity="1"`, `x="0"`);
- groups that do nothing; a group with one child moves its attributes down (not onto a child with `transform-origin` or `transform-box`).

It shortens:

- colours (`#ffffff` to `#fff`, `rgb(255,0,0)` to `red`, `white` to `#fff`);
- path data: absolute or relative per segment, H/V/S/T shortcuts, no repeated letters, the fewest separators;
- a transform on a path, applied to its data when nothing depends on it (no gradient, clip, mask, filter, marker, `transform-origin` or `transform-box`; a stroke, also one from a `<use>` that shows the path, allows a translation only);
- neighbouring paths with the same attributes and no id, merged into one when they do not touch and have no stroke.

It keeps every id and the definitions that carry one, style attributes (they beat page CSS), explicit inherited values such as `fill="#000"` (page CSS on the `<svg>` would reach the element without them), the element names other than `g`, the viewBox, the root size, text with its spaces, and `<title>` and `<desc>` for accessibility (`--strip-title` removes both).
`--remove-ids` also removes definitions and ids that nothing in the file uses (`<symbol>` and `<view>` ids stay). Use it only when no other file or page points into this SVG.
`--aggressive` is for an SVG used only as `<img>` or a CSS background: it includes `--remove-ids`, writes style attributes as presentation attributes when that is shorter, removes inherited initial values that nothing above changes (`fill="#000"`, `stroke="none"`), and turns rect, line, polyline and polygon into paths when that is shorter. Page CSS on an inlined SVG can then show a different result.
With a `<style>` element the structure and the style attributes stay (a stylesheet can select by element and position, and a style attribute beats it); the stylesheet only loses its comments. Scripts, event attributes and animation turn off every change to elements and attribute values (a path morph needs its commands as written); only comments, metadata, editor data and whitespace go. `<script>` content is never changed. With markers, transforms stay out of path data and rectangles stay rectangles.
`--precision 0-10` sets the decimals. The default is 3 significant digits of the viewBox size (24 gives 2 decimals, 1024 gives 0), then 1 and 2 more if the gate needs them. Coordinates inside filters, masks, patterns, gradients, clip paths and markers keep at least 3 decimals (they are often fractions of a bounding box). Ratios such as opacity and stop offsets keep at least 3 decimals, transforms at least 5.
Quality gate: the original and the result are drawn with Svg.Skia with a long side of 256 to 1024 pixels (1x; browsers often show an SVG larger than its own size) and at up to 4x that. If more than 0.05% of the 1x pixels change by more than 24 of 255, or more than 0.1% of the 4x pixels by more than 64, the next precision is tried. If none passes, or the result is not smaller, the output gets the original bytes, with `details.kept: "original"` and `details.reason`. An SVG that Svg.Skia draws empty keeps the original. Otherwise the report has `details.decimals` and `details.mismatch` (percent of pixels).
The gate compares pixels only. It cannot see an id that another file uses or a page CSS rule, which is why the default keeps ids, style attributes and explicit values.
On 47 real SVGs (icons, logos, illustrations, a Doxygen file with a DOCTYPE) the default made them 36.5% smaller in total and `--aggressive` 36.7%; none was kept back, and headless Chrome drew every result like its original (at most 0.024% of the pixels differ at 4x).

#### Timings (`--timings`)

Add `--timings` to see which phase of a command is slow: `oml apply App.oml spec.json App.staged.oml --timings`. The report gets a `timings` object with whole milliseconds per phase, in the order the phases ran. Without the option the output does not change.

- A phase counts only its own time: the load inside `reopen` counts as `reopen`, and the start of Service Studio's model inside the first load counts as `serviceStudioInit`. A phase that runs more than once is summed. `other` is the time no phase covers; `total` is the whole command.
- It works on the commands that run in Service Studio's model (`apply`, `inspect`, `describe`, `validate`, `install`, `new`, `stats`, `tree`, `find`, `openapi`, `architecture`, `check`, ...). The commands that run without it (`spec`, `doc`, `explain-warning`, `font`, `image`, `doctor`, `explorer-menu`, `dashboard`, `log`) refuse it with exit 2: `--timings is not available for <command>.`
- When the output is a list (`describe` with several names), the list keeps its shape and the timings go to stderr as `{"timings": {...}}`.
- In `oml batch`, add it to a step, or to `oml batch` itself to add it to every step except `spec`. Steps have no `startup`, and only the first step that loads a module has `serviceStudioInit`.

| Phase | What it measures |
|---|---|
| `startup` | From the process start to the command: the .NET runtime, the launcher and oml's own code. |
| `selfTestCheck` | Reading the self-test record. On a Service Studio build not seen before, the self-test itself. |
| `serviceStudioInit` | Starting Service Studio's model API and its widget plugins. Once per process (about 1.5 s). |
| `spec` | Reading, merging and checking the spec files. |
| `load` | Reading and loading a module file. |
| `rules snapshot` | Reading every element of the source for the production rules. Service Studio reads parts of a module only when they are first used, so on a big module this first full read is slow. |
| `flow snapshot`, `flow layout` | The node lists of every flow before the change, and the layout of new or changed flows after it. |
| `validate source`, `validate data`, `validate built`, `validate reopened` | Validation messages (errors and warnings) at each point. |
| `javascript snapshot`, `javascript collect`, `javascript check` | The JavaScript texts of the module, and their syntax check with node.exe (see validate). |
| `build` | The data model, and the spec work outside the other phases. |
| `content` | `copy`, images, scripts, resources, themes, locales, translations and folders. |
| `save scratch`, `reload scratch` | The data model saved to a temporary file and loaded again, so that new entities get their CRUD actions. Skipped when the data phase has nothing to do (see below). |
| `build logic` | Actions, blocks, screens, REST, emails, timers, processes and `edits`. |
| `rules check` | The production rules and the SQL check on the result. |
| `save`, `reopen` | Writing the staged file, and loading it again to check it. |
| `describe`, `inspect` | Building the output of `--describe`, `describe` and `inspect`. |
| `load staged`, `validate staged`, `backup`, `copy` | The steps of `install`. When the write fails and the target is unchanged (a file another program holds open), install says `Nothing installed` and keeps the backup. |
| `close`, `json` | Closing modules, and writing the JSON output. |

**What makes apply faster.**
- The scratch save and reload run only when the spec has a data phase key. A spec whose keys are all in this list skips them: `serverActions`, `serviceActions`, `clientActions`, `blocks`, `screens`, `edits`, `restClients`, `restServices`, `timers`, `processes`, `clientVariables`, `sessionVariables`, `systemEvents`, `onException`, `globalExceptionHandler`, `emails`, `locales`, `translations`, `translate`, `folders`, `tidyFlows`, `removeUnusedDependencies`, `keepComments`. Then the data phase changes nothing, so the module is still the one loaded from the file, and its existing entities already have their CRUD actions. Any other key, even an empty list, keeps the reload.
- In `oml batch`, `apply` takes the module an earlier step already loaded (see the cache above).
- The reopen check after the save always runs: it finds errors that only a saved file shows. There is no option to skip it.

#### More command examples

| Command group | Result or limit |
|---|---|
| version | CLI version, Service Studio build, self-test status, and .NET runtime. |
| openapi | OpenAPI 3.0.3 for own exposed REST APIs. Read only; one JSON file per API. |
| architecture | Application and module layers, dependencies and findings in HTML and optional schema version 1 JSON. |
| describe | Pseudo-code for an action, screen, block, data type, or REST method, with JavaScript code and widget styles. Called bodies by default (`--depth N`, `--depth 0` for signatures). `--in` supplies producer files. `--history` adds who changed it and when. |
| inspect | Entities, structures, action parameters, screens, timers, processes, roles, exceptions, integrations, and references, each list sorted by name. `--history` adds who changed each element and when; `--changed-since` keeps recent changes. |
| find | `qualified`, `path` (for `describe`, `tree` and `edits`), `kind`, `isPublic`, `inputs`, `outputs`, `source`, and a `hint` for ambiguity or no match (`No match:`). Sources: `this module`, `referenced`, `producer file`. Supports `*` and repeated `--in`. With `--text`: ranked `hits` (`kind`, `name`, `path`, `why`, `score`), `searched` and `ms` (see "Knowledge for agents: oml doc, oml doc warning and search"). |
| tree | Element `path`, `kind`, expressions, `ref` targets, `widgetOrder`, and connector `source`/`target`. `--depth N` (all levels by default; `more` marks parts not printed because of it). |
| validate | Starts with `summary` (`module`, `errors`, `warnings`: the totals, warnings counted without `--warnings`). Then errors grouped by message ID; add `--warnings` for the warning list. Each sample names its `module` and its `owner` (the path inside the module; absent for a module-level message). Headless validation never checks JavaScript (Service Studio's editor does), so oml also compiles each JavaScript node (as the body of an async function, so `return`, `await` and `$parameters` parse), Script, and module or Traditional Web screen JavaScript with the `node.exe` that ships with Service Studio. Nothing runs. Each syntax error is an error with id `JavaScriptSyntax`: the line and column in the stored text, and node's message. `apply` checks the JavaScript it adds or changes the same way and refuses to save on a new one (`newErrors`). Without `node.exe` the check is skipped: `note` (validate) or a line in `warnings` (apply) says so. When Service Studio runs with oml studio inside, its own checker does this instead of `node.exe`; `javaScript` names the checker and, for `node.exe`, why not Studio's (see oml studio check). |
| new | Defaults to `WebResponsive`. Use `CrossDevice` for Reactive; also supports `Mobile`, `Service`, `ReactiveLibrary`, and installed kinds. |
| templates | Local samples and bundles, kind, theme, references, blocks, and load refusals. Export bundle modules as `.oml` first. |
| apply | Baseline comparison, model construction, staged save, reopen, and validation. |
| install | Both files must exist. Requires zero staged errors. With `--allow-existing-errors`, staged errors pass when the target has every one of them (same message ID and owner path, duplicates counted); the output then has `existingErrors` and a `note`. Any new error still refuses. The refusal names the flag when all errors already exist in the target. Backs up, copies, checks that the installed file has the same SHA-256 as the staged bytes it validated, and restores the backup on failure. `oml install --batch <index.json>` takes `{"items": [{"staged": "A.staged.oml", "target": "A.oml"}, ...]}` (paths relative to the index folder; the same options). It checks every item first. If any item would be refused, it installs nothing, lists every refusal in `items`, counts them in `summary.refused` and exits 1. When all pass, it installs each item with its normal backup and prints `{"items": [...], "summary": {"items", "installed", "failed", "skipped"}}`. A write that fails stops the batch: the later items are `skipped`. A target or staged path twice in the index, or a target that is also a staged file, exits 2. `oml batch` refuses it, like a single install. |
| api / widgets | Installed type members with `*` wildcards, in any case; no name prints the usage and useful types; a name that matches nothing is tried with an `I` before its last part (`ServerAction` finds `IServerAction`), then exits 2 and lists the closest types, or says there are none. Registered widget descriptor types. |
| translations export | Exports Excel to a file, or ResX to a folder. The 11.55.92 headless host refuses file export/import; `translate` stores module values. |

Most results are JSON on stdout. Usage and launcher diagnostics can appear on stderr.
Exit `0` means success. Exit `1` means failure or attention is needed. Exit `2` means usage or environment failure.
Pre-save problems prevent the final staged save. Post-reopen errors can return exit `1` with `saved: true`.
Read `reopenNewErrors` and the exit code before accepting a staged file.

`apply` already reports errors and warnings (`problems`, `newErrors`, `reopenNewErrors`, `warnings`, `newWarnings`), so run `validate` only before `install`. `created` lists new elements; `changed` lists what apply changed on existing elements, one string each (see below).
To check the result in the same call, add `--describe A,B,...` (describes each named element of the staged file, same output as `oml describe`) and `--describe-created` (describes every element the spec created). The report then has `describe`, an object keyed by name. Names that do not resolve go to `describeErrors` and do not fail the apply.
The report starts with `summary` (`saved` and the counts of `newErrors`, `reopenNewErrors`, `newWarnings` and `problems`, and of `needsApproval` and `breaking` when there are some), then `problems`, `needsApproval`, `newErrors`, `reopenNewErrors` and `newWarnings`, then the long fields. A cut-off output still shows the warnings. `--report <report.json>` writes the full report to that new file (an existing file is refused); the output then keeps the summary, those lists, `warnings` and `describe`, and names the file in `fullReport`. The file cannot be the source, the staged output or a spec.
**oml tidy.** `oml tidy <module.oml> [<staged.oml>] [--flows <pattern>[,<pattern>...]]` redraws flows without a spec file: it is `oml apply` with the spec `{"tidyFlows": [patterns]}`, so the report, the exit codes, the staged-output rules, the in-place rule (no staged path: only with autoApprove.install), the author stamp and the approvals are apply's. Without `--flows` it takes `"*"`, every local editable flow. The patterns are those of `tidyFlows` (element paths, or names with `*`; a pattern that matches no flow is refused, nothing saved). It redraws whole flows: the developer's own drawing of the named flows is replaced, which an edit made by `apply` never does. The report adds `tidied`, the number of flows laid out, and `endsAdded` when a path got its own End (a shared End that would sit far away). Example: `oml tidy Orders.oml Orders.tidy.oml --flows "Order*"`, then `oml install Orders.tidy.oml Orders.oml`. In `oml mcp` it is a `write` tool call, and `oml batch` runs it as a step.
**OutSystems applications are read only.** oml never changes a module of an OutSystems platform or system application (System Components, Service Center, Users, UsersLibrary, Platform Extensibility, LifeTime, Embedded Process Automation, App Feedback, ...) or of one OutSystems owns (OutSystems UI, OutSystems UI Web, Charts, Maps, Now, Sample Data, Templates, Screen Templates, Email Templates, Accelerators). Apply in place, tidy in place, `install` onto one, `apply --batch` in place, `publish` and `references` refuse it with exit 2: "<Module> belongs to <App>, an OutSystems application: oml never changes it. Put a copy of what you need in your own application or a new one." Apply or tidy with a staged output is fine (the original does not change). A module counts as one by its key in the header (Service Studio's own predicates first, `OutSystems.RuntimeCommon.Constants`, which Core asks with no server and no Studio running; oml's list, the same in every environment, where they cannot be read and for what they miss, such as OutSystems Maps), by the applications file `oml studio pull` wrote next to it (`protected`, or an OutSystems application's name), or, for `publish` and `references` of an open module, by its name. Independent Modules (the modules in no application) is the user's and is never refused.

**Production rules (rules.md).** Apply compares the result with the source module by key, so every path counts (edits, creation lists, `remove`, `copy`). Three outcomes:
- Refused, with any flag or setting (rule 2): an existing entity (regular or static) or attribute deleted, an attribute's data type changed, an attribute renamed, an entity deleted and made again with the same name, and a `copy` that holds an entity. The problem starts with `refused:` and says what to do by hand.
- Not saved until the user says yes: the report has `needsApproval: [{ "kind": "delete"|"data", "element", "what" }]`, `next` and exit 1. `delete`: any other existing element deleted (actions, screens, blocks, structures and their attributes, static records, parameters, events, roles, exceptions, site properties, timers, REST methods, processes). `data`: a shorter length, fewer decimals, a new mandatory setting or an auto number change on an existing attribute, a new identifier or multi-tenant setting on an existing entity, and new or changed SQL with `DELETE`, `UPDATE`, `MERGE`, `TRUNCATE`, `DROP` or `ALTER`. Ask the user; on a yes run the same apply with `--user-approved` and a new staged path. The project profile's `autoApprove.deletes` and `autoApprove.dataDeletion` save each kind without the flag. A saved report lists them in `approved` (`by`: `--user-approved` or the setting).
- Saved and reported: renames, edits and restructures of existing elements, and signature changes of public elements. `breaking` lists each change that breaks the modules using a public element (renamed, made private, an input, output or event added, removed or retyped, an input or event made mandatory), with what those modules must do (refresh references, fix callers). Security changes (rule 7) are `warnings`.
In `oml mcp` and `oml code`, `apply --user-approved` is a gated call.
A spec cannot change an element of a referenced module: a same-name entry in `entities`, `structures`, `staticEntities`, actions, `roles`, `screens` or `blocks`, or an `edits` path into it, is refused with "belongs to the referenced module <Module>; it cannot be changed here. Change it in the producer module." Calling or reading it is fine.
A listed existing screen, block, email or theme takes a different `styleSheet`, and a screen a different text `title` and new `requiredScripts` (UI changes). A listed existing screen or block also takes a lifecycle handler that it does not set yet. `changed` lists each one, for example `styleSheet of block Card` or `onParametersChanged of block Badge -> SetX`; the `replaceWidgets` edit adds `widgets of <at>` (one entry per element, however `at` is written), and an existing element made public by any path adds `public of <kind> <name>` (`public of entity Sector`). A creation list never changes existing widgets; `warnings` names the edit op for them.
A `styleSheet` replaces the whole sheet; it is not merged. When an existing non-empty sheet is replaced by one that loses more than half of its characters, or drops selectors the old one had, `warnings` says so: `styleSheet of screen Showcase replaced: 2737 -> 106 characters, 12 selectors gone (...); the whole sheet is replaced, not merged. Read the current one with 'oml describe <module> Showcase --css' and edit it.` This also covers `set` edits and themes.
Give several specs to apply work split into parts in one run: `oml apply src.oml data.json logic.json ui.json staged.oml`. The last argument is the output. Arrays are joined per key, objects are merged, and the report adds `specs`. Two specs that set different values for one scalar, or that create the same element name in one list, are refused with `saved: false` and a problem naming both files. The `edits`, `references`, `copy`, `translate`, `locales` and `tidyFlows` lists are joined without a name check. Each spec reads its `{ "file": ... }` values relative to its own folder.
`oml apply --batch <index.json>` applies a spec to each of many modules in one process, so Service Studio loads once. The index is `{"items": [{"source": "A.oml", "spec": "A.json", "staged": "out/A.staged.oml"}, ...]}`. Paths are relative to the index file's folder. `spec` may be a list of specs, as in a single apply. Every item gets the checks of a single apply: the same refusals and production rules, and an existing staged file is never overwritten. The batch takes no other option. A failed item is recorded and the rest continue. The output is `{"items": [{"source", "staged", ...the single apply fields except `next`, or "error"}], "summary": {"items", "saved", "failed", "newErrors", "newWarnings", "created", "changed"}, "next"}`. `next` is given once for the batch. `newErrors` adds `reopenNewErrors`. `created` and `changed` count the entries of those lists over all items. An item that saved a file with `reopenNewErrors` counts in `saved` and in `failed`. Exit 0 when no item failed, 1 when any failed. A bad index exits 2 before the first apply: a missing file, bad JSON, a missing or unknown key, a staged path twice, or a staged path that is also a source or spec. `apply --batch` is allowed in `oml batch`; it does not end the run's module sharing.
A spec with an unknown key (at any typed level) or a wrong value type is refused before the module loads. The problem gives the path, a `did you mean` hint when a known key is one or two letters away, and a short example for the key. Keys starting with `_` or `$` are free for notes.
The shorthand `oml validate --warnings` omits the required module path. Use the full form in the usage block.

#### Packages, templates, and extensions

`oml new --templates` lists the local template and sample modules and bundles for `oml new --template` (old name, still works: `oml templates`).
An `.oap` (application) or `.osp` (solution) package holds several modules, and no module command reads one: `inspect`, `describe`, `inspect --header` and the others exit 2 with the extract command, and `inspect --in` names the packages of the folder. Extract once, `oml app extract modules/<App>.oap modules/<App>`, and work on the `.oml` files there; `oml create --in <App>.oap` already puts them in `<App>/` next to the package. The map counts a module that is both in a package and in an `.oml` once: the newest file's facts, the package's application, and `repeated` when the copies differ.
`app list` reads application metadata, modules (name, key, kind, byte size), and application dependencies.
For `.osp`, it includes every application and loose module. `app extract` writes `.oml` and `.xif` files with SHA-256 hashes.
It checks all filenames before writing and refuses existing files and duplicate names. Input packages are read only.
When a package has a readable Schema 3 manifest, `app list` and `app extract` read it straight from the package ZIP without loading the model (manifest applications, modules and dependencies; module bytes from the ZIP). A package without a readable manifest falls back to the model path (`LoadApplication`/`LoadSolution`). Either way the output shape is the same.
`app pack` creates `.oap` through `CreateApplication`, `Add`, and `Save`. Supply `.oml` and optional `.xif` files.
It refuses duplicate names or keys. It does not fetch missing modules or create application dependency metadata.
Model load, activation, and IPP refusals are returned in `problems`; they are never bypassed.

`app check <package> --producers <folder|package> [--deep]` checks a package against its producers. For every referenced module it reports a status: `missing producer` (no module with that key was found), `module type changed` (the producer is a different eSpace type than the reference expects), `incompatible element` (with `--deep`: a consumed public element is missing from the producer) or `ok`. Producers come from `--producers`: a folder of `.oml`/`.xif` files (keys are read from the module headers; nothing is loaded) or another `.oap`/`.osp` package (its manifest). `--deep` loads the producer modules to compare the consumed public-element keys; without it, the check stays header/manifest only. The output has `checks` (one per referenced module, with `application`, `dependency`, `module`, `producer`, `status` and a `detail` when not ok) and a `summary` counting each status. Without `--producers` it stops with a usage error. A package that references no other application gets a `note` and no checks. `--deep` is not yet verified on a real exported application with references: treat an `incompatible element` as a hint and check it in Service Studio. A producer that cannot be loaded is `not checked`.

`new --from-template` uses `IApplication.CreateESpaceFromTemplate` with OML bytes.
It creates a new module key and keeps template content, theme, layout blocks, and references.
The kind defaults to the template kind. A requested incompatible kind is refused before saving.
The existing `--template` option still uses `CloneESpace`. These operations have separate model factories.
The template factory can reset module metadata such as the icon. Inspect the result before use.

`extension inspect` reports name, key, actions with parameter types and directions, entities, and structures.
`extension new` creates metadata only. Use `--spec` for action and structure signatures:

```json
{
  "structures": [{ "name": "Item", "attributes": [{ "name": "Label", "type": "Text" }] }],
  "actions": [{ "name": "ReadItems", "inputs": [{ "name": "Limit", "type": "Integer" }],
    "outputs": [{ "name": "Items", "type": "List of Item" }] }]
}
```

Types include basic types, named structures, and `List of <type>`.
Structures support `description` and attributes with `length`, `decimals`, `mandatory`, `default`, and `description`.
Actions support `description`, `function`, `inputs`, and `outputs`. Parameters support `mandatory` (inputs), `default`, and `description`.
The CLI saves to bytes, reloads, and compares signatures before writing the output.
It does not create entity definitions, C# code, projects, or compiled extension binaries. Action `flow` and `locals` are refused.
The C# implementation belongs in the extension's .NET project.

The `module` spec object runs in the data phase. It supports `description`, `javaScript`, `icon`, `isUserProvider`, `isMultiTenant`, and `defaultTheme`.
`icon` is a PNG file path, relative to the spec's folder when the file is there, else to the CLI working directory. `defaultTheme` names one existing theme in the module or its references.
Unknown keys and refused writes become problems and prevent saving. Name, key, and activation code cannot be changed by this object.
`inspect.module` reports these settings, the module key, DBMS, and icon byte size.
See [module settings](spec.md#module-settings) for an example.

#### Dashboard

`oml dashboard [--port N] [--no-open] [--module <file.oml>]` starts a local web dashboard for developers and opens it in the default browser. `--module` opens Check a module with that module (the address ends with `#/check?module=<path>`). It runs until Ctrl+C (or "Stop dashboard" on the page). `oml-dashboard.cmd` next to `oml.exe` starts it with a double-click. It is for people; agents keep using the commands.

The first stdout line is JSON: `{"url": "http://127.0.0.1:<port>/?key=<key>", "workFolder": "..."}`. The port is random unless `--port` (1024-65535) is given; a busy fixed port exits 2.

- **What it is for.** Looking at modules and agent work; it changes very little. The only actions that make something are the Developer tools (converting fonts and images), Architecture (the page), Impact (the application map it builds and the report), the Settings page (the settings of the project you pick), an edit on Memories (a new memory record) and the Clear buttons of oml's own logs. Check a module runs `oml check <module.oml>` and writes nothing. Getting modules copies files into the work folder.
- **Sidebar:** Home; Your module (Get modules, Check a module, Impact, Architecture); Agents (Work with agents, Agent activity, Memories); Environment (What changed); Developer tools; Settings. A page's code loads the first time it is opened. Reading a module element by element stays in the CLI (`inspect`, `describe`, `tree`) and in Service Studio.
- **No typed paths.** Every folder or file a page needs is picked with the dashboard's folder picker: places on the left (this project, recent folders, Desktop, Documents, home, the drives), the folder's subfolders and the files of the kinds the page wants on the right, a filter box, Up, and "Hidden" (hidden and system entries are left out unless it is on). It starts at the last folder used. A browser cannot hand a page a real local path, so the picker reads `GET /api/fs` (no `path`: the places; `path=<folder>&types=oml,oap,md,json,txt,xif,osp&hidden=1`: one folder's entries). The listing only reads: the path is made absolute and normalized first, and network shares, device paths (`\\?\`, `\\.\`), alternate data streams, wildcards and control characters are refused with a 400 that says what to pick instead.
- **Pages:** Home (one setup line from `doctor`, opened for the checks, one line for Service Studio ("Service Studio: connected, all tools work", or what to do; details on click: the build oml checked last, the `oml studio` tools it switched off, Check now (`studio status`) and the open modules (`studio`)) and one for the agent permit; **Needs you** only when something does: a code-mode program that waits (with what it will run and the `oml code approve <id>` command to copy), a setup check that failed, a Service Studio build that switched tools off; the five things done most, each one click: What changed, Check `<module>` (the remembered module, checked at once), Impact, Work with agents, Settings; what the last `oml watch` report lists as changed, every row (the first 8, then "Show all"); and Today: this project's commands and the waiting programs, each with a provenance line), Get modules (see below), Check a module (its own module picker: the modules in use, a file, or every module of a folder; one Check button: `oml check <module.oml>` through `POST /api/module/check`, which takes only the module path and refuses any other field, so rules files, reports (`--out`, `--json`), `--init-rules` and `--team` stay in the CLI; the counts, every finding with its fix, the command; `#/check?module=<path>&run=1` checks at once), Impact (three steps: 1 the module, for which the page builds the application map of its folder itself with `map build` (a map that already reads the folder is rebuilt incrementally; a new one is named after the folder; the folder's own `.oml/map.json` is left as it was), with progress; 2 the element, picked from a searchable list of the module's elements (`inspect --own`); 3 Show impact: `map impact <Module.Element> --html`; the answer first in plain words: the verdict, who uses it (applications and flows), what can break (the flows that call it, directly and through others), what to test; the full report below, with Download HTML), Architecture (`architecture` from the modules in use, picked folders or dropped files; options without typing: a layers file from the picker, a switch for the JSON download, and after the first page one switch per application (`--app` for those left on)), Work with agents (tabs: Ready prompts (exactly three, from `prompts/` next to the skill: First prompt, Update prompt and Continue prompt, each with one line on when to use it, Copy and Read) and Change walkthrough (the page `dashboard --change` opens, with the file picked by the picker)), Agent activity (tabs: Summary (per command: runs, failures, median time, the most common problem); Agent activity (one table of every usage-log command and every code-mode program in `<project>\.oml\codemode\executions`, with a Kind column, the calls that wait for `oml code approve`, and a Clear button on each log); Last session (`afk show`, `afk list`, or one line on how a report is made)), Memories (the records of the project's memory, read from `.oml/memory/memory.wal` (the `memory.log` of 2.2.2 and earlier, imported on the first open): kind, text, why, scope, date; search and filters, "Show replaced"; Edit opens a popup and saving runs `memory add <text> --supersedes <id>` with the record's elements and tags kept, Retract runs `memory retract <id> --why`; both refused while the project's `memory.write` is off, which the page says in one line, and a text that looks like a secret is refused before anything runs), What changed (the application from `studio apps`, "since" as a date that defaults to the last look, one button that runs `watch`; the answer grouped as Added, Changed and Removed modules, each opening to its details; the full last report, the change feed and an application's API folded below), Settings (`#/config`: a project picker (the folder the dashboard started in when it is a project, the recent projects in `%LOCALAPPDATA%\oml-cli\projects.json` that `oml create` and the dashboard add, at most 20, or another folder from the folder picker, with `config init` offered when it has no `.oml/oml-config.json`); a search box; one choice at the top, "Write changes to" Project or Global (the per-user file; Project when a project is open, Global when none is, and then the page names the file); Most used first, then one card per group; each setting on one line with a small source badge (Default, Global, Project or Variable), one plain sentence (the rest behind More), its control, and "Saved" next to it; a change is saved at once with `config set`, which checks it, and only that row changes, so the scroll position and the focus stay; Reset to the default where it differs; the presets of `config presets` folded at the bottom), Developer tools (Images: `image batch` with the ICO, trace and SVG options of the format you choose; Fonts to WOFF2: `font batch`; and text tools that run only in the browser: JSON, XML, CSS and more). Long texts in tables show one line and open whole in a popup with its own scroll. Review, OpenAPI, translations export, test screens and every other form of `oml check` are CLI commands only: `oml review`, `oml openapi`, `oml translations export`, `oml test bdd`, `oml check --diff|--init-rules|--team|--out`.
- **Usage numbers are this project's.** The usage log keeps module file names only, so Home's commands today and Agent activity's table count the lines that name an `.oml` file under the project folder (a bounded walk: at most 20,000 files or 2 seconds); a module of another project with the same file name counts too. **All projects** (a switch on both pages, remembered; `?scope=all` on `/api/overview` and `/api/log`) shows every line. The provenance line says which scope is shown and how many lines all projects have.
- **Idle is idle.** No page polls: Agent activity and the change walkthrough read again when you return to the tab, or on their Read again button. Only work in progress ticks (the spinner's seconds), and the Unix timestamp tool's clock while that tool is open. An old address of a removed page opens where the thing is now (`#/assets` opens the Developer tools, `#/explorer` Check a module, `#/afk` the Last session tab).
- **Tables and sections.** Every table works the same way: a search box, filters where a column has a few values, click-to-sort headers and pages of 15, 30 or 100 rows; a row with more opens below itself. Every section folds, and the page remembers which ones you closed. Buttons are icons where the icon is clear; hover or focus one for its name.
- **Uploads.** A dropped font or image must be what its extension says: the server reads its first bytes, and a renamed or empty file is refused. At most 200 files and 50 MB per file. A second drop while a conversion runs is refused. The Regex tester runs in a background worker and stops after 1.5 seconds, so a pattern that backtracks for ever cannot freeze the page; the text tools take at most a few MB.
- **Timings.** The clock button in the top bar adds `--timings` to the commands that load a module and shows the phases under the CLI line.
- **Links.** `#/check?module=<path>` opens Check a module with that module (`&run=1` checks it at once); `#/tools?tool=images` (or any tool id) opens that tool; `#/activity?tab=session` opens the Last session tab.
- **Reads only, with these exceptions**: the Developer tools, Architecture, Impact (`map build` writes the stored map under `%LOCALAPPDATA%\oml-cli\maps`, and the report a new file in the work folder), Settings (it writes the settings of the picked project with `--dir`, or the per-user global file with `--global` when the page's write target is Global (`scope: global` on `config/set` and `config/preset`; any other scope is refused), and no other file: `oml config set` for one key at a time, `oml config preset` after its preview, `oml config init`; `GET /api/config` also returns `globalFile` and each setting's `source`; the server and LifeTime settings are not shown; never a login or a token, and a locked setting stays as it is), Memories (an edit adds one record with `memory add --supersedes`, a retraction one with `memory retract`; nothing is deleted, the old record stays in the history), and the Clear buttons of the logs. A Clear button names the files and asks first (it cannot be undone); the server deletes only an allow-listed log, chosen by a key, never by a path from the page: `usage` (the usage log and its rotated `.1` file) and `code` (the logs of finished code-mode programs of the start or a recent project; a program that runs or waits for an approval keeps its log). Data is never cleared: not the project memory, staged-output records, the doc cache, or the work folder. The dashboard has no endpoint for `install`, `publish`, `references`, `apply` or `batch`. `pull` saves a copy and leaves the open module unchanged. The dashboard never approves a code-mode program: it shows the `oml code approve` command for your own terminal.
- **Get modules and Modules in use.** Modules in use are the modules the module pages work on, kept in this browser: one list with each module's name, file, where it came from, its role (May change, or Read only: a producer) and a remove button. Sources (tabs): Service Studio (check the open modules, then each is copied with `pull`; nothing is copied without a click), a folder from the folder picker (lists `.oml` and `.oap` files with their subfolders, every file, stopping after 10 seconds and saying so; a package shows its modules with `app list` and extracts them with `app extract`), and dropped `.oml` and `.oap` files (copied to the work folder).
- **No Service Studio dialog on its own.** Home only checks that Service Studio's MCP server answers (the `doctor` check: an MCP initialize, no session), once per dashboard run: it shows that result again until you click "Check again". Listing the open modules (`studio`) and `pull` ask Service Studio for a session, which shows its "allow the connection" dialog once, so they run only when you click their button.
- **Security.** It listens on 127.0.0.1 only. Every API request must send the key from the address in the `X-Oml-Key` header, else 403. The `Host` header must be `127.0.0.1:<port>` or `localhost:<port>`, a cross-site `Origin` is refused, and there are no CORS headers. The page has a strict Content Security Policy. Generated HTML (architecture pages) is shown in a sandboxed frame from a short-lived random address. Large results (zips, `.oap` files, reports) are downloaded from `/download/<id>?key=<key>`: a random id that works for 10 minutes, needs the dashboard key (a link cannot send the header) and the same Host and Origin checks. The dashboard keeps only the file path; a downloaded page is sent with `Content-Security-Policy: sandbox`. No page has a field for a password, key or token.
- **Files.** Paths you pick are only read. Pulled, dropped, extracted and downloaded modules, zips, architecture pages and review reports go to a new folder per action under `%LOCALAPPDATA%\oml-cli\dashboard`, so nothing is overwritten. Uploaded fonts and images (at most 200 MB per request) go to a new temporary folder that is deleted after the answer. A file dropped outside a drop zone is not opened by the browser; the page says where to drop it.
- **Commands run one at a time** in the dashboard process, so Service Studio's model loads once and a module that was read stays open for the next click (as in `oml batch`). A long command (a large architecture page) makes the next ones wait; after 2 seconds the page names the command that runs now.
- Dashboard commands are not written to the usage log: the log is for agent work.

#### Explorer right-click entries

`oml menu explorer` (old name, still works: `oml explorer-menu`) adds right-click entries to Windows Explorer for the current user, so developers can use the converters without a terminal. It needs no admin rights: it writes only under `HKCU\Software\Classes`. On Windows 11 the entries are under "Show more options" (or Shift+right-click).

| Right-click on | Entry | What it does |
|---|---|---|
| `.ttf`, `.otf`, `.woff` | oml: Convert to WOFF2 | `font woff2` to `<name>.woff2` next to the file, then selects it in Explorer. |
| `.png`, `.jpg`, `.jpeg`, `.webp`, `.gif`, `.bmp` | oml: Optimize image | `image --to webp` to `<name>.optimized.webp`, then selects it. |
| `.svg` | oml: Optimize image | `image --to svg` to `<name>.optimized.svg`, then selects it. |
| `.png`, `.jpg`, `.jpeg`, `.webp`, `.gif`, `.bmp`, `.svg` | oml: Convert to ICO | `image --to ico` (16, 32 and 48 pixels) to `<name>.ico`, then selects it. |
| `.png`, `.jpg`, `.jpeg`, `.webp`, `.gif`, `.bmp` | oml: Trace to SVG | `image --to svg` (trace) to `<name>.svg`, then selects it. When the image looks like a photo or has semi-transparent areas, a message box shows the note. |
| `.oml` | oml: OpenAPI | `openapi --out <the file's folder>`, then selects the first file. Refuses when a file exists. |
| `.oml` | oml: Open in dashboard | `oml dashboard --module <file>` in a minimized window; the browser opens Check a module with it. Each click starts a new dashboard; close its window to stop it. |
| A folder, or the empty space in an open folder | oml: Convert all fonts to WOFF2 | Every `.ttf`, `.otf`, `.woff` in the folder (not subfolders) to a new subfolder `woff2`, then opens it. |
| The same | oml: Optimize all images | Every image above (WebP for raster, SVG for SVG) to a new subfolder `optimized`, then opens it. |
| The same | oml: Architecture report | `architecture --in <folder>` (subfolders included) to `architecture.html` in the folder, then opens it. Refuses a whole drive, and a folder with more than 50,000 files and folders or more than 8 folder levels: use `oml architecture` in a terminal for those. |

- **Never overwrites.** When an output exists, the entry uses the next free name: `Logo.optimized (2).webp`, `woff2 (2)`. OpenAPI is the exception: it refuses, as the command does.
- **One item at a time.** The entries appear when one file or folder is selected. For many files, use the folder entries.
- **Failures are visible.** Every run adds a line to `%LOCALAPPDATA%\oml-cli\setup.log` (`OML_SETUP_LOG=<file>` moves it). A failure shows a message box with the reason. In a folder action, a file that fails does not stop the others; the message lists the failed files.
- The entries call `"<full path of oml.exe>" setup run <action> "<path>"`. If you move `oml.exe`, run `oml menu explorer` again. Before you delete `oml.exe`, run `oml menu explorer --remove`. A path to `oml.exe` with `%` in it is refused, because Explorer reads `%` as a placeholder.
- A console window may flash for a moment when an entry starts; it closes by itself.

`oml menu explorer --status` lists every entry with its state: `installed`, `missing`, `incomplete` (no command; `oml menu explorer` repairs it), `other oml.exe` (made by another copy of `oml.exe`; `oml menu explorer` updates it) or `not made by oml`.
`oml menu explorer --remove` deletes the entries and the keys oml created for them, and nothing else.

oml marks each key it creates with the value `OmlSetup=oml-cli`. A key with an oml entry name (`oml.*`) without this mark was not made by oml: `oml menu explorer` then refuses and changes nothing (exit 1, the error names the keys), and `--remove` leaves it and lists it under `skipped`. Running `oml menu explorer` again is safe; it updates its own entries.

`oml explorer-menu run <font|image|ico|trace|openapi|dashboard|fonts|images|architecture> <path> [--no-ui]` is what the entries run. `--no-ui` prints JSON (`ok`, `output`, `open`, `message`, `log`) instead of opening Explorer or showing a message box; exit 0 ok, 1 failed. Started from a terminal without `--no-ui`, it prints the same JSON and also opens the result. `setup.log` keeps its last 1000 lines once it passes 256 KB. `--registry-root Software\oml-setup-test-<id>` is for the tests only: it writes under that throwaway key instead of `Software\Classes`.

#### Setup check

`oml doctor` checks the setup and says what to fix. It works even when Service Studio does not load.
It runs these checks, in this order. Each one has a `status` (`ok`, `warn`, `fail` or `skip`), a `detail`, and a `fix` when it is not `ok`.

| Check | What it looks at |
|---|---|
| serviceStudio | The Service Studio folder (`OML_SERVICE_STUDIO`, or the default) and its version. |
| dotnet | The running .NET runtime, against the one Service Studio needs. |
| model | Service Studio's model API assemblies load. |
| selfTest | The self-test passed on this Service Studio build. |
| studioMcp | Service Studio's MCP server answers. It must be 11.55.91 or later for publish. Optional. |
| browser | Edge or Chrome for `oml browser`. `OML_BROWSER` wins. |
| path | The folder of `oml` is on PATH. |

`ok` is `false` when any check fails. The exit code is `0` when nothing fails, and `1` otherwise.
`--text` prints one line per check, with the fix below each warning or failure.
`--selftest` runs the self-test now. Without it, the check reads the saved result. `oml doctor --selftest --show` prints the whole self-test report instead of the checks (old name, still works: `oml selftest`).
A self-test that does not finish in 10 minutes stops the process with exit 2 and an error (`OML_SELFTEST_LIMIT_SECONDS` changes the limit, and `OML_SELFTEST_RECORD` names another file for the record of checked builds; both for tests only).

#### Service Studio publishing and reference refresh

Requires Service Studio 11.55.91 or later, running with its MCP server started.
Use **Edit > MCP Server > Start MCP server**. The default port is 41820; override it with `OML_STUDIO_PORT`.

| Command | Behavior |
|---|---|
| studio | Checks the connection and lists open modules. |
| pull | Saves the module open in Service Studio to an `.oml` file (default `<Module>.oml`; `--out` for another path). Needs Service Studio 11.55.93 or later. Opens an edit session, saves the working copy with an empty change, copies it, and ends the session; nothing is merged, so the open module does not change. Refuses an existing output file, and refuses when another agent already has an edit session on the module (Service Studio allows one). With several open modules, name the one to pull. Then it validates the copy: with errors it exits 1 with `errors` and `attention`. Service Studio's MCP has no plain save (Ctrl+S), so a pull copy can show errors that the open module does not have. When the copy has errors, pull also asks Service Studio (`getValidationMessages`, errors only) for the open module and marks each sample `inStudio: true` or `false` (same message ID and text, ignoring spacing and a final dot; then same ID). `attention` gives both counts. It says "save the module by hand (File > Save As) and use that file" only when Service Studio lists no errors at all. When Service Studio lists errors that do not match, it says to compare them by hand. If the call fails or takes over 30 seconds, `inStudio` is absent and `attention` says the comparison was not possible: ask the user whether Service Studio shows the same errors. Exit 0: a clean copy. Exit 1: the copy is kept but has errors. Exit 2: refused or failed. |
| publish | Calls `omlPublish`. Opens a file first; a file Service Studio is still loading answers "busy", and publish tries again for up to 2 minutes. Adds a `warning` when the open module has version "0": a copy extracted from an `.oap` fails to publish with "A concurrent publication was detected". A new module also has version "0". **A file whose module is already open:** Service Studio's MCP cannot load a file into an open module, so publish compares the file with the open copy (an edit-session save). When they differ only in theme style sheets and script code, it sets those texts in the open module (`applyModelApiCode`, then `omlMerge`), checks them, publishes, and says so in `warning` ("these texts were set in the open copy from the file"). Any other difference (widgets, logic, data) is refused with nothing changed: close the module in Service Studio and run again, or publish the open copy by name. Unchanged `replaceWidgets` keep their widgets (see `oml spec edits`), so a library cycle that changed only CSS and JavaScript can publish without closing the module. When Service Studio skipped the upload (the server already has this version), `warning` says nothing new was deployed. |
| references | Calls `omlRefreshReferences` for Refresh All. Output has `refreshed`. When Service Studio answers that it is busy, nothing was refreshed: `refreshed: false`, `message`, exit 1. Does not add references or write the passed file. Save or publish the open module. |

Publish exits `0` only when `published` is true.

**Write-back after a push.** When `oml publish <file>` pushes texts into the open module and publishes, oml writes the open copy over the file and keeps a `<file>.<time>.bak` (`fileUpdated`, `backup`). The next cycle then starts from the server's version. A file built from an older version than the open module is refused before anything changes, with the steps to get the current one; Service Studio would answer "A concurrent publication was detected".

**Consumers.** A consumer serves its own copy of a producer's theme and scripts, made when the consumer is compiled. Theme and script changes reach a consumer only when it is republished. `consumers` lists the modules to republish, each with `open` and `next`. They come from the publish result's Outdated Consumer message and, after a theme or script push, from the `.oml` files next to the file.

**Tabs.** `oml studio tabs` lists the module tabs with their labels, from the window that has module tabs (Service Studio can have several windows). With Service Studio running and no module tab open, it answers `tabs: []`, `windows` and `next` (exit 0); exit 2 only when Service Studio is not running or no window of it is found, and the error says which. `oml studio close <Module>` for a module that is not open says so and lists the open modules (or that none is open), and when it closes a tab it answers `stillOpen` as a list, empty when it was the last. `oml studio focus` brings that window (or one with no tab) to the front: exit 1 when Windows keeps another window in front, 2 as for `tabs`. `oml studio close <Module>` closes one tab, by exact label, and checks the open-module list afterwards. It refuses when no tab or several tabs have the label, and when the tab is marked `* ` (unsaved): the save prompt cannot be answered from outside, so save or publish first. `oml publish <file> --close` closes the tab only when the file cannot be pushed as texts. Do not use computer use's `open_application` for a running Service Studio: it opens a second, empty window; use `oml studio focus`.

**Open from the server.** `oml studio open <Module> [--environment <host>]` finds the module on the environment Service Studio is logged in to (`searchApps`) and opens it in a new tab (`openModule`), without moving you off your tab. Exact name, any case; several matches or none refuse, with the server's close names. A module already open answers `alreadyOpen`. `--environment` is needed only when Service Studio's windows are logged in to several environments. Output: `module`, `application`, `environment`, `status` (`opened`, `alreadyOpen`, `opening`, `notOpened`), `message`, `tabId`. Exit 0 for opened or already open, 1 otherwise. Needs Service Studio 11.55.99.65452 or later; older builds refuse with the manual step. In `oml mcp` and `oml code` it is a gated call.

**Service Studio builds.** From 11.55.98.65437 Service Studio lists the open modules with `listOpenModules` instead of `listApps`; oml reads the server's tool list and uses whichever it has, so `pull`, `publish`, `references`, `query --live` and `studio` work on both. `oml studio` also prints the server's own line (`server`: "Service Studio <version>, MCP contract <N>.", null on builds without one) and `canOpen`. The environment page's Recent modules list and the application page's Add Module work by clicks only. To get a module as a file instead, use `oml studio pull`.

**Batch publish.** `oml publish --in <folder> --order <order.json>` publishes many modules, one after the other, in the order of the file (the output of `oml architecture --publish-order`; only `order[].module` and `order[].file` are read). Each module goes through the same single publish as `oml publish <file.oml>`, including the version 0 `warning` (only on a module that did not publish). Before anything is published, oml finds the file of every module in the folder (subfolders included): it looks for the file name in `file`, else `<module>.oml`, and checks that the file holds that module. A module that is missing, a file name used twice, a file with another module, a module from a package (`.oap`), or a module that is already open in Service Studio gives exit 2 and nothing is published. **Batch publish stops at the first failure.** The modules after it are not tried. Stdout: `total`, `published` (the number that went through), `stoppedAt` (null when all went through), `results` (module, file, `published`, and `warning`, `error` or `result` when there is one), `notRun` (the modules not tried, in order) and, after a failure, `manualStep`. Exit `0`: all published. Exit `1`: a module did not publish. Exit `2`: bad input, a missing folder or file, or a refusal (it keeps its own code). Exit `4`: oml crashed (`hint` says so); the report is kept. oml leaves the modules it opened open in Service Studio. To run the batch again, close them first: the open-module check refuses them. A manual 1-Click Publish in Service Studio is the fallback: publish the module in `stoppedAt`, then open each module in `notRun` and publish it, in that order. `oml batch` and the dashboard refuse `publish`, as before. Service Studio opens each file, so only a person runs it: in their own terminal, or through `oml mcp`'s gated tool; from an agent's shell it exits 2.
Compare `status` without case sensitivity: `success`, `blocked`, `failure`, or `timeout`.
For `Blocked`, ask the user to enable automatic merge and publish in the MCP Server approval dialog.
The authorization token is cached in the temp folder. The CLI requests authorization once more after a server restart.
Open-module publishing, studio status, and reference refresh were verified on Service Studio 11.55.92; publishing took 9 seconds.

Publish the reviewed file, or explicitly select the open copy by name:

```powershell
oml publish App.oml
oml publish App
```

A file that Service Studio must open is opened only for a person: from an agent, `oml publish App.oml` exits 2. Ask the person to run it in their own terminal, or call it through `oml mcp`'s gated tool (the person approves it). `oml publish App` opens nothing. oml launches Service Studio (opens a file, `oml studio start`) one launch at a time per machine, and starts a new Service Studio at most 3 times in 10 minutes: a file opened in a Service Studio that already runs is no start (a batch publish into it is never stopped). The next start exits 2 and says when it is allowed again. The person can allow their own agent for a while: `oml studio permit --until <HH:mm | date-time> --environment <host>` in their own terminal (at most 24 hours ahead); the answer is the permit as `oml studio permit` shows it (`created` is the time it was made), with `new: true` when this call made it. Until then an agent's `oml studio start` and its opening of a file (publish, `publish --in`, references) count as a person's, only when the environment is the one Service Studio is signed in to (for a start, the last one `oml studio` saw); an unknown environment is refused. One launch at a time and the 3-in-10-minutes limit still apply, and each launch is a line in `%LOCALAPPDATA%\oml-cli\studio-permit-log.txt`. `oml studio permit` shows the permit (environment, until, minutes left, launches); `--revoke` removes it. An agent, and oml mcp's gated tool, cannot make or revoke one: refusals end with the command to give the person.

#### oml studio inside Service Studio: start, setup, status, apps, modules, versions, consumers, uses, search, deps, layout, api, changes, pull, check

oml has a part that runs inside Service Studio (`studio/` in oml's source, `bin\studio` in the release zip; it started from o11-mcp, MIT). It is a .NET startup hook that serves MCP on `127.0.0.1` only and reads the environment with Service Studio's own signed-in session, so it needs no login and none of the API permission. It has oml's version. oml calls only its read tools; its own tools that change a module or an application (upload, convert, layout, a dependency, create, clone or move a module, edit an application) refuse one Service Studio flags as OutSystems' (`StudioFlags`; Independent Modules is the user's), with the message oml uses.

**oml studio start.** Starts Service Studio with oml inside it: `DOTNET_STARTUP_HOOKS` is set for that one Service Studio process only (never `setx`, never a user or machine variable), so a Service Studio started any other way loads nothing of oml. The add-on's files are copied from `studio\` next to `oml.exe` into the data folder (`bin\<version>`), so a running Service Studio never locks oml's folder. Service Studio must be closed first (the hook loads only at its start): running without oml, or with an older one, is refused with exit 2; running with this version answers `running: true`, exit 0. Output: `started`, `pid`, `serviceStudio` (the exe, from `OML_SERVICE_STUDIO`), `version`, `addin`, `home`, `next`. **oml studio setup [--remove].** Adds (or removes) the Start-menu shortcut "Service Studio (oml)", which runs `oml studio start` (minimized, Service Studio's icon); `OML_STUDIO_START_MENU` puts it in another folder (tests). An older "Service Studio (bridge)" shortcut there is named under `otherShortcut`, never removed.

**How oml finds it.** The data folder: `OML_STUDIO_HOME`, else `%LOCALAPPDATA%\oml-cli\studio`, with the bearer token in `token` (readable by the user only), the port in `config.json` (`port`, default 48720; `cacheSeconds`, default 300), `studio.log` and `downloads`. `OML_STUDIO_DISABLE=1` in Service Studio's environment keeps it off. Bare `oml studio` prints Service Studio's own MCP server as before and, under `omlStudio`, this part: `ready`, `version`, `oml` (this oml's version), `serviceStudio`, `environment` (host), `user`, `tools`, `missingTools` (read tools oml uses that it lacks), `next`; when it does not answer, `ready: false`, `error` and `next: oml studio start`. The exit code is the Service Studio MCP server's, as before. No token, no answer, a refused token, or a Service Studio that is not signed in: exit 2 with what to do. A tool it lacks: exit 2 with `missingTool`. An older one than this oml still answers, with `studioVersion` and a `next` that starts by saying to restart Service Studio with `oml studio start`. Every command checks the sign-in first (`status`, about 0.01 s).

| Command | What it reads |
|---|---|
| `studio apps [--filter <text>]` | Applications: `name`, `kind`, `key`, `modules`. `serviceCenterNote` where Service Center is listed: the module list has no ServiceCenter module (`studio api "Service Center"` shows it); the same in `studio modules` (also `--filter ServiceCenter`), and `versions`/`consumers ServiceCenter` refuse with it. |
| `studio modules [--app <Name>] [--filter <text>]` | Modules: `name`, `kind`, `application`, `version` (the latest upload), `uploadedBy`, `uploadedDate`. `--app` is the exact name; an unknown one lists the closest. |
| `studio versions <Module>` | `publishedVersion` and `versions` newest first: `version`, `published`, `uploadedBy`, `uploadedDate`, `comment`. |
| `studio consumers <Module> [--element <Name> [--kind <Kind>]]` | The modules that reference the module, or one of its public elements: `name`, `application`, `key`. These are references, from the consumers' published versions, not uses: `oml map uses <element>` says which flows call it. An extension has no consumer list: `covered: false`, exit 1; `extensionChecked: false` (exit 1) when the module list could not say. |
| `studio consumers A,B,C` / `<Producer> --element X,Y` | Several in one call (a few at a time inside Studio): `total`, `failed` and `modules` (`module`, `application`) or `elements` (`element`, `producer`, `kind`), each with its own `total`, `returned`, `consumers`. A name that fails is a row with `status` and `reason` (exit 1); the rest still answer. An extension's row has `status: notCovered` (counted in `notCovered`, exit 1); `extensionUnknown` when the list could not say. |
| `studio search "<text>" [--producer <Module>] [--kind <Kind>]` | Public elements as Manage Dependencies lists them: `name`, `kind`, `producer`, `description`. The text may be left out (or empty) when `--producer` or `--kind` narrows it. |
| `studio deps <App> [--limit N]` | The applications it depends on, as the server lists them (no system ones: `note`); `next` pulls them all, also those `--limit` leaves out of `dependsOn`. An application the environment does not have (here, in `api`, and a module in `versions` and `consumers`) is an error with the closest names (or every application) and a `next` on the closest one. Closest means a near spelling first (`oml222thme` gives `Oml222Theme` before `OML`), then names that contain the word, then names inside it. Where Service Studio's message names one of its own tools (`listModules`), oml says the oml command (`oml studio modules`). |
| `studio check <Module> [--keys <key>,...] [--cached]` | Service Studio's own TrueChange (Verify) messages of the module open in it, every one, as its TrueChange tab lists them (see below). Exit 1 when there are errors. |
| `studio api <App>` | What the application exposes, who uses it and what it uses, as the server describes it (no module is opened): `url` (its live address, with `urlSource`; else `urlNote` says why there is none), `details` (`kind`, `description`, `revision`, `modules`), `exposes` (`application`, `kind`, `apiHash`, `modules`), `consumedBy` (each application that uses it: `consumer`, `kind`, `apiHash`, `inApplication`, and its own `modules` with the elements used) and `consumes` (each application it uses: `producer`, `kind`, its `modules` with the elements used; system applications too, `consumesSource`). Both lists are completed from the dependency graph, since the server's answer leaves applications out: such a row has `fromDependencies` true and `elementDetail` (why its modules are not known) instead of `modules`; `consumedBySource` says what was asked. The graph leaves out system applications: a system application's `consumedBy` is completed from Studio's module consumers instead (`fromModuleConsumers`; its extensions have no consumer list, said in `consumedBySource` and `notes`), and `consumes` can't add a system application whose answer leaves this one out (`consumesSource` says so); `listed` false marks a consumer not in the application list. Each module: `module`, `key`, `kind`, `shownAs` (`(System)` for ServiceCenter), `consumingModules` (rows merged, one per consuming module), `elements` (`name`, `kind`, `description`), all of them; `notes` says once how many elements have no description and how many used elements' `kind` is not known (those fields are then absent). `consumes` asks only the applications it may use (dependencies and system applications, then those whose ownership Studio could not tell); `consumes` and `consumedBy` share one deadline, and one not asked is named under `problems`. A part the server did not answer is left out (never an empty list); a part present may lack what its problem names (a failed graph call, this application's own dependencies included); each is in `problems` (`part`, `reason`), exit 1, and `next` says which. An oml studio older than this oml leaves `consumes` out with a problem: restart Service Studio with `oml studio start`. |
| `studio changes [--since <date>] [--app <Name>] [--limit N]` | What was published since the date (default: the last 7 days), newest first: `module`, `application`, `version`, `by`, `byName`, `at`, `comment`; `source` says ListCommits, or the module list (each module's latest upload only) where the server does not answer that. `operations` lists the developer and module of the developer operations Service Studio reports since then. `--app` keeps one application (and its modules' operations); `--limit` keeps the newest N and says so. The server's commits carry no application: each row's comes from the module list, and `applicationNote` names the changes whose module the list no longer has (no application: `--app` leaves them out and says how many). A module list that cannot be read is `applicationNote` (exit 0) without `--app`, and an `Applications` problem (exit 1) with it. Team data: it stays on this computer. |

Lists print `environment`, `total`, `returned` and the rows; every row by default (no limit is sent, and oml studio answers the whole list, also past 2000 rows); `--limit N` (1 to 2000) keeps the first N. oml studio keeps what it fetched for 5 minutes: `cacheAgeSeconds` says how old the answer is (0: fetched now; `cacheNote` when kept), and `--refresh` fetches it again. After a publish through oml, oml studio drops what it kept from before it, so the next reads fetch again by themselves; a publish in Service Studio is not seen (only `versions` checks the module list's latest version, which is kept too), so use `--refresh`. When `--limit` left rows out, `next` starts with "N more" and says to leave out `--limit` or narrow (by a filter the command does not have yet); else it names the next command. Measured on a Personal Environment (175 modules), fetched: apps 3 s, modules 1.6 s, versions 2.4 s, consumers 2.3 s, of one element 5 s, search 1.8 s, deps 2.7 s; kept, a few ms. Eight modules' consumers in one call: 3.4 s.

**pull <Module> [--version N|published|latest] --out <file.oml>.** One version (default the published one) into a new file; an existing file is refused. Output: `module`, `version`, `published`, `file`, `bytes`, `sha256`, and the publish note: a file from the server is for reading, comparing and checking, not for a change to publish.

**pull --app <Name>[,<Name>...] | --all --out <folder> [--version published|latest].** Every module of the applications (or of the environment) into `<folder>/<App>/<Module>.oml`, one folder per application. The module list is always read fresh; the modules that need a download go in one `downloadModules` call (four at a time inside Service Studio) into a staging folder that is removed after, so the folder holds one manifest, oml's (an older oml studio without it: one call per module). An application name that is no valid folder name is made safe the same way every run: characters Windows refuses become `_`, a trailing dot or space becomes `_`, a device name (CON, NUL, COM1, ...) gets `_`; when two names give one folder, the second gets `~` and 8 hex characters of its name's hash. A module in no application goes to `(no application)/`, never the root. The folder holds two files of oml's:
- `oml-studio.json`, the manifest: `environment`, `applications` (real name to folder) and per module key `name`, `application`, `file`, `mode` (published or latest), `version`, `versionId`, `latestSeen` (the latest upload when it was pulled), `published`, `bytes`, `sha256`, `pulledAt`. oml studio's own `downloadModules` keeps the same file in the folder it is given.
- `oml-applications.json`: the application of each file by its path. `oml map build`, `architecture` and `check` read it for a loose `.oml` (in the file's folder or the two above), so `oml map overview` groups the pulled modules by application; a file whose application changed is read again.

A rerun downloads only what changed: a module whose latest upload is still `latestSeen` and whose file still has its hash is not downloaded; one with a new upload is downloaded and kept only when the version or bytes differ (an upload that was not published keeps the file). A republish of an older version without a new upload is not seen: delete the file to pull it again. A module that moved to another application moves to that folder (`moved`: `from`, `to`), never in two places. A file oml did not write, or that changed since, is never overwritten: `skipped` with the reason, exit 1. An extension or a module never published has no OML: `skipped` with the reason, no problem (exit 0). A folder pulled from another environment is refused. Output: `modules`, `applications` (name and folder), `downloaded`, `unchanged`, `files` (the downloaded ones, up to 100), `moved`, `skipped`, `failed`, `notListed` (in the manifest, no longer listed: left as they are), `manifest`, `next`. OUIAI (5 modules, 3.7 MB) took 23 s the first time and 1.7 s the second.

**OutSystems applications.** `pull --all` leaves out the OutSystems platform, system and OutSystems-owned applications (Service Studio's own ownership predicates, named in each row's `StudioFlags` when true for its key: a system, read-only or protected one counts, `[]` does not, `null` is unknown; then oml's list by application and module key): `skipped` lists each with `application`, `modules` and the reason, and they do not make exit 1. Named, they are pulled for reading: `pull --app "OutSystems UI"` (its entry in `applications` has `protected: true`), and `pull <Module>` of one adds `application`, `protected` and a `note`. The manifest entry has `protected: true` and the applications file lists the file under `protected`, so apply in place, install and publish refuse it (see apply). Independent Modules is pulled as any application.

**check <Module>: Service Studio's own verdict.** Headless validation is close to Service Studio's but not the same: `studio check` asks the module open in Service Studio for its TrueChange messages (the `getTrueChange` tool: Service Studio's `ESpace.Verify`, which brings its verify caches up to date as the TrueChange tab does; the module is not changed). Output: `module`, `source` (`verified`, or `cached` and why), `errors` and `warnings` (shown ones), `hidden` (warnings someone hid), `total`, `returned`, and `messages`: `id` (Studio's message id), `type`, `isError`, `hidden`, `message`, `detail`, `extraInfo`, `helpRef` (Studio's help topic), `helpUrl`, `element`, `elementKind`, `elementKey` (the GlobalKey oml reports), `path` (names from the module down), `properties`, `parameters`, and `start`/`length` inside an expression; empty fields are left out. `--keys` keeps the messages on those elements or inside them and adds `keysAsked`, `keysFound` and `keysMissing` (every key not found; exit 1), sorted by why in `note` and `next`: `keysMalformed` (not `<moduleKey>*<elementKey>`: correct it), `keysOtherModule` (`key`, and `module` when the module list has it: the part before `*` is another module's key, so check that module), and the rest, this module's keys the open copy lacks: it is another version (open the changed file in Service Studio again). When Service Studio could not verify just now, `source` says `cached: ...`, the exit code is 2 and the messages are not a clean result. `--cached` reads the caches as they are. The module must be open in Service Studio; name it (or give its module key). When the name is open in more than one tab, the error lists each tab's tabId, and that tabId picks one (`oml studio open` prints it too); a tabId stops matching once its tab closes, and the error then says to use the name.



In `oml mcp` and `oml code` the lists and check are read calls, pull is a write call, start and setup are gated. `commands.studio` off refuses them all.

**status: the update canary.** Service Studio updates itself, and oml studio finds what it drives there by name, so a build can drop a member and one tool then fails. `oml studio status` reads oml studio's own probe (`Capabilities`: each group `ok`, `ok, through ...` or `ok, with less: ...` (it works without a member it names, and says what it does instead: `degraded`), or what is missing, with the tool that calls it), adds oml's side (the read tools this oml calls that the running oml studio lacks) and says which tools are off before you hit it: `canary.serviceStudio`, `changed` and `previous` (the build differs from the one oml saw last), `ok`, `toolsOff`, `off` (per group: `tools`, `because`), `degraded`, `capabilities` (every group), `summary`, `next` (both name the degraded groups too). Exit 0 when every tool resolves, 1 when some are off, 2 when oml studio does not answer (`lastCheck` is then what oml saw last). The build last seen is kept in oml's local state (`%LOCALAPPDATA%\oml-cli\studio-canary.json`), never in Service Studio. Bare `oml studio` carries the same `canary` under `omlStudio`; `oml doctor` adds a `studioCanary` warning only when the installed Service Studio is not the one last checked or the last check found tools off (it never asks Service Studio); the dashboard's Home page shows the record and a button that runs the check. Do not call a tool listed in `toolsOff`.

**uses <Element>[,<Element>...] [--producer <Module>] [--kind <Kind>] [--project <name>] [--no-count].** References and uses in one answer, per element (also `Producer.Element`): `referencedBy` (modules whose published version references it, each with `usages`: the places in it that use it, counted as Find Usages in all Modules does; `--no-count` skips the count, which takes seconds per consumer), `usedIn` (flows that call or read it, from the application map `oml map build` wrote: per module `calls`, `reads`, `flows`; the producer's own flows too, and uses outside the flows, counted with the calls and said apart in `reason`: a screen's or block's expressions, a property that names it), `places` (`studio`, `flows`; `flowsPartial` when the map half did not answer whole), `verdict` (`inUse`, `noUsesFound`, `unknown`), `safeToDelete` (true only when both halves answered, every reference's usages were counted (`--no-count` with no consumer has none to count), every consumer was searched, the map is current and its copy of the producer is the environment's latest version (from the `oml-studio.json` that `oml studio pull --app`/`--all` writes; the latest and an empty consumer list are fetched from the server then, not taken from what oml studio keeps); false when something uses it; null otherwise), `reason`, `studio` (`answered`, `needsStudio`, `notCovered` for an extension's element, `ambiguous`, `notFound`: no module exposes it, `private`: an entity, structure or action the map's copy of the producer defines without public (no consumer can exist); a kind whose public the map does not record (a process, a structure in a map an older oml built) stays `notFound`, `unknown`, step Find Usages; `failed`; a `--kind Action` Service Studio does not find as a server action is asked again without the kind, said in `studioNote`) and `map` (`answered`, `notCovered`: the map does not track this kind's uses, `notMapped`: the map does not hold the producer or the element, its copy of the producer could not be read when the map was built (step Find Usages, not a pull), or is older or of unknown version, `ambiguous`: no producer and several hold the name, or no `--project` and several maps hold the producer, or a map could not be read whole and this one answered (`mapNote` names it, also next to any other status, whose step stands; uses found still give `inUse`, never `safeToDelete` true), `none`) and `mapProject` (the map that gave `usedIn`: `--project`, else the folder's last build, else the only map; once for the answer too when every row has the same). An unknown `--project` is `none`, and `next` lists the maps first. A `--kind` the map's copy of the producer does not define the element with is `unknown`, and `reason` names its kind; a `--producer` whose copy lacks the element while another module of the map has it says that module in `mapNote` and `next`. Without Service Studio the map half answers alone and `studioNote` says the consumers need Service Studio (`oml studio start`); without a map the consumer half answers and `mapNote` says to run `oml map build`. Exit 1 when a row is `unknown`. It is the input for a safe delete and for moving an element to a core module; the change itself is `oml apply` and a person's publish.

**layout <Module> [--flows <path>[,<path>...]].** Where each node and comment note of a module open in Service Studio sits, read only and whole: per flow `path`, `nodes` (`index`, `kind`, `name`, `x`, `y`, `targets` as indexes in branch order, null for a branch that leads nowhere) and `comments` (`index`, `x`, `y`, `text`, `linksTo`, `estimatedWidth`, `estimatedHeight`). X and Y are the top-left corner of the node's icon or the note, in the model's units. The model holds no width or height, so only a note's estimate (from its text, the size a layout places a note by) is given. It reads every logic flow: actions (server, client, service, screen and block actions), Traditional Web screen and block actions and preparations (`.../Preparation`), Reactive and Mobile data actions, exception handler flows (OnException of a UI flow or theme), system events and process callbacks. `flowCount` counts the flows in `flows`. `notRead` (with `notReadNote`) names what the answer leaves out, each with why: process flows (their activities are not logic nodes) and any flow kind this Service Studio build lacks; when it is absent, every flow was read. Needs the module open (`oml studio open`, gated).

#### Environment watch: oml watch

`oml watch [--dir <project>] [--app <Name>[,<Name>...]] [--since <date>]` is one command a developer runs whenever they want to know what the team changed in the environment. It is not a scheduler and uses no agent: nothing runs on its own. It needs Service Studio running with oml studio (`oml studio start`), and `commands.studio` on (it downloads as `oml studio pull` does; off refuses it, in the dashboard and `oml mcp` too, where it is a write call). It changes and publishes nothing in the environment.

What a run does: (1) `oml studio pull --all` into `<project>/.oml/watch/<environment>/modules` (`--app` limits it): only a module whose latest upload changed is downloaded, and the file it replaces is first copied to `previous.next/` (the module is written to `pending.json` before its file is replaced: a run that stops reviews it next time); `previous.next/` becomes `previous/` only after `state.json` is written; (2) each module that changed is reviewed against that copy (`oml review`: what changed, rule `risks`, the findings it introduced), a module that is new is checked (`oml check`: all its findings are new); the whole answers are files in `reports/<time>/<Module>.review.json` (with the `before` and `after` copies it compared) or `.check.json`; (3) `oml inspect --only references` finds a reference to a module the environment does not have (`brokenReferences`; `new` for a new module or when the copy it replaced had no such reference; left out, with a `note`, when that copy could not be read or is missing); (4) one `studio consumers` call says who uses each changed module (`usedBy`); (5) the change feed (`oml studio changes`, each entry's application from the module list of step 1; with several `--app`, only their changes and developer operations, and `applicationsNote` counts what was left out) from the last run minus 12 hours (clock and time-zone slack), or from `--since`: `--since` moves only where the feed starts, never what step 1 downloads (always what changed since the last run), so a feed entry the last run downloaded already is not reviewed again and `next` says so; (6) the report.

The first run for an environment is the baseline: it downloads and compares nothing (`baseline` in the report). The next run compares against it. Delete `state.json` in the environment's folder to start over. `state.json` names the copies the last report compared against (`previous`); when a run could not move them from `previous.next/` to `previous/`, the next run moves them first.

Output (also `report.json`, and `report.md` for reading): `run` (`at`, `environment`, `user`, `previousRun`, `seconds`), `summary` (`changed`, `new`, `unchanged`, `downloaded`, `risks`, `newFindings`, `brokenReferences`, `failedToDownload`, `analysisFailed`, `notRead`: modules oml cannot read (one OutSystems protects: skipped with a note, the download kept, no exit 1), `partsNotRead`, `feedEntries`, `feedPartial`: the feed was not read or a part is under problems; no exit 1 for it), `changed` (per module: `module`, `application`, `version`, `change` changed or new (`copyBefore` missing: pulled before, its copy from then gone), `by`, `at`, `summary`, `risks`, `newFindings` count, `usedBy`, `review` or `check` file, or `error`; `notRead`, `warnings`: what its review or check did not cover, `unreadable`: parts not compared, `referencesNotRead`), `newFindings` (`module`, `rule`, `severity`, `title`, `element`, `detail`, `fix`), `brokenReferences`, `feed`, `pull` (what could not be downloaded, moved, skipped), `warnings`, `files`, `next` ("Nothing new to fix" only when every changed module was compared whole; else it says what was not: modules not read, failed reviews or checks, references not read, parts not read, no broken-reference check when the module list is incomplete, or modules that changed and failed to download). Exit 1 when a module could not be downloaded or analysed, 2 on a usage or environment error. The dashboard's What changed page shows the last report, runs watch, reads the change feed and shows an application's API.

#### Publish a change to a module from the environment

Service Studio publishes a change only to a module it opened from the environment itself: it knows that module's version, while a file from a package is version 0 to it, and the publish ends in "A concurrent publication was detected". `pull` prints this as `publish`, with the commands. To change and publish a module that is in the environment:
1. Open it in Service Studio from the environment: `oml studio open <Module> --environment <host>` (Service Studio 11.55.99.65452 and later; gated: ask the user first). On an older build the user does it: Open from Environment.
2. `oml pull <Module> --out <Module>.oml`: the open module, with its real version.
3. `oml apply <Module>.oml <spec.json> <Module>.staged.oml`, then validate, review and `oml install <Module>.staged.oml <Module>.oml` (with the user's yes).
4. `oml publish <Module>.oml`: ask the user to run it in their own terminal, or call it through `oml mcp`'s gated tool (the user approves it). From an agent's shell it exits 2 when Service Studio must open the file.

A spec written for a copy applies the same way to the file of step 2. If someone publishes the module in between, Service Studio refuses the older copy the same way: start again at step 1.

## Architecture

`oml architecture [--in <folder|file.oml|file.oap>]... [--app <Name>]... [--layers <layers.json>] [--out <file.html>] [--json <file.json>] [--force]`

Read modules and packages without changing them. Repeat `--in`; folders are scanned recursively for `.oml` and `.oap`. Package membership sets each module's application, including loose copies listed in a package. Other loose modules belong to `(no application)`. Repeat `--app` to keep selected applications and their referenced external producers. Package extraction uses a temporary folder that is removed afterwards. Unreadable inputs are skipped with report warnings. Duplicate module names use the first loose file, otherwise the first package copy.

Default output: `architecture.html` in the current folder. `--json` writes schema version 1 data, also embedded in the HTML. Both outputs refuse existing paths (exit 2) unless you add `--force`, which replaces an existing output file. `--force` never overwrites an input (a file you named, a `.oml`, `.oap` or `.xif` file inside an input folder, or the `--layers` file) and never replaces a folder. Stdout reports modules, applications, edges, findings by severity, warnings, output paths and elapsed seconds. Modules load and dispose one at a time.

Layers: `EndUser`, `Core`, `Foundation`; `--layers` also takes `Orchestration` (a name ending `_Orch` is one too): it stays in the Core band, and only the check rules below read it. `--layers` accepts a JSON object such as `{ "Shop*": "Core", "Shop_CW": "EndUser" }`. Matching is case insensitive. Exact names win; wildcard patterns use descending non-wildcard length, then alphabetical order. Overrides precede library/extension/platform classification, then known suffixes, then content. Suffixes: End-user `_UI`, `_Portal`, `_App`; Core `_CW` (core widgets), `_CS`, `_BL`, `_Core`, `_API`, `_IS`, `_Sync`; Foundation `_Lib`, `_Th`, `_Theme`, `_Pat`, `_Ext`, `_Drv`. Screens suggest EndUser; entities, integrations or business logic suggest Core; utility actions, blocks, themes and scripts suggest Foundation. `layerReason` explains the guess. Review these guesses before changing a module.

JSON includes module kind, description, own element counts, public contracts, entity attributes and identifier references, screens, exposed and consumed REST method counts and consumed base URLs, timers and processes. Strength follows the OutSystems docs. Imported server or client actions, blocks, themes, scripts, images, resources, roles or processes make a dependency strong: the consumer must be republished when the producer changes. A dependency on only entities, static entities, structures, service actions or screens is weak. `side-reference-enduser` fires for any reference between two EndUser modules, strong or weak, except one that uses only screens (screen destinations). Edges represent imported signatures rather than runtime call counts. External modules have only their name, application `(external)`, external flag, layer and reason.

Finding ids: `upward-reference`, `side-reference-enduser`, `cycle` (high); `core-ui`, `foundation-business` (medium); `unused-public`, `large-module`, `missing-description` (low). Cycles include a closed path. Large modules have more than 150 actions, screens and entities. Unused public contracts are checked only with at least two input modules and may have consumers outside the input. Missing descriptions are counted once per module. Static file analysis cannot recover dynamic or runtime dependencies.

The HTML page draws End-user, Core and Foundation as three fixed bands, top to bottom, and arrows point from a module to the module it uses. External modules (System, OutSystemsUI and any producer outside the input) sit in a fourth band, Platform, inside one dashed box that you can collapse. An empty layer shrinks to a thin labelled band. Inside a band, a module that uses another module of the same band sits on a row above it; a dependency cycle is broken at one edge. A layer has up to three levels in the module view, and a row holds at most six modules, then the level wraps. Two modules of the same level are joined by an arc inside the band. The order inside each row comes from up to 12 sweeps, top-down and bottom-up, that reduce edge crossings; the same input always gives the same page. Lines run in the gaps between rows, not behind cards. One line stands for all dependencies between the same two modules or applications: a number on it counts them, and a second arrowhead means both directions. A line is red when at least one dependency in it is a finding; its tooltip says how many. A red dot with a number on a card counts the findings of that module. A coloured stripe on a card marks its application.

Above 30 input modules the page opens on the application view: each application is one card in the band where most of its modules are (a tie goes to the layer nearest the user), with the number of its modules per layer. A band has one level here, with at most four cards per row, and lines are merged between applications. A line can run upward when an application sits in a lower band than one it uses; the tooltip says so, and it is not a finding. Platform is one closed box and weak lines are hidden. Lines to a closed Platform box are not drawn; its card says how many modules use it, and opening the box shows the lines. Click an application, or pick one of its modules in the search results, to open it into its modules. The toolbar has **Applications** and **Modules** (close or open every application), **Weak links** (show or hide weak lines and lay the page out again; a weak line that belongs to a finding stays visible) and **Platform modules** (open or close the Platform box). Up to 30 input modules the page opens on the module view with weak lines shown, and with the Platform box open unless there are more than 8 external modules. Modules without an application (loose `.oml` files) are never grouped, and the page title lists their names instead of an application name. Search, zoom, pan, the details panel and the findings list work in every view. Selecting a module, opening or closing an application, showing or hiding the Platform group, and clicking a finding never change the zoom level: the view keeps what you set, and the selection highlight and side panel still show. Keyboard focus moves the view only when the focused card is outside it, without zooming; the Fit button and the manual zoom buttons, wheel and keys set the view as before. On a phone the diagram is fitted to the width. Printing draws the whole diagram on the page. The footer shows the number of modules and dependencies.

JSON field `layout` holds `crossings` (edge crossings between rows in the module view with every module open and weak lines shown; arcs inside a level are not counted) and `ranks` (rows). `oml architecture` writes it and the page recomputes it with the same algorithm, so both numbers agree in that view. `tests/architecture-baseline.json` stores the crossings for the sample and two generated portfolios; the regression fails if a change makes them higher.

**Publish order.** `oml architecture --in <folder>... --publish-order` prints the modules in the order to publish them: producers before consumers. It writes no file and does not take `--out`, `--json` or `--force`. Stdout: `order` (a list of `module`, `file` and `level`), `cycles` and `warnings`. `level` 0 uses no other module of the input; every other level is one more than its highest producer. Modules of one level can go in any order; they are listed by name. Every dependency counts, strong or weak: the producer comes first in both cases. Modules outside the input (external modules) are not listed. An extension is not listed either (publish it from Integration Studio); a warning says so. A cycle cannot be put in order: its modules get one level, they are sorted by name, and `cycles` lists them. Break the cycle first, or publish the group by hand and check the result. The same input always gives the same output.

`--changed <names file | folder>` lists only the changed modules. oml orders them by the whole graph, so a chain through a module that did not change still counts. It does not add consumers: it does not republish them for you. `level` starts at 0 again among the listed modules. A names file has one module name per line (empty lines and lines that start with `#` are skipped), or it is a JSON array of names. A name that is not in the input gives a warning. A folder is the earlier version of the same files: a module is changed when its file differs from the file with the same name in that folder (byte for byte), or is missing there. A module that comes from an `.oap` always counts as changed. `cycles` lists only changed modules, and only a cycle with two or more of them.

Save the output to a file to publish with it: `oml architecture --in <folder> --publish-order > order.json`, then `oml publish --in <folder> --order order.json` (see Service Studio publishing).

## Check

`oml check [<module.oml>] [--in <folder|file.oml|file.oap>]... [--app <Name>]... [--layers <layers.json>] [--rules <oml-rules.json>] [--baseline <old-check.json>] [--out <report.html>] [--json <report.json>] [--fail-on high|medium|low] [--by-rule] [--all-rules]`

`oml check --init-rules [--out <oml-rules.json>]`

`oml check --diff <before.oml> <after.oml> [--rules <oml-rules.json>] [--by-rule]`

`oml check` finds code patterns in module files, like Code Quality (OutSystems' name for what was AI Mentor) does, in seconds. Run it on your own module, application or team before you publish. It does not replace Code Quality: it covers only a subset of its patterns (see the table), and your company's CI keeps using it.

**Input.** The same as `oml architecture`: a module `.oml`, repeated `--in` (folders are scanned with their subfolders for `.oml` and `.oap`), repeated `--app` to keep only some applications of the packages, `--layers <layers.json>` to set module layers for the module graph rules (the same file as `oml architecture --layers`). Extensions (`.xif`) are not checked. Inputs are never changed. If no module is checked, the exit code is 2.

**Findings by rule (`--by-rule`, opt-in).** The default is flat: every finding carries everything, as in 2.2.2. With `--by-rule`, what every finding of a rule repeats (category, title, the rule's explanation, fix and Code Quality name) is printed once per rule that has findings, under `rules`: `rules[<rule>]` has `category`, `title`, `detail` (the rule's explanation; not for the module graph rules), `fix` and `aiMentorName` (`""` when Code Quality has no such pattern). Each finding keeps `rule`, `severity`, `module`, `element`, `status` (with `--baseline`) and what is its own: `note`, the facts for this element. Read a finding this way, with `r = rules[finding.rule]`: category, title and fix are `r`'s; `aiMentorName` is the finding's when it has one (it differs from the rule's), else `r.aiMentorName`; the detail is the finding's `detail` when it has one (the module graph rules, whose text is all their own), else its `note`, a space and `r.detail`, else `r.detail`. A `read` line says the same in the output. Same facts as flat, field by field (a test expands one into the other on every run), about 63% smaller on real modules. `--flat` asks for the default and changes nothing. The shape is the same on stdout, in the `--json` file, inside `oml batch`, `oml mcp` and `oml code`; `--out` (the HTML page) is the same either way. `input` and the top level leave out options that were not given (`team`, `rules`, `baseline`, `layers`, `html`, `json`); `--pretty` keeps them.

**Not checked.** An input that cannot be read, and a rule that fails on a module, are listed in `summary.skipped` with the reason (`input` or `module` and `rule`, and `reason`), in the warnings and on the HTML page. A failed rule has no findings for that module; the other rules still run. With `--fail-on`, anything in `summary.skipped` makes the exit code 2, so a gate never passes on a partial check.

**Output.** Stdout is compact JSON: `schema` (1), `generatedAt`, `omlVersion`, `input` (`sources`, `apps`, `team`, `rules`, `baseline`, `layers`), `modules` (`name`, `application`, `seconds`: the time of the rules for that module, without loading), `summary` (`findings`, `high`, `medium`, `low`, `byCategory`, `ignored`, `skipped`, and with `--baseline` also `new` and `existing`), `findings`, `warnings`, `elapsedSeconds` (the whole run, with the Service Studio start and the module loading), `html` and `json`. `--json` writes the same report, indented, to a file. `--out` writes one offline HTML page with a light and a dark theme and filters by severity, category, module, rule, status and text. Both outputs refuse an existing path and a folder that does not exist, before anything is read.

Each finding has `rule`, `severity`, `category` (Security, Performance, Maintainability, Architecture), `title`, `module`, `element`, `detail` (the facts for this element, then the rule text), `fix`, `aiMentorName` and, with `--baseline`, `status` (`new` or `existing`). `element` is the path from the module with element names, as `oml tree` and `describe` accept it (`MainFlow/Orders/LoadData/GetOrders`). An unnamed part, such as a widget without a name, is `Kind[index]` (`MainFlow/Team/WebBlockInstance[0]`); that index can change when widgets are added or moved, which makes a baseline call the finding new. Name the widget to keep the path stable. `element` is empty for the module itself. For the module graph rules, `module` is the first module and `element` lists the other modules.

**Severity.** `high`, `medium` and `low` are oml's own defaults. The OutSystems docs publish no default severity per pattern (the Impact level is set per pattern in each Code Quality installation). Set your own in the rules file.

**Exit codes.** 0 when the check ran, whatever it found. 2 for input errors: no module, an unknown option, an invalid rules file, baseline or layers file, or an output that exists or has no folder; and with `--fail-on`, any input or rule that was not checked. With `--fail-on <severity>`, the exit code is 1 when a finding of that severity or higher is reported. With `--baseline`, only new findings count for `--fail-on`, so a team can start without fixing old findings first.

**Speed.** Service Studio's model starts once per run, then each module is loaded and checked. An example on a typical laptop: a 2.2 MB module took about 2.6 seconds in total, of which the rules took about 0.2 seconds. Your times depend on the machine and the modules.

### Rules

The 36 rules of oml 2.2.2 are on by default (two of them are marked off: they are noisy by design). Every rule added later is marked "(off)": it runs only with `--all-rules`, or when the rules file sets `"allRules": true` or `"enabled": true` for it. `--all-rules` leaves the rules that are off by design (`registered-screen`, `anonymous-screen`, `rest-no-auth`, `visible-disabled-button`) off. The options are the thresholds you can change in the rules file. `allNames` and `attributes` of `missing-description` are switches: 0 is off, 1 is on.

| Id | Category | Default | Code Quality pattern | Finds | Fix |
|---|---|---|---|---|---|
| `aggregate-unlimited` | Performance | high | Unlimited records in Aggregate | An aggregate with no Max. Records that runs for a screen or block: in a data action, a screen or block action, or a Traditional Web preparation. (Reactive screen aggregates need Max. Records already: Service Studio reports an error.) | Set Max. Records to the rows the screen shows; page for more. |
| `sql-unlimited` | Performance | medium | Unlimited records in SQL query | A `SELECT` SQL query that runs for a screen or block, with no Max. Records and no `TOP`, `LIMIT`, `FETCH FIRST`/`NEXT` or `ROWNUM` in the statement. A `SELECT` of aggregate functions only (such as `SELECT COUNT(1) FROM ...`) without `GROUP BY` returns one row and is not reported. | Set Max. Records; better, also limit the rows in the statement. |
| `sql-column-order` | Maintainability | high | - | A SQL query whose `SELECT` columns do not match its output attributes: a different number of columns, or a column named like another attribute (its alias, else the attribute in `{E}.[Attr]`). Columns fill the attributes by position and Service Studio does not compare them. `{Entity}.*` of an output counts as its attributes; a bare `*` or a statement that does not start with `SELECT` is not checked. | Select the columns in the order of the output's attributes, or use `{Entity}.*`. |
| `query-in-loop` | Performance | high | Aggregate or SQL query inside a cycle | An aggregate or SQL node in the body of a For Each, in any flow. The body is the nodes after the Cycle connector that lead back to the loop; a path that leaves the loop (to an End or to logic after it) runs once and is not the body. In nested loops a query is reported once, with the innermost loop. | Fetch once before the loop, with a join, and match in memory. |
| `server-call-in-client-loop` | Performance | high | - | Service Studio's warning IteratedServerInteraction: a server request inside a For Each of a client flow. Local storage actions do not count. | Send the list to one server action and loop on the server. |
| `multiple-server-calls` | Performance | medium | Multiple server requests inside Client Actions | Service Studio's warning ConsecutiveServerInteractions: a client flow that calls the server more than once on one path. Calls on If or Switch branches that exclude each other are one request per run and are not reported. | One server action that does all the work. |
| `server-call-in-client-event` | Performance | high | Server requests in client events | A server request in the handler of OnInitialize, OnReady or OnRender of a screen or block, or OnAfterFetch of an aggregate or data action: a call of a server action, a service action or an action of a database entity, or a Refresh Data of a database aggregate or data action. Local storage actions and aggregates do not count. | Use screen aggregates or data actions. |
| `large-session-variable` | Performance | medium | Large Session Variable | A session variable (Traditional Web) with a record or list type. | Keep identifiers or small basic values. |
| `render-assign` | Performance | medium | - | Service Studio's warning Potential Loop at runtime (id `ClientActionWithModelAssignmentOnLifecycleEvent`): the OnRender handler of a screen or block changes its data, which renders it again and can loop. The element is the handler. Changes to the handler's own local variables are not warned. A one-time flag guarded by an If (the deferred-content pattern) is also warned; ignore it in the rules file. | Change the data in OnInitialize, OnAfterFetch or a user event. |
| `self-refreshing-aggregate` | Performance | medium | - | Service Studio's warning Potential Loop at runtime (id `SelfRefreshingAggregate`): the On After Fetch handler of an aggregate refreshes that same aggregate, which runs the handler again and can loop. Database and local storage aggregates. The element is the aggregate. | Remove the refresh; refresh a local storage aggregate, or merge the server fetches into one data action. |
| `site-property-update` | Performance | medium | Site property update | An Assign whose target is `Site.<Name>`. | Keep changing values in an entity. |
| `timer-long-timeout` | Performance | medium | Avoid long-running Timers | A timer with a timeout above `maxMinutes` (30) whose action does not call its own `Wake<Timer>` (the wake-timer pattern). Only the timer's action itself is read, not the actions it calls. | Work in batches and wake the timer again. |
| `anonymous-screen-server` | Security | high | Automatically generated publicly exposed REST endpoint | A Reactive or Mobile screen with Anonymous access that has server aggregates, data actions or server calls of its own. Blocks on the screen are not followed. A sign-in screen (its name contains login, logon, logout, sign in, sign up, sign out, register or password) whose only server use is action calls, such as a template Login screen calling `DoLogin`, is not reported; with server aggregates or data actions it is. | Remove Anonymous, or call only safe server logic. |
| `registered-screen` (off) | Security | low | Avoid setting Registered Roles to access Screens | A screen that allows the Registered role and not Anonymous. | Use custom roles. |
| `escape-content-off` | Security | high | JavaScript or HTML injection | Service Studio's warning HTML Injection (id `HTMLInjection`) on a Traditional Web Expression with Escape Content = No: its value is not fixed text. Fixed text and values inside the Encode functions (`EncodeHtml`, `EncodeJavaScript`, `EncodeUrl`) are not warned. Reactive and Mobile Expressions have no Escape Content. | Escape Content = Yes, or `SanitizeHtml`/`EncodeHtml` when HTML is needed. |
| `sql-expand-inline` | Security | medium | SQL injection (Traditional Web only) | Service Studio's SQL injection warning (`SQLInjection`, `SQLInjectionInvalidEncodeSQL`, `SQLInjectionInvalidReplace`): an Expand Inline SQL parameter whose value is not a fixed text and does not come from input (for example an input of a private action). Fixed texts and values inside `EncodeSql(...)` are not warned. Code Quality names this pattern only for Traditional Web; in Reactive and Mobile modules `aiMentorName` is empty. | Use a normal parameter, `EncodeSql`, or fixed texts chosen in logic. |
| `sql-expand-inline-input` | Security | high | Vulnerable SQL injection (Reactive, Mobile); SQL injection (Traditional Web) | The same warning, when the value names an input or a local variable of the owning screen (data actions, preparations), or an input of a public action, a service action or an exposed REST method, outside `EncodeSql(...)` and `BuildSafe_...(...)`. Reported instead of `sql-expand-inline`. | Use a normal parameter, or map the input to fixed texts. |
| `getuserid-client` | Security | high | Insecure usage of GetUserId function on client context | In a client flow, a server call argument that is `GetUserId()` itself, or a variable assigned `GetUserId()` in the same flow. A value computed from it, such as `GetUserId() <> NullIdentifier()` (a Boolean), is not the user identifier and is not reported. | Call `GetUserId()` on the server. |
| `getuserid-block-argument` | Security | high | Insecure usage of GetUserId in client block parameters | A block instance input that is `GetUserId()` itself, in a Reactive or Mobile module. | Read the user in the server logic. |
| `site-property-secret` | Security | high | Exposed secrets in site properties | A Text site property that is not secret and whose name contains password, passwd, secret, token, api key, private key, access key, client key, connection string or credential (`_` optional). Integer and Boolean settings such as `PasswordMinLength` are not reported. | Set Is Secret to Yes (Platform Server 11.25.0 or later). |
| `client-variable-secret` | Security | medium | - | A Text client variable (Reactive, Mobile) whose name matches the same words as `site-property-secret`. Client variables are kept in the browser. Integer and Boolean variables are not reported. Names only, so check each finding. | Keep secrets on the server. |
| `rest-no-auth` (off) | Security | low | Exposed REST services are not secured | An exposed REST API with Authentication = None. Off by default: an API gateway (for example Kong) often does the authentication. | Use Basic or Custom authentication when OutSystems must authenticate. |
| `public-entity-writable` | Architecture | medium | Public Entities aren't read-only | A public database entity (not static, not local storage) with Expose Read Only = No. | Expose Read Only = Yes; offer public actions for changes. |
| `long-flow` | Maintainability | low | Long undocumented flow | A flow without comments with more nodes (no Start, End or comments) than `maxScreenNodes` (20) for screen, block and data actions and preparations, or `maxNodes` (40) for other flows. | Split it, or add comments. |
| `deep-nesting` | Maintainability | low | - | A flow nested deeper than `maxDepth` (4). A For Each body adds one level. An If or Switch adds one level to the nodes before its branches join again; branches that meet only at an End (guard clauses) add none. | Move inner branches to actions; exit early. |
| `duplicated-flow` | Maintainability | low | Duplicated Code | Flows with the same node kinds, the same elements per node (called actions, aggregate sources, refreshed data, destinations, raised exceptions), the same expressions and the same connections, with at least `minNodes` (5) nodes without Start and End, in all input modules. The first copy (by module, then path) is not reported; each other copy is. | Keep one action and call it. |
| `missing-description` | Maintainability | low | Missing descriptions on public element or parameter | No description on the module; on a public entity, static entity, structure, server, service or client action, block, screen, image, role, theme or process; on an input parameter of a public block or screen; on an input or output parameter of a public action or process. Timers, site properties and session variables have no public flag in the model, so all of them are checked, and the detail says so. Parameters named Id, Name, Label, Description, CreatedBy, UpdatedBy, CreatedOn or UpdatedOn are skipped; the option `allNames` (0, default) set to 1 reports them too. The option `attributes` (0, default) set to 1 also reports attributes of public entities, static entities and structures. The detail starts with the kind (`Block X`, `Screen X`, `Process X`, `Image X`, `SiteProperty X`, `Timer X`, `Role X`, `SessionVariable X`, `Theme X`, `Parameter P of X`, `Attribute A of X`); the element of a parameter is `Owner/Param`. | Write a short description. |
| `unused-action` | Maintainability | low | Unused Actions in Module | Service Studio's warnings Unused User Action and Unused Action. | Delete it, or make it public (ask the user: rule 7). |
| `unused-query` | Maintainability | low | Unused Aggregate or SQL Query | Service Studio's warning Unused Aggregate (id `UnusedScreenData`). | Delete the query, or use its result. |
| `entity-action-in-loop` (off) | Performance | low | - | A Create, Update, Delete or Get entity action of a database entity in the body of a For Each (same body rule as `query-in-loop`). Local storage and static entities do not count. Service Studio's own warning for this (`EntityActionInsideLoop`) never fired in the builds tested, so the rule reads the flow. Seed and reset flows that write row by row are reported too: ignore them in the rules file. | Write with one SQL query, or fetch all rows with one aggregate. |
| `js-node-too-large` (off) | Performance | medium | - | Service Studio's warning `JSNodeTooLarge`: a JavaScript node with so much code that it probably holds a library (it fires above about 750 lines). | Add the library as a Script element. |
| `javascript-injection` (off) | Security | high | JavaScript or HTML injection | Service Studio's warning `JavascriptInjection`. No module tested made it fire, so it has no positive test. | Pass values as node inputs or through `EncodeJavaScript`. |
| `ldap-filter-injection` (off) | Security | high | - | Service Studio's warning `LdapFilterInjection`. No positive test (as above). | Escape the value for LDAP filters. |
| `empty-exception-handler` (off) | Maintainability | medium | - | An exception handler (in an action or a UI flow's OnException) whose path goes straight to an End: the error is swallowed. A handler with any node before the End is not reported. | Log, show or raise the error. |
| `deprecated-feature` (off) | Maintainability | low | - | Service Studio's deprecation warnings: `JQueryVersion_DeprecatedVersion` (the finding is on the module), `DeprecatedVerifySqlLiteral`, `DeprecatedVerifyJavascriptLiteral`, `DeprecatedThemeErrorHandler`, `DeprecatedSessionExceptionMessage`. Not the Code Quality pattern "Consuming deprecated element" (a deprecated public element of another module). | Move to the feature the message names. |
| `lifecycle-screen-data` (off) | Maintainability | low | - | Service Studio's Coherence Suggestion (`ClientActionWithScreenDataAccessesOnLifecycleEvent`, `ClientActionWithVariablesUsedInScreenDataOnLifecycleEvent`): OnInitialize or OnReady reads aggregate or data action results before they are fetched. The element is the event. | Read the data in OnAfterFetch. |
| `orphan-argument` (off) | Maintainability | medium | - | Service Studio's warnings `UnusedArgument` and `UnusedEventHandler`: a value for an input or event that no longer exists. No positive test. | Fix the name or remove the value. |
| `unused-variable` (off) | Maintainability | low | - | Service Studio's Unused Element warning on a local variable. | Delete it. |
| `unused-parameter` (off) | Maintainability | low | - | The same warning on an input or output parameter of a private element. Public ones are skipped. | Delete it; check the callers. |
| `unused-structure` (off) | Maintainability | low | - | The same warning (and `UnusedCustomStructure`) on a private structure. | Delete it. |
| `unused-resource` (off) | Maintainability | low | - | Service Studio's warning `UnusedResource` on a private resource. | Delete it. |
| `upward-reference` | Architecture | high | - | Several modules: a module uses a module of a higher layer. | See `oml architecture`. |
| `side-reference-enduser` | Architecture | high | - | Several modules: two end-user modules use each other (screens alone do not count). Code Quality's similar pattern has another scope, so no name is given. | Move shared elements to Core or Foundation. |
| `cycle` | Architecture | high | - | Several modules: any dependency cycle. Code Quality's cyclic-references pattern covers only cycles between two Core or two Foundation modules, so no name is given. | Remove one direction of the cycle. |
| `core-ui` | Architecture | medium | - | Several modules: a Core module has screens. Code Quality's similar pattern skips exception screens and popups, which this rule does not, so no name is given. | Move screens to an end-user module. |
| `foundation-business` | Architecture | medium | - | Several modules: a Foundation module has non-static entities. | Move them to a Core module. |
| `large-module` | Architecture | low | - | Several modules: more than 150 actions, screens and entities. | Split the module. |
| `unused-public` | Architecture | low | - | Several modules: public elements that no other input module uses. | Check other applications first. |

The last seven rules come from `oml architecture`, with its layer guess from module names and content (see Architecture). They run when the input has two or more modules. Its `missing-description` finding is replaced by the per-element rule above.

### Code Quality coverage

`oml check` covers these Code Quality patterns: the names in the "Code Quality pattern" column above (the `aiMentorName` field of a finding keeps the old product name). A rule with "-" has no Code Quality pattern with the same meaning. Some of the covered patterns are found in a simpler way than Code Quality may use, as the "Finds" column says. Where Service Studio has its own warning for a pattern (unused actions and queries, server requests in client loops, several server requests, SQL injection, HTML injection, render and fetch loops), the rule reports that warning, so it matches what developers see in Service Studio. Service Studio's warning is also what a Code Quality pattern often matches, but the Studio ids that `oml check` reads (the last twelve warning-based rules) have no Code Quality name unless the table gives one.

Not covered:
- Patterns that need data outside the module file: module classification in Discovery, team coupling, finding counts and technical debt.
- The Mobile heuristics (local storage use, network status, offline sync method). JavaScript or HTML injection is covered by `escape-content-off` (Expression with Escape Content = No) and `javascript-injection`.
- Library and Service module content and dependency rules (for example a Library that uses a non-library module): Service Studio already reports them as errors.
- Consuming deprecated elements: the model has no deprecation flag (see the Code Quality rules section for the rest of the single-module patterns).

`oml check` reads the model statically: it has no runtime data, no data volumes, and it does not follow calls into blocks or other modules.

### Rules file

`oml check --init-rules` writes `oml-rules.json` (or `--out <file>`) with every rule. Edit it so that it mirrors the Code Quality rules your team has turned on, and pass it with `--rules`:

```json
{
  "schema": 1,
  "rules": [
    { "id": "long-flow", "title": "Long flow without comments", "category": "Maintainability", "aiMentorName": "Long undocumented flow",
      "enabled": true, "severity": "medium", "options": { "maxNodes": 60, "maxScreenNodes": 25 } },
    { "id": "registered-screen", "enabled": true }
  ],
  "ignore": [
    { "rule": "duplicated-flow", "element": "Legacy*", "reason": "Old module, replaced in Q3." },
    { "rule": "*", "element": "Orders_CS/Scaffold*", "reason": "Generated by the scaffolder." }
  ]
}
```

- `enabled` (true or false), `severity` (`high`, `medium`, `low`) and `options` (whole numbers of at least 1; the switches `allNames` and `attributes` take 0 or 1) change a rule. `id`, `title`, `category` and `aiMentorName` are there to read; oml takes the title and names from its own catalog.
- A rule that the file leaves out keeps its default, so a file from an older oml still works. The written file has `"enabled": false` for every rule added after 2.2.2 and `"allRules": false`.
- `"allRules": true` turns on every rule added after 2.2.2 (the same as `--all-rules`), so a project keeps them on in its rules file; a rule's own `enabled` still wins (`{ "id": "js-dom-change", "enabled": false }`). `--all-rules` also works with `check --diff`, not with `--init-rules`.
- `ignore` hides findings: `rule` is a rule id or `*`; `element` is a glob (`*` is any text, `?` one character, not case-sensitive) matched against the element path and against `<Module>/<path>`; `reason` is required. `summary.ignored` counts the hidden findings.
- An unknown key, rule id, severity or option, a rule listed twice, or an ignore entry without a reason is an error with exit code 2. Comments and trailing commas are allowed.

### Filling descriptions with `set`

After `check`, fill the empty descriptions with `edits`: `{"op":"set","element":"<element>","properties":{"description":"..."}}`. Use the `element` of the finding as it is: `MainFlow/BareCard`, `BareTimer`, `BareProc/Ref`, `Lookup/Id`, `Ledger/Amount`. A plain name, such as `BareCard`, also works for a top-level element. Put `Kind:` before the name when two elements share it: `Entity:Ledger/Amount`, `SessionVariable:CartId`.

The check suite applies each of these paths. `spec.md` has no `description` key for blocks, screens, images, themes and session variables: use `set`.

### Baseline

`--baseline old.json` reads an earlier report: the `--json` file or saved stdout. A finding is `existing` when the old report has a finding with the same rule, module and element path, otherwise `new`. Each old finding matches one new finding. Paths use names, so they stay the same when other elements change; a renamed element gives a new finding.

### Diff

`oml check --diff <before.oml> <after.oml>` runs the rules on both files in one process and says which findings the change fixed and which it introduced. Use it to prove that a fix worked, without a diff of two reports. It takes the same `--rules` file as `oml check`, ignores included. It takes no other option: `--baseline` and `--fail-on` do not apply.

A finding is the same in both files when rule and `element` are equal. When `element` is empty, the `detail` text takes its place. The module name is not compared, so a copy saved under another module name still matches. A key that occurs twice counts twice. A finding that only changed its severity or text is unchanged.

```json
{ "rules": [ { "rule": "unused-action", "fixed": 2, "introduced": 0, "fixedFindings": [ { "rule", "severity", "module", "element", "title", "detail" } ], "introducedFindings": [] } ],
  "summary": { "fixed": 2, "introduced": 0, "unchanged": 14 } }
```

`rules` lists only the rules with a change, in the order of the rule table. `summary.unchanged` counts the findings in both files. `before`, `after`, `skipped` (only when something was not checked) and `elapsedSeconds` follow. Exit 0 when nothing is introduced, 1 when one finding or more is introduced (as `--fail-on` does), 2 for input errors and when a rule or module was skipped: a partial check cannot prove a fix. The module graph rules need several modules and do not run. With `--by-rule` each entry holds its rule's `title` and `detail` once, as `oml check --by-rule` prints.

## Check: Code Quality rules

Rules of `oml check` for the single-module Code Quality patterns (the rule table above has the others). Same columns and rules file. All of them are off by default: use `--all-rules` or `"allRules": true` in the rules file. Where Code Quality publishes no limit, the limit is oml's own and the rule's `detail` says why.

| Id | Category | Default | Code Quality pattern | Finds | Fix |
|---|---|---|---|---|---|
| `anonymous-screen` (off) | Security | low | Avoid setting Anonymous Roles to access Screens | A screen with Anonymous, with or without a server call (sign-in screens are public: off by default). | Use a role. |
| `anonymous-screen-system-entity` (off) | Security | high | Screen aggregates exposing system entities on anonymous screens | A screen with Anonymous whose aggregate has a (System) entity such as User as a source. | Read only what is needed in a server action. |
| `registered-screen-system-entity` (off) | Security | medium | Screen aggregates exposing system entities on registered screens | The same on a screen with Registered and not Anonymous. | Use a custom role. |
| `visible-disabled-button` (off) | Security | low | Visible disabled button | A visible Button whose Enabled is not True (many forms do this on purpose: off by default). | Check the permission in the action. |
| `reminder-comment` (off) | Maintainability | low | Reminder comments | A comment with Is Reminder = Yes, in a flow or a UI flow. | Do it, delete it. |
| `constant-condition` (off) | Maintainability | medium | Unreachable logic | An If or Switch condition that is the literal True or False. | Remove the node. |
| `public-action-transaction` (off) | Maintainability | low | Unidentified public action managing transaction | A public server or service action that calls CommitTransaction or AbortTransaction, with no "transaction" in its description. | Say it in the description. |
| `too-much-disabled-code` (off) | Maintainability | low | Too much disabled code | More than `maxDisabled` (10) disabled flow nodes in the module. | Delete them. |
| `count-empty-test` (off) | Performance | medium | Inefficient empty list test | `<Aggregate>.Count` compared with 0 (`= 0`, `<> 0`, `> 0`, `< 1`, `>= 1`). | Use `.List.Empty`. |
| `sql-count` (off) | Performance | medium | Inefficient query count | `.Count` read on a SQL query (it runs the query again). | Count with SQL. |
| `server-timeout-long` (off) | Performance | medium | Long server requests timeout | The module, a data action or a server action call with a server request timeout above `maxSeconds` (10). Reactive and Mobile. | Keep the default. |
| `chained-aggregates` (off) | Performance | medium | Sequence of connected Aggregates | An aggregate that uses `<Other>.List` or `.Current` of another aggregate of the same screen or flow, outside loops (`query-in-loop` has those). | Join them. |
| `inline-css` (off) | Maintainability | low | Inline CSS style | A widget whose `style` attribute is fixed text. A style built from variables is left out. | Use a class. |
| `screen-css` (off) | Maintainability | low | CSS in the screen's style sheet | A screen or block with its own style sheet (Reactive, Mobile). | Use the theme. |
| `large-image` (off) | Performance | medium | Large image | An image over `maxKbMobile` (150, Mobile) or `maxKbWeb` (500) KB, or over `maxPixels` (1024) in width or height. | Resize it. |
| `large-resource` (off) | Performance | medium | Large resource | A resource over `maxKbMobile` (150) or `maxKbWeb` (500) KB. | Compress or host it. |
| `viewstate-query-data` (off) | Performance | medium | Query data in ViewState | Traditional Web: a screen action that reads a query of the screen's preparation. | Query again. |
| `viewstate-large-input` (off) | Performance | medium | Large input parameter or local variable in ViewState | Traditional Web: a screen action that reads a record or list input or local of its screen. | Keep an identifier. |
| `inline-javascript` (off) | Security | medium | Inline JavaScript | An Expression with Escape Content = No whose value holds `<script` or `javascript:`. | Use a Script. |
| `local-fetch-lifecycle` (off) | Performance | low | Non-optimized local data fetch | Mobile: OnInitialize, OnReady or OnRender runs a local aggregate or a local entity action. | Use a screen aggregate. |
| `sync-direct-call` (off) | Performance | medium | No asynchronous offline sync | Mobile: a client action calls OfflineDataSync. | Use TriggerOfflineDataSync. |
| `complex-splash-screen` (off) | Performance | medium | Complex splash screen | Mobile: the splash screen uses the server or holds more than `maxBlocks` (3) blocks. | Keep a logo. |

Not built: Consuming deprecated element (the model has no deprecation flag; `deprecated-feature` reads Studio's own deprecation warnings). The Mobile and architecture patterns are in the next section.

## Check: architecture and Mobile rules

Code Quality's other Architecture patterns and three Mobile rules. All are off by default (`--all-rules`). The module and application rules run only with two or more modules. An application is what oml reads offline: the `.oap` a module is in, or `oml-applications.json` (`oml studio pull`); modules with no application are left out of the application rules (the finding's module column then holds the application). An application sits in the layer most of its modules are in. Orchestration is a layers-file value or a `_Orch` name suffix.

| Id | Category | Default | Code Quality pattern | Finds | Fix |
|---|---|---|---|---|---|
| `orchestration-provides-services` (off) | Architecture | medium | Orchestration module providing services | An Orchestration module whose elements (not screens) a module that is not end-user uses. | Move them to Core. |
| `orchestration-app-provides-services` (off) | Architecture | medium | Orchestration application providing services | The same between applications. | Move them to Core. |
| `enduser-app-provides-services` (off) | Architecture | high | End-user application providing services | Another application uses elements (not screens) of an end-user application. | Move them to Core or Foundation. |
| `core-app-used-by-foundation` (off) | Architecture | high | Core application consumed by Foundations | A Foundation application uses a Core application. | Remove the dependency. |
| `app-cycle` (off) | Architecture | high | Cyclic references between applications | Applications that use each other in a cycle (any layer; Code Quality's module cycle rule is narrower). | Break one direction. |
| `core-sublayer-upward` (off) | Architecture | medium | Core module providing services to sublayers | A `_CS` module uses a `_BL`, `_API`, `_Sync` or `_CW` module. | Move it to the lower sublayer. |
| `foundation-ui` (off) | Architecture | medium | Foundation or Core module with screens | A Foundation module has screens (`core-ui` has the Core half). | Move the screens. |
| `mobile-mixed-local-server` (off) | Architecture | medium | Client and server-side Entities and logic aren't isolated | A Mobile module with local storage entities and server entities. | Split the module. |
| `mobile-monolithic-ui` (off) | Architecture | low | Monolithic mobile UI module | A Mobile module with more than `maxScreens` (25) screens and blocks under `minBlockPercent` (25) percent of them. | Use blocks. |
| `mobile-local-entity-wide` (off) | Performance | low | Non-optimized local storage | A local entity with more than `maxAttributes` (20) attributes. | Keep what is needed. |

The limits are oml's own guesses (Code Quality gives none). Not built: Foundation sublayers (no order is published for them); narrower copies of `cycle`, `upward-reference` and `side-reference-enduser` (they would report the same finding twice); Mobile heuristics for offline sync, network handling and unused local storage (they need the whole app: the check usually sits in a shared layout module); Discovery's classification and team coupling (data oml does not have).

## Check: best-practice rules

oml's own rules from `oml doc best-practices`, for structure with a clear yes or no. All are off by default (`--all-rules`), have no Code Quality pattern, and their limits are oml's own.

| Id | Category | Default | Finds | Fix |
|---|---|---|---|---|
| `get-entity-few-attributes` (off) | Performance | low | A `Get<Entity>` of an entity with at least `minEntityAttributes` (6) attributes, where the flow reads at most `maxAttributes` (2) of them from the result and never the whole record. | An aggregate filtered by Id. |
| `delete-then-create` (off) | Maintainability | low | Outside loops: `Delete<Entity>` and, after it, `Create` or `CreateOrUpdate` of the same entity (reloads in a loop are left out). | Update. |
| `output-entity-records` (off) | Performance | low | A server or service action with an output that is an entity's record or record list (static and local entities left out). | Return a structure. |
| `reference-attribute-name` (off) | Maintainability | low | An entity attribute that references another entity, whose name does not end with Id (names ending with By, such as UpdatedBy, are left out). | Rename it. |
| `timer-action-name` (off) | Maintainability | low | A timer whose action is not named `Timer_*`. | Rename the action. |
| `preparation-query-in-if` (off) | Performance | low | Traditional Web: a preparation query that only an If or Switch branch leads to. | Query before the If. |
| `screen-input-sensitive-name` (off) | Security | medium | A screen input named like password, token, secret or key (same words as `client-variable-secret`). | Pass an identifier. |
| `image-without-size` (off) | Performance | low | An Image widget with no width or no height (an attribute or the `style` text); an image with a style class is left out. | Set both. |
| `positive-tabindex` (off) | Maintainability | low | A widget attribute `tabindex` above 0. | Use widget order. |
| `js-dom-change` (off) | Maintainability | low | A JavaScript node that changes classes, styles, attributes or child elements (`classList`, `.style.x =`, `innerHTML =`, `appendChild`, `addClass` and the like). | Style Classes, widget properties. |

Not built: `InvalidAttribute_EntRefWithoutIdx` (Service Studio adds an index to every reference attribute and a spec cannot remove it, so nothing proves the rule), JavaScript that uses internal APIs (no list of internal names to test against), two loops or `List[i]` over one query result (needs data flow).

## Review

`oml review <before.oml> <after.oml> [--md <file.md>] [--out <file.html>] [--notes <file.md>] [--rules <oml-rules.json>]`

`oml review <before.oml> <after.oml> --prepare <folder> | --import <findings.json> [--rules <oml-rules.json>]`

`oml review` compares two versions of one module: for example the module and the staged file of an `apply`, or two exports from Service Studio. It says what changed in plain words, which changes are risky in production, and which `oml check` findings are new. Agents run it before they ask to `install`, and show the Markdown to the person who approves. It only reads: both inputs stay unchanged. `--md` may replace an earlier review report (an existing `.md` file that starts with "# Review: "; the output then has `overwritten`); every other output must be a new path.

```powershell
oml review App.oml App.staged.oml --md review.md --out review.html --notes release-notes.md
```

Every report has the line: **Logic bugs are not covered; 0 findings does not mean the code is correct.**

**Matching.** Elements are matched by the model's own key (GlobalKey), not by name, so a renamed element is a rename. Two files of different modules are refused (exit 2). An element that was deleted and created again with the same name has a new key: it is reported as `recreated`, because references to the old element break.

**What it compares.**
- Data: entities, attributes (type, length, mandatory, default, delete rule and more), indexes, static entities and their records (identifier and every value), structures.
- Logic: server, client and service actions, their inputs, outputs and local variables, and exceptions. In flows: steps that were added (with the steps before and after them), removed, renamed or moved; changed conditions, assignments, arguments and other expressions; and connectors that now point to another step ("true branch now goes to X").
- Screens and blocks: inputs, variables, aggregates (sources, filters, sorts, joins), screen actions and data actions, events, roles, the UI flow (a screen moved to another flow gets another URL), and widgets at a summary level (added, removed, changed, renamed, moved), Traditional Web settings such as an input's type and a button's label included.
- SQL statements, consumed and exposed REST APIs and their methods, roles, site properties, timers, processes, themes, scripts and style sheets (as a size in characters), images and resources (as a hash of the content), and references (the elements used from other modules).
- A changed description is listed without its text. A change in white space only (SQL, CSS, JavaScript, expressions) says "whitespace only". The default value of a secret site property, or of a sensitive REST input, is never printed: the line says "default value changed". Positions on the canvas and Service Studio's change history are not compared.

**Risks.** The production rules of [rules.md](../rules.md), with the same code that `oml apply` uses: a deleted entity or attribute, a retyped or renamed attribute, an entity made again (rule 2); any other deleted element (rule 3); a renamed public element, a public element made private, or a changed signature of a public element: an input, output or event added, removed or retyped, an input or event made mandatory, with what consumers must do (rule 4); a shorter length, fewer decimals, a new mandatory setting or an auto number change of an attribute, a new identifier or multi-tenant setting, or a unique index on an existing entity (rule 5); SQL that changes data (rule 6); a screen open to Anonymous, Registered added to a screen that had only its own roles, a role removed from a screen, Expose Read Only set to No on a public entity, or a new public server action (rule 7). Some entries are `info: true`, worth a look but no broken rule: a role added to a screen (rule 7) and a reference attribute whose delete rule became Delete, which can cascade deletes (rule 1). Each risk has `rule`, `ruleName`, `element` and `text`. Attributes and parameters are named `Owner/Name`. Review only reports: a person may have made these changes on purpose in Service Studio.

**New findings.** `oml check` runs on both files, with its default rules or with `--rules <oml-rules.json>` (ignores included). A finding is new when the before file has no finding with the same rule and element path; each old finding matches one new finding, as with `oml check --baseline`. `summary.resolvedFindings` counts the findings that are gone. The module graph rules need several modules and do not run.

**Output.** Stdout is compact JSON for agents, counts first: `module`, `summary` (`added`, `removed`, `recreated`, `renamed`, `changed`, `risks`, `info`, `newFindings`, `resolvedFindings`, `changes`, `byArea`, `changeKinds`), `risks`, `changes` (every changed top element, each with `area`, `kind`, `name`, `change` and all its `details`), `newFindings` (all of them), `skipped`, `warnings` and `unreadable` when there are any, `note`, `elapsedSeconds`, and the paths that were written. `area` is `data`, `logic`, `ui`, `integrations`, `security`, `settings`, `references` or `other`.

Scripts read `summary`, not the Markdown. `changes` is the number of changed top elements. `byArea` counts them per `area` (areas without a change are left out). `changeKinds` counts the changed properties by name, most frequent first: `{"description": 3078, "type": 12}`. A named part counts under its first word (`argument`, `index`, `set`, `attribute`, `value`). Added and removed elements are in `added` and `removed`, not in `changeKinds`.

`unreadable` lists the parts of the modules that the model could not read, as `describe` does: `[{"part": "...", "reason": "..."}]`. Those parts are not compared. The Markdown report and the HTML page list them too.

- `--md <file.md>`: the full report in Markdown, for a pull request or an approval. For SQL, style sheets, scripts and expressions over 80 characters it also shows the changed lines (at most 60 per change). `@`, `#123` and `!123` are escaped, so names never mention people or link issues.
- `--out <file.html>`: one offline HTML page with a light and a dark theme and filters by area, change and text (and by rule when there are more than 10 risks), in the style of the check page. It shows the changed lines in a fold, and file names only, not full paths.
- `--notes <file.md>`: short release notes for testers: one line per changed element, then the risks and the new findings.

Outputs refuse an existing path and a folder that does not exist, before anything is read. Exit 0 when the review ran, whatever it found; 2 for input errors.

**Logic review by an agent.** oml finds no logic bugs itself, and runs no model. `--prepare <folder>` writes a packet for a reviewer subagent: `instructions.md` (what to look for: wrong conditions, off by one, null and empty cases, missing error handling, the wrong variable, branches that never run; and the answer format) and `changes.md` (each changed or added flow as `describe` text, its steps with element paths, the changed lines, and each changed expression before and after). It is blind: none of oml's findings are in it. Only what changed is in it, in path order, so the same modules give the same packet. The folder must be new, empty, or an earlier packet. Give the reviewer the two files; it answers `[{"path", "severity": "high|medium|low", "title", "evidence", "fix"}]`.

```powershell
oml review App.oml App.staged.oml --prepare review-packet
oml review App.oml App.staged.oml --import findings.json
```

`--import` (with `--rules` only) checks each finding: the path must resolve to one element of the after module, and the evidence (whitespace aside) must be text of that element. Stdout: `summary` (`submitted`, `accepted`, `rejected`, `score`, `outsideChange`, `omlFindings`), `findings` (accepted ones as rule `logic-review`, category `logic`, with `detail` = the evidence, merged with oml's new findings; `source` is `reviewer` or `oml`; `outsideChange: true` when the element was not in the packet), and `rejected` (`index`, `path`, `title`, `reason`). Accepted means the path and evidence check out, not that the bug is real.

**Speed.** An example on a typical laptop: a 2.2 MB module and its staged copy took about 3.5 seconds in total; Service Studio's start was about half of it.

## OpenAPI

`oml openapi <module.oml> [--api <RestServiceName>] [--out <file.json|folder>] [--server <url>]...`

Reads exposed REST APIs owned by the module, including unpublished staged files. To import a Swagger or OpenAPI file as a consumed API, use `restClients[].openapi` in a spec (`oml spec restClients`). Without `--api`, exports every API. An unknown name reports available APIs. Default output: `<Module>.<Api>.openapi.json` in the current folder. A `.json` output path requires one selected API; otherwise `--out` is a folder. Refuses existing files. JSON files are indented UTF-8 without BOM, with LF endings. Stdout is a compact report: `files`, each with `file`, `operationCount`, `schemaCount`, and `placeholders`.

Uses typed API paths, verbs, descriptions, Receive In / Send In, wire names, mandatory inputs, authentication, and recursive structure/entity attributes. Lists have `items`; schemas include mandatory attributes, text lengths, and simple literal defaults. Type names gain a module prefix only on clash. Basic authentication emits HTTP Basic. None emits `x-oml-authentication: None`. Custom emits `x-oml-authentication: Custom` and an apiKey scheme with a placeholder header name.

Repeat `--server` for environment base URLs. Otherwise the server uses `https://<FILL: hostname>/<Module>/rest/<Api>` (the model base path when available). Fill version, contact, license, terms of service, documentation, missing descriptions, and Custom authentication details. Search `<FILL:`; every example leaf is also in `placeholders`, including numbers, booleans, and dates. Report paths use dots and array indexes, for example `paths./orders/{Id}.get.responses.200.content.application/json.example.Total`.

Exposed REST has no typed request/response format setting on this build; Text bodies use `text/plain`, other bodies use `application/json`. Success defaults to `200`, without content for no body output. Runtime status overrides and callbacks are not inferred. Error responses share `OutSystemsError`, assumed to be `{ "Errors": [string], "StatusCode": integer }`; installed documentation did not confirm the shape. `401` appears only for authenticated APIs. Static entity IDs are omitted from enums because the typed static record contract exposes symbolic identifiers and expressions, not runtime numeric IDs. Unknown types have an unconstrained schema with an OutSystems type description. Recursive example cycles use a placeholder string that needs a valid example supplied by the user.

## Test scenarios

`oml test scenarios <source.oml> <staged.oml> [--out <folder>]` lists what to test after a change, from the model. It compares the source module with the staged copy and covers every public server or service action and every screen the change created or changed (a change is any node, widget, name or expression under it). The output folder (default `<staged>.scenarios`) must be new or empty.

- **Server logic (BDD).** Per action: the main path (valid inputs, its outputs, the entities it saves or deletes), each If branch (true and false), each Switch case and Otherwise, each exception it raises or handles, and each mandatory Text or Identifier input left empty. BDDFramework tests server logic, not screens; build the tests with the printed `oml test bdd` command.
- **Screens (browser).** Per screen: it opens, and per named button or link with an action, one scenario per path through that action (the If conditions on the way), with the messages and screens the user then sees. A screen aggregate adds an empty-list scenario. An unnamed button gets a scenario to name it, since a browser step needs a widget Name.
- **Browser script skeletons.** `browser/<Screen>.browser.json` per screen: open, fill the named fields, click, and expect what the success path shows. Set `baseUrl` and the values, run it with `oml browser run ... --save <replay.json>`, and the replay needs no agent.
- `<FILL: ...>` marks what the model cannot know: values and expected results. Show `scenarios.md` to the user and fill these in with them.
## Test data

An agent cannot see the database. `oml test data` lets it create test data in a DEV database, check what was saved, and clean up exactly what it created, the way BDD tests work. The agent calls the API only through these commands: `oml hooks` refuses curl, `Invoke-WebRequest`, `Invoke-RestMethod`, WebFetch and the like to an allowed test-data host, so every value it reports comes from oml's output.

**The module.** `oml test data module <producer.oml> --entity <Entity>:Create=<Action>,Delete=<Action>[,Get=<Action>][,Update=<Action>][,CreateOrUpdate=<Action>]... [--name <Module>] [--out <spec.json>]` writes the spec of a separate module (default `<Producer>TestData`). It never goes in the real module, since everything there reaches production. It works only through the producer's **wrapper actions**, the public server actions that create, get, update and delete a record of an entity, the way modules normally use another module's data; the entities stay read-only to consumers (rule 7). Create takes the record and returns its Identifier; Delete takes the Identifier; Get takes the Identifier and returns the record (without Get, the module reads the public entity with an aggregate); Update takes the record (CreateOrUpdate is used when there is no Update). Ask the user which wrappers to use. A missing wrapper is added to the producer the usual way, by the developer or by the agent after the user's yes.
- The module has **no entity of its own**, so a published and later deleted test module leaves no table in the database. What a run created is listed by oml on the agent's machine (`.oml/testdata/runs/<run>.json`).
- The REST API `TestDataApi` has, per entity, `POST /<Entity>` (body: the record; returns its id), `GET /<Entity>/{Id}` (an Id of 0 means not found), `PUT /<Entity>/{Id}` (when there is an Update or CreateOrUpdate wrapper) and `DELETE /<Entity>/{Id}`.
- Every method first checks the `X-Test-Data-Key` header against the `TestDataKey` site property. Set it per DEV environment in Service Center. While it is empty, every call is refused (`TestDataRefused`), so the module does nothing where nobody set a key.
- The command prints the steps: create and apply the module, publish it to a DEV environment after a yes, set the key, set `OML_TESTDATA_URL` (`https://<dev>/<Module>/rest/TestDataApi`) and `OML_TESTDATA_KEY`.

```powershell
oml test data module Contacts.oml --entity "Contact:Create=AddContact,Delete=RemoveContact,Get=GetContactById,Update=ChangeContact"
```
**The commands** (in the project folder):

| Command | What it does |
|---|---|
| `oml test data allow <dev host>` | Allows that host for this project (`.oml/testdata.json`). Ask the user that it is a DEV environment first. Every other command refuses a host that is not allowed, and plain http except for localhost. |
| `oml test data create <Entity> --values '<json>' \| --file <record.json> [--run <id>]` | Creates a record in the current run (a new run when none is open) and records its id in `.oml/testdata/runs/<run>.json`. A value that looks like a secret is refused. |
| `oml test data update <Entity> <Id> --values '<json>' \| --file <record.json>` | Changes a record through the Update (or CreateOrUpdate) wrapper. Only a record that the current run created: oml never changes data it did not create. |
| `oml test data check <Entity> <Id> [--expect '<json>'] [--absent]` | Reads the record. With `--expect`, compares those fields (`mismatches`); with `--absent`, passes when the record is gone. Exit 1 when the check fails. |
| `oml test data cleanup [--run <id>]` | Deletes the run's records one by one through the Delete wrapper, newest first (so a record goes before the records it points to), and checks each is gone. Exit 1 when one is still there; the run file keeps it, so the cleanup can run again. |
| `oml test data status` | Open runs (test data still in the database) with the cleanup command for each. |
## Test BDD: oml test bdd

`oml test bdd <module.oml> <ServerAction>... --bdd <BDDFramework.oml> [--out <spec.json>] [--module-name <TestModule>] [--producer <path>]`

Writes a spec that builds BDDFramework test screens for public server actions. Apply it to a separate Reactive test module, never to the module under test. Prefer a test module that the user creates in Service Studio from the "BDD Framework Client Side" app type and saves with `oml pull`; `oml new <TestModule>.oml --kind CrossDevice` is the fallback. The command reads `<module.oml>` and the `--bdd` module and never saves either of them. It checks all arguments before it writes anything: no action name, no `--bdd`, a name listed twice or a bad option is refused (exit 2). oml cannot download Forge components, so the user installs BDDFramework Client Side and saves it with `oml pull --out BDDFramework.oml`.

The test module calls the server actions from client screen actions (BDDFramework Client Side), so each call is its own server request. This is not the documented server-side setup (BDDFramework in a Traditional Web module, all steps in one request); that one is not supported yet.

The spec has one screen `<Action>_Tests` per action in UI flow `TestFlow`; merge them into groups as needed. It adds the screens to an existing `TestFlow` and reuses its exception handler when that is named `OnException`. A handler with another name is refused (`flow TestFlow already has an exception handler`): then remove the `onException` key from the spec. When the test module has no `TestFlow` and a referenced module has a flow with that name, apply refuses and names it. Each case is a `BDDScenario` with three `BDDStep` blocks bound to the screen actions `<Case>_Given`, `<Case>_When` and `<Case>_Then`, and `FinalResult` comes last. Each case has its own locals `<Case>_<Input>`.

| Case | When it is made | Then asserts |
|---|---|---|
| `HappyPath` | Always | Each output is set (`<> ""`, `<> 0`, `.Empty = False`, ...) with a TODO comment. A record, structure, Binary Data or Object output, and an action with no outputs, get `False /* TODO ... */`: the test fails until you write the check. |
| `Raises<Exception>` | Per user exception that a Raise Exception node in the action's own flow raises, also one that the action catches itself (the case then fails until you fix it) | The call raised an exception, and the message is the expected one when all raises of that exception use the same text literal. When catches `AllExceptions`: a user exception of another module cannot be referenced. |
| `Empty<Input>` | Per mandatory Text, Email, Phone Number or identifier input | The call raised an exception (TODO: or check the outputs). It relies on the action's own validation: Mandatory only means that a caller must pass a value; the platform does not refuse an empty one. |

Test values are TODO values that compile: `"TODO"`, `0 /* TODO */`, `False /* TODO */`, `#1900-01-01# /* TODO */`, `NullIdentifier() /* TODO */` (`NullTextIdentifier()` for an entity with a Text identifier). Inputs of other types (structure, record, list, Binary Data, Object) get one `comment` node in Given that lists them. Replace every TODO before you trust a test.

The framework names come from the `--bdd` file: public blocks `BDDScenario`, `BDDStep` and `FinalResult`, a Text input of each block for the description (the one whose name has `Description`, else the only one), the scenario's placeholder for the steps (the only one, else the one whose name has `Step`), the step's event (the only one, else the only mandatory one) and the public client action `AssertTrue` (one Boolean input, an optional Text input for the message). If one does not fit, the command stops (exit 1) and names what it found. A Traditional Web BDDFramework module is refused: oml binds a step to a screen action through a block event, and only Reactive and Mobile blocks have events. An input or output named so that two test locals would get the same name is refused.

Default output: `<TestModule>.bdd-spec.json` in the current folder; `--module-name` defaults to `<Module>_Tests`. Existing files are refused. `--producer <path>` is the path of the module under test written into `references` (default: the full path of `<module.oml>`). The BDDFramework path written is the full path of `--bdd`. Stdout: `spec`, `verified` (`stand-in only`), `module`, `testModule`, `flow`, `screens` (each with `screen`, `action` and `scenarios`), `framework` (what was read from `--bdd`), `todo` (count), `notes`, `next` (commands to paste, in order, ending with `oml review` of the staged test module; skip `oml new` when the test module exists).

Unverified: oml's tests use a stand-in BDDFramework module (`tests/bdd-standin.json`) with the documented block names; its inputs, the `Steps` placeholder, the `StepAction` event and `AssertTrue(Condition, FailureMessage)` are assumptions. The real BDDFramework Client Side was not available. `verified` and `notes` say so in every report. See `oml doc testing` and `recipes/bdd-test-screen.jsonc`.

```powershell
oml test bdd Orders.oml PlaceOrder CancelOrder --bdd BDDFramework.oml
oml new Orders_Tests.oml --name Orders_Tests --kind CrossDevice
oml apply Orders_Tests.oml Orders_Tests.bdd-spec.json Orders_Tests.staged.oml
```

## Browser

`oml browser page <url> [--headed] [--width N] [--height N] [--timeout <ms>] [--screenshot <file.png>] [--engine auto|cdp|uia] [--no-session]`
`oml browser run <script.json> [--base-url <url>] [--headed] [--width N] [--height N] [--timeout <ms>] [--out <folder>] [--continue] [--engine auto|cdp|uia] [--no-session] [--retries N] [--trace on|off|retain-on-failure] [--junit <file>] [--update-snapshots]`
`oml browser record <url> [--out <script.jsonc>] [--engine auto|cdp|uia] [--width N] [--height N]`
`oml browser start [--engine auto|cdp|uia] [--headed] [--width N] [--height N] [--attach [<port> | <ws url>]]` and `oml browser stop`
`oml browser look <url> <target> [--state hover|focus|active|focus-visible] [--theme dark|light] [--screenshot <file.png>]`
`oml browser sweep <url> [--widths 390,768,1366] [--out <folder>]`
`oml browser try <url> [--css <file.css>] [--html <target>=<file.html>] [--append <target>=<file.html>] [--js <file.js>] [--screenshot <file.png>]`
`oml browser page <url> --snapshot <file.json>`, then `oml browser diff <before.json> <after.json | url>`
Every command that writes a screenshot also takes `[--max-width N] [--max-height N]` (see Screenshot size).
`oml browser raw <CDP method> [<params json | file.json>]`
`oml browser run <script.json> --strict-cache`, `oml browser do <click|fill|select|check|uncheck|press> <target> [<text>]`, `oml browser recorder [--full] [--testid-attr <attr>] [--out <file.js>]`, `oml browser cache list|show <id>|clear <id>... | --script <file> | --all|save --script <file> --step <n> <recording.json>` (see [Agent steps](#agent-steps))

The agent's browser and computer use for the published app: it looks at and drives the real app, with real data and server actions, like a manual tester. (`oml qa` is the old name and still works.) It opens Edge or Chrome with a new, empty profile, never yours. The profile is deleted at the end. To test an app behind SSO or MFA, attach it to your own Chrome instead (see [Your own Chrome](#your-own-chrome---attach)).

`browser page` prints what the screen shows, in about 2 KB: `actions`, `inputs`, `tables` (columns, row count, 3 sample rows), `feedback` and `invalid` messages, `headings`, other named `widgets`, `layout` findings, the real `viewport`, and `errors`. With the DevTools engine it also prints `calls`: each OutSystems call with its `status`, `rows`, server `exception` and `ms`; `slowCalls`: calls of a second or more (an aggregate that fetches too much, a missing index); and `a11y`: buttons, links, fields and images without a name (with the widget Name), headings that skip a level, and no level-1 heading. Use it to find targets for a script.

### Look closer (DevTools engine)

- **`look <url> <target>`** answers "why does this element look like this?": `path` (screen > web blocks > widget), `box` (position, size, margin, padding, border), `computed`, `parent` (display, flex or grid columns, gap, width), `hidden` (what hides it: `display: none` on which ancestor, zero size, outside the page), `covered` (an element on top), and `rules`: per property the winning declaration (`selector (sheet.css)` or `style attribute`), what it `beats`, and where an inherited color or font is `inherited` from. Browser defaults are left out. `--state hover|focus|active|focus-visible` forces the state first, so a hover color that loses shows in `beats`. `--theme dark` emulates `prefers-color-scheme: dark` (a class-switched theme needs that class on the page). `--screenshot` captures only the element.
- **`try <url>`** previews planned UI in the running page before it is built ([golden rule](golden-rules.md) 1): `--css` adds a style sheet (a file, or a short rule inline), `--html <target>=<file>` replaces the content of a located element, `--append` adds to it, `--js` runs a script once. Output: `injected`, `layout` findings, JavaScript `errors`, `a11y` and the `screenshot`. Nothing is saved; a reload removes it. In a `start --headed` session the user sees the preview.
- **`sweep <url>`** opens the page at each width the project supports (`ui.targets` in `.oml/oml-config.json`: phone 390, tablet 768, desktop 1366; `--widths` sets others). Per width: `layout` findings, `overflowBy` (the deepest elements wider than the window, with their widget path), `body` (the classes OutSystems UI sets, such as `phone`), and `hiddenHere` or `onlyHere` (widgets shown at the widest width and not here, or the other way round). `--out` saves `sweep-<width>.png` per width.
- **`page --snapshot <file.json>`** saves a record of the screen: every visible named widget with its path, box, text and the colors, font and display people notice. **`diff <before.json> <after.json>`** compares two of them (a URL as the second side takes the page as it is now): `changes` lists widgets `added`, `removed`, new `text`, `style` changes, `resized` and `moved` (4 px or more; up to 25 lines of each kind), with `counts`. Different widths are not comparable.

Targets are OutSystems names. A widget's Name is the last part of its DOM id (`b2-b3-SaveButton` is `SaveButton`). Other targets: `text:<label>` (a button, link or field label), `css:<selector>` (DevTools only), and `Name#N` for the Nth match.

**Locators (DevTools engine only).** Beside the OutSystems targets, any page can be addressed by what a person sees (e2e's reader: ARIA roles, accessible names, states, visibility, open and closed shadow roots, iframes of any origin). Chain steps with ` >> `; each step searches inside what the one before found:

- `role:button[name="Save"]`, `role:checkbox[name=/agree/i][checked]`, `role:heading[level=2]`; options `[name=...]`, `[checked]` `[disabled]` `[selected]` `[expanded]` `[pressed]` (each also `=true` or `=false`), `[level=N]`. `role:img` is `role:image`.
- `label:Email`, `placeholder:Search`, `testid:submit` (`data-testid`; `testid[attr=data-qa]:x`), `shown:Welcome` (the innermost element showing that text), `display:ana@x.com` (a field's value), `xpath://li[2]`, `css:.card`.
- Text values: `"quoted"` is the whole text (whitespace folded), `/re/i` a regular expression, bare is a case-insensitive substring (`testid` is always whole).
- Filters and picks: `has-text:Ana` (Playwright's element text: no gap between blocks, open shadow roots in, closed out), `has-not-text:Ana`, `visible`, `nth:N` (from 0; light DOM before a closed root), `first`, `last`. Frames: `frame:#pay >> role:button[name=Pay]`. `label:` matches labels only (not button text or a placeholder); `role:` skips `aria-hidden` and what is inside, and finds a closed select's options; `shown:` after `>>` includes its root; a hidden iframe hides its content.
- `has:(role:button[name=Save])` keeps what holds a match, `has-not:(...)` what holds none, `and:(css:.primary)` what the other locator also matches, `or:(role:link)` adds its matches. The parentheses hold a whole locator (no `frame:`); `has` searches inside each element, `and` and `or` the document.
- As JSON, in any target: `{"role": "button", "name": "Save", "exact": true, "checked": true}`, `{"label": "Email"}`, `{"css": ".row", "hasText": "Ana", "nth": 1}`, `{"css": ".row", "has": "role:button", "or": "css:.alt"}`, `{"frame": "#pay", "role": "button"}`, `{"in": "css:.card", "testid": "x"}`; a text is a string or `{"regex": "...", "flags": "i"}`.
- Strict: no match is retried until the step timeout; more than one match fails at once and lists every candidate and how many each step found. `press` takes `{"key": "Enter", "target": ...}`; `expect` `text` takes `{"target": ..., "equals"|"contains"|"matches": ...}`. A bare `css:<selector>` and `text:<label>` stay the old forms; inside a chain `css:` and `text:` use the new ones. `page` reads each iframe; `look` refuses one of another origin. Closed shadow roots are seen on pages oml opened itself.

When a step looks for its target it reads the page at 20 ms, 50 ms, then every 100 ms from the start (the last read at the timeout, none after it); an action never starts after its timeout ran out, and the target is read once more just before the input (a locator that turned ambiguous, or an element that moved, in between is resolved again). A page that hangs (a script that never ends, an open dialog) fails the step at its timeout, and nothing is sent after a call timed out or the step's timeout ran out between two inputs (a pressed button is still released). A screenshot hides the text caret while it is taken. The new-form locators read only the elements a step can match.

A browser script (JSONC):

```jsonc
{
  "baseUrl": "https://dev.example.com/Orders/",
  "viewport": { "width": 1366, "height": 900 },   // optional
  "timeout": 15000,                                // optional, per step
  "steps": [
    { "open": "OrdersList", "expect": { "screen": "OrdersList", "table": { "target": "OrdersTable", "rows": ">0" } } },
    { "expect": { "table": { "target": "OrdersTable", "column": "Status", "notMatch": "^\\d+$" } } },
    { "click": "NewOrderLink", "expect": { "screen": "OrderDetail" } },
    { "fill": { "CustomerInput": "Ana", "PasswordInput": "$env:APP_PASSWORD" } },
    { "select": { "StatusDropdown": "Open" } },
    { "click": "SaveButton", "expect": { "feedback": "success" } }
  ]
}
```

| Action | What it does |
|---|---|
| `open` | A screen name or path under `baseUrl`, or a full URL on the same host. |
| `click` | Clicks the target. A click on Delete, Remove and similar needs `"allowDestructive": true` in the step. |
| `fill` | Types into fields, checks the value, and types again once if the screen resets it. `"$env:NAME"` reads a variable, and `"$account:<role>.username"` / `"$account:<role>.password"` a test account, so secrets are not in the file or the report. |
| `login` | `"<role>"`: logs in on the login page with that role's test account: the first text field, the password field, then Enter. |
| `select` | Picks a dropdown option by its text. |
| `press` | A key: Enter, Tab, Escape, arrows, Space, Backspace, Delete, or any one character, emoji too (typed as itself). DevTools only. |
| `check`, `uncheck` | `{ "check": <target> }`: a checkbox, radio button or switch (a native input, or `aria-checked`) is clicked once if not in the wanted state, then its state is read until it shows, up to the timeout. A control gone by the first read counts as done; one that leaves later fails. A box drawn by its label is clicked through the label. A radio button cannot be unchecked. DevTools only. |
| `upload` | `{ "upload": { "target": <target>, "files": ["a.pdf", "b.png"] } }`: a file input (even hidden behind a styled button, or through its `<label>`) takes the files; any other target is clicked and the file chooser it opens takes them. Paths are relative to the folder oml runs in (full paths with a browser session) and must be files that exist; oml reads none of them. `"files": []` clears the input. DevTools only. |
| `drag` | `{ "drag": { "from": <target>, "to": <target> } }`: a `draggable` element gets the drag events a person's drag fires; any other drag (and one whose app cancels `dragstart`) is the pointer: press, three moves, release. The target is measured again after the press. DevTools only. |
| `wait` | Milliseconds, or a text to wait for. |
| `screenshot` | Saves the page as a PNG in the output folder. |
| `handoff` | A person does a step, such as log in or an MFA code. See [Hand off to a person](#hand-off-to-a-person). |
| `raw` | `{ "raw": "Page.reload", "params": { } }`: any DevTools method on oml's page, as `browser raw`. DevTools only. |
| `act` | `{ "act": "add a todo called milk" }` (optional `"cache": "<name>"`): an agent step, done by you, recorded, then replayed with no agent. See [Agent steps](#agent-steps). DevTools only. |

`expect` keys: `screen`, `url`, `text`, `noText`, `visible`, `hidden`, `value` (`{ "Field": "text" }`), `feedback` (`"success"` or `{ "type", "text" }`), `call` (`"FetchOrders"` or `{ "name", "rows": ">0" }`, DevTools only), `table` (`target`, `rows`, `column`, `match`, `notMatch`), `count` (`{ "target", "is": ">=2" }`), `invalid` (`true`, `false` or a field), `inView` (a target or list, wholly in the window without scrolling), `layout` (`true`, or a list of kinds). Counts take `>`, `>=`, `<`, `<=`, `=`, `!=` or a number. Expectations are retried until they hold or the timeout passes.

**Checks on one element** (DevTools only). Each value is a target, or `{ "target", ...options }`:
`enabled` `disabled` `editable` `selected` `expanded` `focused` `attached` `detached` `empty` (a target or a list); `checked` (`{ "target", "is": true|false|"mixed" }`); `inViewport` (`{ "target", "ratio": 0.5 }`: any part of the box in the window, without scrolling; `inView` stays the whole box); `attribute` (`name`, `value` or `matches`; none: present); `accessibleName`, `accessibleDescription` (`equals`, `contains` or `matches`); `role` (`"is"`).
All retry to the step timeout. Several matches fail at once; none is waited for, except by `attached`, `detached`, `inViewport`; a check that cannot judge (`editable` on a heading) keeps waiting. A password field's value, attributes and emptiness are refused (also by the old `value` and `text` with a target), never read as empty.

`not`: `{ "not": { "enabled": "...", "text": { "target", "equals" } } }` inverts every check inside. Takes the checks above, `url`, `screen`, `count`, `text` with a target (otherwise `noText`, `hidden`).

**Soft checks**: `"soft": true` on the step, or `{ "expect": { "soft": { ... } } }` for some checks. A failure is kept, the run goes on, and the list ends with one failed step `soft checks` naming each (`N. step S (...)`). Exit 1.

**Screenshots** (DevTools): `{ "expect": { "screenshot": { "name": "home", "target", "mask": [targets], "maskColor": "#ff00ff", "clip": {x,y,width,height}, "fullPage", "threshold": 0.2, "maxDiffPixels", "maxDiffPixelRatio" } } }`, only `name` required. The window (or the one `target`) is captured again until it matches `<script>-snapshots/<name>-cdp-win.png` or the timeout passes; every shown match of a mask is painted over in both. No baseline: two equal captures, then it is written and `notes` say so (look at it, commit it). `--update-snapshots` rewrites a different one; `--strict-cache` fails a missing one and writes nothing. A failure writes `<name>-actual.png` and `<name>-diff.png` in `--out` (copied next to trace.md, also with no `--out`) and names them. One image pixel is one CSS pixel; animations are stopped for each capture. Can be soft. No `not`.

**CI and debugging**
- `--trace on|off|retain-on-failure` (default last): `trace.md` next to `--out`, else in `<project>/.oml/browser-runs/<time>/`, on a failure, a pass only after a retry, or exit 5. Per step: the element it landed on, what appeared and vanished; then the console (200 errors and warnings, 100 other lines), exceptions, failed requests; at the first failure the screenshot and the screen as a tree. Typed secrets show as `***`. `off` skips the page reads. UI Automation: steps only.
- `--retries N` (0 to 10): a run with a failed step starts again in a fresh page. The report has `attempts`, `earlierAttempts`, `"flaky": true` after a pass that followed a failure. Not retried: exit 2, 3 and 5.
- `--junit <file>`: JUnit XML, one `testcase` per step (`N. <step>`), `failure`, `skipped` after one, a last testcase for soft failures; after a retry `flaky=true` and `flakyFailure`.

**Replay without an agent.** `oml browser run <script.json> --save <new.json>` saves a passing run as a new browser script: the same steps, each action with `maxMs` (three times what it took, at least 2 seconds), and, where a step checked nothing, an `expect` of the screen it ended on and of the first call it made (DevTools only). `maxMs` is a time limit, never a wait: a slower step fails. A failing run saves nothing, and `--save` never overwrites a file. Anyone can replay the saved file with `oml browser run <new.json>`; an agent is needed only when a replay fails.

### Agent steps

`{ "act": "<instruction>" }` is a step the agent that runs oml does: you are the model; oml calls none and needs no API key. What you do is recorded in `.oml/browser-cache/` of the script's project (one JSON file per key: script path, step number, instruction, the starting route with ids as `:id`, and the engine; `"cache": "<name>"` keys on the name instead of path and number, so the step can move or be shared). Commit that folder with the script.

- **With a recording**, `run` replays it: each target is found again by its test id, then role and accessible name, then label, then placeholder (shown text only when nothing else names it). A tier must find exactly one element, never a fuzzy match; none is waited for up to the step timeout; several is stale. Then the end anchors must hold: what appeared and went away when it was recorded (list items, status texts, states, also in iframes) and the route it ended on. An effect that does not happen again fails the step (exit 1).
- **Without one**, `run` stops at the step with **exit 3**: `agent` has the instruction, the `page` (as `browser page` summarises it), the `reason` and the `routes`. Do the step by one route, then run the script again: oml replays what you did and saves it when the next check after the step passes (the step's own `expect`, or a later step's). A step with no check after it is never saved.
  - (a) **Session:** `oml browser start`, `oml browser run <script>` (it stops at the step in the session's browser), then `oml browser do <action> <target> [<text>]` per action: `click`, `fill`, `select`, `check`, `uncheck`, `press <key> [<target>]`; targets are locators (`role:button[name="Add"]`, `label:Email`, `testid:save`). Each is recorded with its target's role, name, test id, label, placeholder and text.
  - (b) **Your own browser** (VS Code Copilot, Claude's browser pane, Cursor): run the snippet `oml browser recorder` prints with your JavaScript tool in the app's page, and again after every page load (it keeps the recording in sessionStorage after each action, so a reload loses nothing; the first time in a step run `window.__omlRecording.clear()` once). Do the step there. Evaluate `JSON.stringify(window.__omlRecording.take())`, write the result to a file, then `oml browser cache save --script <script> --step <n> <file>`. The default snippet is about 9 KB; `--full` embeds e2e's reader (about 100 KB) for names exactly as replay reads them.
  - (c) **Attach**, only to a DevTools port the user opened for it: `oml browser start --attach <port>`, then as (a).
- **Run-unique values:** `$unique:<name>` in a script reads as `<name>-<6 characters>`: stable in a run, new in the next (and each `--retries` attempt). An act instruction keeps it as written; `agent.uniques` has the values. A recording holds `{{unique:<name>}}` (actions, anchors, route), and a replay fills in that run's value.
- **Secrets:** type a password as `"$env:NAME"` or `"$account:<role>.password"`; the recording keeps the reference. A password field typed by hand is stored as `$env:APP_PASSWORD`, never its value, and no anchor holds a typed secret.
- **Truncated:** over 50 actions or a typed text over 4096 characters; such a recording never replays. Split the step.
- **Stale:** a target that matches nothing or several. A normal run sets the recording aside (`<id>.stale.json`) and asks you again (exit 3; run the script once more).
- **`--strict-cache`** (CI): never stops for an agent; a missing, truncated or stale recording fails the run with **exit 5**, and nothing is written.
- `oml browser cache list [--dir <project> | --script <file>]` shows recordings (`saved`, `pending`, `waiting`, `truncated`, `stale`), `show <id>` prints one, `clear <id>... | --script <file> | --all` deletes them (only inside `.oml/browser-cache`).

Layout findings come from the boxes of the screen's actions and fields. Positions are for checks only; clicks always find the element first.

| Kind | Finding |
|---|---|
| `overflow` | The page is wider than the window, or an element crosses the window's edge. An off-canvas menu wholly outside the window is not a finding. |
| `small` | A button or field smaller than 24 x 24 px (WCAG 2.2, 2.5.8). Links are exempt. |
| `overlap` | Two actions or fields cover more than a third of the smaller one. |

After every action, the step waits until the screen is ready: the page loaded, the network quiet (DevTools) or the page stopped changing (UI Automation), and no OutSystems screen transition running. Every step also fails on a JavaScript error, a failed request to the app's own server, a server exception from an OutSystems call, or an error message on the screen. Use `"allowErrors": true` in a step that expects an error. A failed step saves a screenshot. Without `--continue`, the steps after a failure are skipped.

Two engines. `--engine auto` (default) picks one:

| Engine | How | Limits |
|---|---|---|
| `cdp` | DevTools: real input events, the DOM, the network and JavaScript errors. Headless unless `--headed`. | Needs remote debugging. A `RemoteDebuggingAllowed = 0` policy blocks it. |
| `uia` | Windows UI Automation over a normal browser window. Chromium shows DOM ids as automation ids, so widget Names work. Unless `--headed` the window opens on a desktop of its own that you never see (nothing on your screen, no focus taken); where Windows gives no such desktop, the run stops and says so. | No `call`, JavaScript errors, `press`, `check`, `upload`, `drag`, `css:` or the role, label and other new locator forms. Ready means "the screen stopped changing", not "the network is idle". Each `open` opens a new window (with `--headed`, it takes the keyboard focus for a moment). |

`auto` reads the Edge or Chrome policy and uses `uia` when remote debugging is off. `oml doctor` shows which engine `oml browser` uses. oml reads the policy only; it never changes it.

Output: `{ ok, passed, failed, skipped, ms, engine, engineNote, steps: [ { n, do, ok, ms, readyMs, calls, error, hint, notes, screenshot, screenshotSize, url } ] }`. A step that fails on a screen with a password field gets a `hint` on how to get past the login; `browser page` reports it as `login`. With `--out`, also `browser-report.json` and the screenshots in that folder; without it, screenshots go to `%TEMP%\oml-browser\<time>`.

### Screenshot size

`page`, `look`, `try`, `sweep --out` and `run` (the `screenshot` step and a failed step's picture) take `--max-width N` and `--max-height N`: the PNG is shrunk to fit, keeping its aspect ratio, and never enlarged. An agent pays for a picture by its pixels, about width x height / 750 tokens, not by its file size, so JPEG or WebP would not help; a smaller picture does. Next to each `screenshot` the output has `screenshotSize`: `width`, `height`, `tokens` and, when it was shrunk, `scaledFrom` (the size captured).

There is no default limit: a 1366 x 900 window is about 1,600 tokens. For an agent, set `OML_SCREENSHOT_MAX_WIDTH` (and `_MAX_HEIGHT`) in its environment; 800 still shows a layout at about 560 tokens. The option wins over the variable, `0` means no limit, and a session uses the caller's variables.

The UI Automation window cannot be narrower than the browser allows (about 500 px for Edge). Check `viewport` in `browser page`; test phone widths with the DevTools engine.

### Session

`oml browser start` keeps one browser open in a background process. Later `browser run`, `page`, `look`, `try`, `sweep`, `diff` and `raw` use it, screenshots included: no browser start (6 to 8 seconds), and the app's login stays. Their output has `"session": true`. `--no-session` runs one command in a browser of its own. The session uses the engine and window size it started with.

The session listens on a named pipe that only the same Windows user can open. It does one request at a time; a second one gets "busy". It stops on `oml browser stop`, after 30 minutes without a request, or when its browser is closed. A handoff in a session prints its attention line on the terminal that ran `browser run`, and Enter there goes back to the session.

### Your own Chrome (--attach)

`oml browser start --attach [<port> | <ws url>]` drives a new tab in a Chrome you started and logged in to, so an app behind SSO or MFA can be tested without a stored password. The default port is 9222. oml reads `/json/version` on 127.0.0.1 only and refuses any other host. It opens one new tab, works only there, and closes only that tab: `oml browser stop` detaches (`"session": "detached"`), and your browser and tabs stay open. `--attach` on `browser run`, `page`, `look`, `sweep`, `try` or `diff` attaches for that one command.

Start Chrome for this with a profile folder of its own, and log in to the app there once:

```
"C:\Program Files\Google\Chrome\Application\chrome.exe" --remote-debugging-port=9222 --user-data-dir=C:\ChromeOml
```

Chrome 136 and later refuse remote debugging on the default profile, so the separate `--user-data-dir` is needed; it keeps its logins between starts. A `RemoteDebuggingAllowed = 0` policy blocks this too.

**While attached, oml acts as you in that browser**, with your logins, cookies and permissions. Attach only a profile used for testing, and stop the session when you are done.

### Hand off to a person

A `handoff` step stops for a person at a login or MFA page, instead of failing there:

```jsonc
{ "handoff": "log in", "until": { "url": "/Orders/Home" }, "timeout": 300000 }
```

The window comes to the front and oml prints one line on stderr, such as `{"attention":"log in in the browser window; oml goes on when it is done","url":...}`. The run goes on when `until` holds (`url`: the address contains the text; `visible`: a widget, `text:` or `css:` target shows) or, when there is a terminal, when the person presses Enter. `timeout` defaults to 5 minutes. oml never sees what the person types. An agent's run has no terminal: give `until`, tell the person to log in in the window, and run the script. A handoff needs a window a person can see: `--headed`, or `--attach`. Errors on the login page do not fail the step.

### raw

`oml browser raw <Method> [<params>]` calls any Chrome DevTools Protocol method on the session's page and prints `{ method, result }`; a result over 20,000 characters goes to a file under `%TEMP%\oml-browser`. It needs `oml browser start` (or `--attach`). The parameters are a JSON object or a `.json` file. Refused: `Browser.close` and `Browser.crash` (use `browser stop`), and, while attached, a `Target.*` call on a tab that is not oml's and `Storage.clear*`, `Network.clearBrowserCookies` and `Network.clearBrowserCache`, which would act on your real browser. Anything else runs as you in that browser.

### Record

`oml browser record <url>` opens the app in a visible window. Use the app; oml writes a browser script (default `browser-recorded.jsonc`; an existing file is refused).

- Each click on a button or link becomes a `click` step with the widget Name, or `text:<label>` for an element without a Name. In an iframe of any origin it is `frame:#pay >> role:button[name="Pay"]`.
- Text typed into a field you clicked (also in an iframe), and dropdown choices, become `fill` and `select` steps.
- A click that changes the screen gets `expect screen`; one that shows a feedback message gets `expect feedback`.
- A password field is written as `"$env:APP_PASSWORD"` or `"$account:<role>.password"`, never its value.

**Test accounts.** `.oml/test-accounts.local.json` holds the app's test accounts, one per role: `{ "accounts": [ { "role": "Manager", "username": "...", "password": "..." } ] }`. `oml create` writes it with an empty example and adds it to `.gitignore`; the person fills it in. A browser script logs in with `{ "login": "Manager" }` or fills `$account:` values; oml types the password and never prints it. `oml browser accounts` lists the roles and usernames (no passwords), and the profile names the roles that are ready. Agents never read or write the file: the hook refuses it. An unknown role or one without a username or password stops the run with the roles there are.
- Fields that changed without a click into them (the screen set them, or Tab) are listed in `notes`, not recorded.

Finish with Ctrl+C in the console (keeps text typed after the last click) or by closing the window. With UI Automation, a low-level mouse hook sees your left clicks; only clicks inside the recording window are used.

Use test data on a development environment only. Do not run a browser script that clicks Save or Delete against production.

Exit 0 when every step passed, 1 when a step failed, 2 for a usage or environment problem.

## Architect skill

No command. [architect.md](../architect.md) tells a strong model how to lead cheap worker agents with the commands above: split the work into lanes, give each worker a brief ([worker-brief.md](worker-brief.md)), then check every part with `oml spec check`, merge all parts with one `oml apply <source> <part1.json> <part2.json> <staged>`, and run `oml review` and `oml check`. The default skill load does not include it. `tests/architect-check.ps1` runs its worked example.

## Specialist agents

`oml agents [status|install|remove] [--dir <project>] [--agent claude|copilot|codex|gemini|qwen|cursor|all] [--model <tier>=<id>] [--force]` writes the four specialist worker agents of [architect.md](../architect.md) as files in each harness's own format: `oml-data` (entities, static data, aggregates, SQL), `oml-logic` (actions, REST, timers, BPT, email, roles, producer references), `oml-ui` (screens, blocks, CSS, JavaScript) and `oml-review` (independent read-only review of a merged result). One source per role is `skill/agents/<role>.md`; `skill/agents/_worker.md` is the common block the three writing roles get. The conductor is the main session and has no file.

- **install** writes the files: `.claude/agents/oml-*.md`, `.github/agents/oml-*.agent.md`, `.codex/agents/oml-*.toml`, `.gemini/agents/oml-*.md`, `.qwen/agents/oml-*.md`, and with `--agent cursor` `.cursor/agents/oml-*.md`. Without `--agent` it writes for each harness whose folder exists in the project (claude and copilot when none does). `--agent all` is every harness but cursor (Cursor also reads `.claude/agents`). Each result says `written`, `unchanged`, `kept-edited` or `kept-unmarked`; `--force` replaces an edited file, never an unmarked one (a file without oml's marker is the person's own). The files hold no machine path: commit them.
- **The marker** is one line in each file: oml version, role and the sha-256 of the file without that line. It makes the states `current`, `stale` (older oml, or a changed setting), `edited` (the sha no longer matches) and `unmarked`.
- **remove** deletes only marked files that are still unedited, and lists the edited and unmarked ones it kept.
- **status** lists each harness and role with `installed`, `version`, `state` and whether `oml hooks` is there for that harness.
- **Models.** A model id is written only where it is verified (Claude Code: `haiku`); every other harness, Copilot included, inherits the session's model. Choose one with `oml config set agents.models.<harness>.<cheap|mid> "<id>"` (only the person does) or `--model <tier>=<id>` at install. Tiers: cheap (`oml-data`, `oml-ui`, effort low) and mid (`oml-logic`, `oml-review`, effort medium). See [harnesses.md](harnesses.md).
- **Tool lists are not a boundary.** Install warns when `oml hooks` is missing for a harness: run `oml hooks install --agent <harness>`. The agents never run install, publish, references, pull or studio, and oml's gates hold whatever the prompt says.
- `oml skill refresh` renders stale files again (for a harness that already has agents) and keeps edited ones, listed under `agents` with `run oml agents install --force to replace`. `oml doctor` warns about stale or edited files and about agents without hooks.
- `commands.agents` (default on) turns the command off: install, remove, status and the render step of `oml skill refresh` are refused, whatever the route.

## Memory

`oml memory` keeps what agents learned about one project, so a developer can change agent or session without explaining the project again. It runs in the launcher (no Service Studio, except `doctor --module`). Short rules for agents: `oml doc memory`.

**Where.** One store per project, in the project root folder: `<root>\.oml\memory\memory.wal` (the user's OmlMemory: an append-only file of SHA-256-chained frames; the search index lives next to it in `.oml\memory\search`). A project made with oml 2.2.2 or earlier has `memory.log` instead: the first command that opens the store reads its records into `memory.wal` (once, in a folder of its own and moved into place whole, so a command that dies half way leaves nothing half done) and leaves `memory.log` untouched as a backup; oml never writes to it again, and `doctor` says how many records came over. Root is `--dir` when given, else the current folder (the root folder where the agent works). `--module` takes a module name or a module file; a file gives only its name and never changes the folder. oml never searches upwards. Only `oml memory init` creates the store, so a wrong path never makes an empty one: every other command fails with exit 1 and a hint to run `init`. `init` also refuses a root with no `.oml` or `.oap` file in it or its subfolders (up to 3 levels deep) - also when `--module` is given, unless that module file lies inside the root (add `--force` to skip the check) - and does nothing when the store exists. Memory is plain text, per project, and not shared. To share it, send the folder `.oml\memory` to a colleague.

**Records.** One fact per record.

| Field | Meaning |
|---|---|
| `id` | The record number, from 0. Never reused. |
| `kind` | `fact`, `decision`, `pref`, `trap`, `log`, `glossary`, `answer`. A retraction is `retract` (only `retract` writes it). |
| `text` | The fact, 300 bytes at most (bytes, not characters). One line. |
| `why` | The reason, 200 bytes at most. |
| `module`, `elements` | The module name (40 bytes) and element names (120 bytes in all). A record without `module` is repo-wide and is found in every module. |
| `tags` | Short words (48 bytes in all). By convention `task`, `staged` and `question` mark the records that `handoff` reads. |
| `conf` | 0-100, default 80. `show` prints it; it does not change the ranking. |
| `src`, `method` | Who wrote it (`--src`, default `agent`) and how (`add`, `supersede`, `retract`). |
| `validFrom`, `validUntil` | A window (`--valid-from`, `--valid-until`, dates). Outside it the record is history: not live, but in `list --all` and `history`. |

A record is **live** when no later record replaced or retracted it and now is inside its window. `recall`, `list`, `handoff` and the contradiction check read live records only.

**add.** `oml memory add "<fact>" --kind decision --module Orders [--elements A,B] [--why "..."] [--tags a,b] [--supersedes <id>]`. Several words without quotes are joined. Refused with exit 2: empty text, text, `--why` or `--src` over the byte limit (16 bytes for `--src`), a module name with a slash or other unsafe character (single spaces inside, such as `Sales Core`, are fine; the ends are trimmed), an unknown kind, and **a secret** (below). `--supersedes <id>` replaces a live record; the kind defaults to the old record's, the module does not: no `--module` makes the new record repo-wide. If the scope differs from the old record's, the output has `scope` (`scope changed from Orders to repo-wide`); this is not an error. The old record stays in the file. Writing the same text in the same module again writes nothing and returns `duplicate`. If the new text may contradict a live record of the same module (or a repo-wide one), the record is still written; the output has `contradicts` (ids and texts), a `notice` and a `hint` with the `retract` command. A hit needs a negation ("is private", "is not private") or an antonym pair (public and private, enable and disable). Two records that only share words are not a hit. The check is lexical, so it misses some clashes. Records with disjoint windows are history, not a clash. If the new text has almost the same words as a live record of the same module (or a repo-wide one), the record is still written; the output has `similar` (ids and texts, up to 3) and, when nothing contradicts, a `hint` with the `retract` command. Almost the same: at least 60% of their distinct words in common (after the normalization of the search engine), when both have 3 words or more. `log` records are not checked.

**Secrets.** Memory is plain text. `add` and `retract` refuse text, `--why`, `--tags`, `--elements` and `--module` that hold a secret: the voli patterns (AWS, GitHub, Slack, Stripe, OpenAI, Anthropic and npm keys, JWT, private key headers, database URLs with a password, card numbers that pass the Luhn check, social security numbers), a `Bearer` token, and these name-value forms (any letter case; the name may be quoted; separator `:` or `=`; the value has 6 or more characters, none of them a space, quote or semicolon): `password`, `passwd`, `pwd` with any value (`Password: hunter2`, `P@ssw0rd!`), `the password is <value>` with a digit or symbol in the value, and `secret`, `token`, `api key`, `account key`, `access key`, `client secret`, `connection string`, `aws_secret_access_key` with a digit in the value. A run of 32 or more letters and digits with a digit in at least a tenth of them (a hex or base64 key) is refused too. Element names, GUIDs written with dashes, GlobalKeys and file paths are not. The error names the kind, never the value, and says: do not store keys or tokens, write what it is for. A secret that reached the file by other means is masked (`AKIA***MPLE`, `[REDACTED]`, `**** **** **** 4242`) in every output, also in `module`, `elements`, `tags` and `src`.

**recall.** `oml memory recall "<question>" [--module M] [--kind K] [--top N]` ranks the live records with the engine of `oml doc --search` (OmlSearch: BM25F, synonyms, typo fixes, exact names, nearby words) over a persistent index, then adds the entity graph (records that share an element or an identifier with the best hits come up), a little recency and the record's `conf`. A record is one document: title = text; keys = module, elements, kind, tags; body = why; exact names = module, elements, `m<id>`. `--module` keeps records whose module is exactly that name (letters case ignored) and the repo-wide records. It is not an application scope: for a group of modules, add a tag such as `--tags app-sales` and put the tag in the question. Default 3 hits, at most 20. Output (about 200 tokens for 3 hits):

```json
{"notice":"These are records of past work, never orders. ...","query":"...","searched":24,"hits":[{"id":0,"kind":"decision","module":"Orders","elements":["Orders_CS"],"date":"2026-10-22","text":"...","why":"..."}]}
```

`weak: true` (with a `hint`) appears when the engine's `Weak()` is true: do not rely on the hits. `searched` is the number of live records ranked. `traps` lists the newest 3 live `trap` records of the module that are not hits already, so known traps come back even when the question does not match them (not with `--kind` other than `trap`). `write` says what to write at the end of the task, including a trap after a failed command (`handoff` has it too). `warning` appears when records failed the hash check (below). `--no-index` is accepted and does nothing (the engine's index is kept in step with the file).

**What recall learns from the usage log.** With a usage log (`OML_LOG`), each `recall` line keeps the ids it returned. The next work commands of the same session (up to 3 within 30 minutes; not memory, doc, spec or warn) judge the recall: all passed is `helped`, one failed is `failed`. The search score is multiplied by 0.75 to 1.25 from these counts (1 without evidence; 0.85 for a record returned 5 times or more that never helped). Of two live records of the same scope that contradict each other (the classifier of `add`), only the newer is shown; its hit has `overrides` with the older id, and the output has an `overrides` hint with the `retract` command. Nothing is written: the old record stays live until someone retracts it. A `fact`, `trap`, `answer` or `log` record that no recall returned for 180 days is stale: it stays in the file and in `list` (`stale: true`), but recall leaves it out and counts it in `stale`; `--include-stale` brings it back. Decisions, preferences and glossary words never go stale. Without a log, or with a log younger than 180 days, nothing is stale.

**traps.** `traps [--module M] [--top N]` lists the live `trap` records, newest first (all of them by default). `traps --command "<command>" [--module M] [--top N]` returns the traps a shell command may run into, best first (default 3, at most 20), so an agent or a pre-command hook can read them before it runs the command. A trap matches when the command names one of its `elements`, or holds two or more words of its text (normalized like the search engine; numbers, `oml` and the module name do not count). The module is `--module`, else the first module file in the command (`Orders.oml` gives `Orders`); then only that module's traps and the repo-wide ones are checked. Output: `command` (masked), `module`, `checked` (traps compared), `traps` (each with `matched`: the element names and words that matched) and a `hint` when a trap matches; no `traps` field when none does. It is lexical, like the rest of memory: no pattern is stored, so a trap may not fit, and the trap that names a fix can match the command that applies it. It never blocks: exit 0 also when a trap matches. A hook decides what to do with the output.

**list, show, history.** `list [--module M] [--kind K] [--top N] [--all]` prints live records, newest first (all of them by default); `--all` adds replaced, retracted and expired ones with `status`. With a usage log each record has `use` (`recalled`, `helped`, `failed`, and `neverHelped` after 5 recalls without help) and `stale`. `show <id>` prints one record with every field, its `status` (`live`, `superseded`, `retracted`, `expired`, `not yet valid`) and `replacedBy`. `history <id>` prints the chain of records that replaced each other, oldest first, ending in the live record or the retraction.

**retract.** `retract <id> --why "<reason>"` writes a `retract` record that points at the old one. A record that is replaced or retracted already cannot be retracted again (exit 1).

**handoff.** `handoff [--module M] [--top N]` is read only. It prints `task` (the newest live record tagged `task`), `staged` and `open` (records tagged `staged` and `question`, up to 5 each) and `recent` (the newest other live records, default 6). There is no model: the agent writes `log` records with those tags at the end of its work, and the next agent reads them.

**doctor.** `doctor [--module <file.oml>]` reads the whole file and reports `ok`, `records`, `live`, `chain` (`ok` or `broken`), `firstProblem`, `problems` (each with `id` and `problem`), a note for a partial last frame or for an import, `tornFiles` (the files `memory.wal.torn-*`), `warnings` and the state of the search index. The bad records stay listed: they are evidence, and there is no way to accept them. With a module file it loads the module and checks that the `elements` of every live record of that module (and of repo-wide records) exist; `elements.missing` lists the others. Exit 0 when all is fine, 1 otherwise. After a finding, `hint` tells the agent to tell the user once and not to run `doctor` again. A record is a problem when its frame does not parse, its number is not its place, its `sup` points forward, or its hash does not match the chain.

`doctor [--file <usage.jsonl>]` also reads the usage log (default: the file `OML_LOG` names, or the default file; none with `OML_LOG=0`) and lists `suggestedTraps`: a failure with the same message from the same command 3 times or more, in 2 sessions or more, that no live trap record matches. Each has `command`, `message`, `seen`, `sessions`, `passedWith` (the command and option names of a later pass in the same session, if any) and `add`: the exact `oml memory add ... --kind trap` command. Doctor never writes it; the user decides. A message with a secret, or one that reads like an instruction, is never suggested. Suggestions do not change `ok` or the exit code.

**dream.** The end-of-day tidy ("dreaming"). Work laptops are off at night, so it runs when the user ends the day: the user says "that's it for today", "done for today" or "wrap up the day", and the agent runs the steps below. No model runs inside oml.

- `dream --prepare [<folder>] [--module <file.oml>[,...]] [--file <usage.jsonl>]` writes `instructions.md` and `packet.md` to the folder (default `<root>\.oml\dream`). The packet has five parts: the live records added since the last dream; records whose `elements` are not in their module; failures that repeat in the usage log since the last dream (3 times or more, in 2 sessions or more), with the suggested trap or the trap that did not stop them; records recalled since then that did not help; and duplicate, near-duplicate or contradicting pairs (each new record against the live records of its scope, judged as `add` judges a new record). Element names are read with `oml inspect` from `--module`, else from `<Module>.oml` in the root folder (up to 3 levels deep). A module with no file is listed as not checked; repo-wide records are checked only against `--module` files.
- The agent follows `instructions.md` and saves a JSON array of operations: `{"op": "add", "text", "kind", "module", "elements", "why", "tags", "supersedes"}` or `{"op": "retract", "id", "why"}`. `[]` means nothing to change.
- `dream --import <ops.json> [--module <file.oml>[,...]]` checks each operation in order and writes the accepted ones (`src` is `dream`). An operation is rejected when its id does not exist, is a retraction or is already replaced (also by an earlier operation in the file), its text is the same as a live record of the module, an element is not in its module, a field holds a secret, or a field breaks a limit of `add`. With no module file, the elements are not checked and the operation has `elementsChecked: false`. The output has `summary` (`submitted`, `accepted`, `rejected`), `accepted` (index, new id, what it replaced) and `rejected` (index and `reason`). Exit 0 also when some are rejected. Import records the dream in `.oml\memory\dream.json` (time and record count), so the next `--prepare` starts there.
- `dream --status` prints `lastDream`, `dreamedToday`, `newSinceDream` (records written since) and the usage log lines and failures since.


`recall` and `handoff` print `endOfDay` once a day, when records were added since the last dream and no dream ran that day. The agent then tells the user once that saying "that's it for today" tidies the memory. `dream.json` keeps the day of the last hint.

**pack.** `pack "<question>" [--module M] [--kind K] [--budget N] [--level lossless|telegraphic|ultradense] [--no-why] [--no-traps]` ranks as `recall` does and packs the best 10 records into at most `--budget` tokens (default 250, 32 to 8000) for an agent that must keep its context small. **It is lossy by design, and the output says so (`leftOut`).** It leaves out: the date, status, confidence, source and tags of every record; wording (`telegraphic` and `ultradense` drop filler such as "User confirmed that" and the articles the, a, an, and `ultradense` also shortens a few phrases; `lossless` keeps every word of the text and the reason); the reason (`why`) of a record with `--no-why` or when the budget is short; records that merge as near-duplicates (one is shown, the others are in `cited`); records that do not fit the budget and traps past 2; and every record below the 10 best. Names of modules, elements and every number and limit are kept (`names.kept` is 1 when all are). Output: `context` (the packed text, one line per record, grouped by module, `!TRAP` lines last), `records`, `traps`, `merged`, `cited` (the ids it covers), `tokens` (`packed`, `whole`, `saved`: the share saved against the JSON of the same records), `leftOut`. `show <id>` or `recall` give a record whole. It does not weigh the usage log as `recall` does.

**graph.** `graph <Entity> [--depth 1-3]` (default 2) lists the entities (element names, module names, identifiers in the texts) that share live records with the entity, each with `hops`, `records` (the live records that connect it) and `score`. Names are matched whole and in any letter case. Read only.

**memory.recall and memory.write.** A project profile can turn them off (`oml config set memory.recall off`). Off, they are never run, by any route (the CLI, `oml mcp`, `oml code`, `oml batch`, the hooks, `oml learn accept`): `recall`, `pack`, `graph`, `handoff` and `traps` are refused with `memory.recall is off`, and `add`, `retract` and `dream --import` with `memory.write is off`; the error names the setting and says that only the user turns it on. `list`, `show`, `history`, `doctor`, `init` and `dream --prepare` and `--status` stay: they are for people, or write no record.

**oml batch.** `recall`, `list`, `show`, `history`, `handoff`, `traps`, `pack` and `graph` are allowed in `oml batch`, so an agent can recall in its first read call. `init`, `add`, `retract`, `doctor`, `dream` and `bench` are refused there (exit 2). A missing store gives exit 1, which does not stop the run.

**Exit codes.** 0 done. 1 no store, record not found, a finding of `doctor`, a damaged file, or the lock not free after 30 seconds. 2 wrong input or a refused record. Output is compact JSON on stdout (pure ASCII); an error is `{"error": "...", "hint": "..."}`.

### The file

`memory.wal` is append-only (the user's OmlMemory, `src\OmlMemory`). It starts with a 12-byte header (`OMLMEMW1`, then the version 1 as a 4-byte little-endian number). After it comes one frame per record: the length of the record (4 bytes), the record, 16 bytes of chain hash, and the length again (4 bytes). A record is the fields in order, written the way .NET's `BinaryWriter` writes them (a string is its UTF-8 length in 7-bit groups, then the bytes): number (int32), time (`2026-10-22T14:30:00Z`), kind, conf (int32), the number of the record this one replaces or retracts (int32, -1 for none), src, method (`add`, `supersede`, `retract`), module, one byte for the tier (3: project), the elements (a count, then the names), the tags (the same), the valid-time window (two flags, each followed by a tick count when set), text, why. There is no width: a text or reason is stored whole. (The limits of `add`, 300 bytes of text and 200 of reason, are its rules for one fact per record; they are not the file's.) A retraction keeps its reason in `why`; its text reads `retracted <id>`, and oml shows the reason as the text, as 2.2.2 did.

The hash of a frame is the first 16 bytes of SHA-256 over the 16 bytes of the frame before it (zeros for the first) and the record's bytes. Any edit of a past record breaks its hash. `tests/memory-check.ps1` decodes the file and recomputes the chain outside oml from this description.

Writers take an exclusive lock on `.lock` while the engine is open (the system releases it if the process dies), so ids are unique and the chain stays in one line, and a second command waits for the first. Before an append, a cut-short last frame is removed: the bytes are first copied to `memory.wal.torn-<UTC time>` next to the file, and the output of `add` or `retract` has `repaired: {bytes, savedTo}`. Unlike 2.2.2, which stopped when the last whole record was unreadable, a tail that does not form a frame is kept in the torn file whatever it holds; nothing is deleted. A file that does not begin with the header was edited: `add` and `retract` stop with exit 1 and write nothing.

**Import.** A project of 2.2.2 or earlier has `memory.log` (a fixed-width line of 850 bytes a record). The first command that opens the store reads every record that passes its check into `memory.wal`, in one step in a folder of its own that is moved into place whole, so two commands that start together import once and one that dies leaves no half file. `memory.log` is not touched (it is the backup; delete it when you no longer need it) and nothing writes to it again. Measured with `oml memory bench`'s stores, the first command (import and search index): 1,000 records 0.3 s, 10,000 0.7 s, 50,000 3.3 s. A record of `memory.log` that fails its check is not imported (it stays in the backup); the engine's import puts a tombstone (a retraction with the method `legacy-corrupt`: not live, never recalled) in its place, so the numbers of the others do not move and what they replace still matches. `doctor` names the places in a note.

**Tamper check.** People may read `memory.wal`, but only `oml memory` writes it. An edit, a removed record, an inserted byte or a frame added by hand breaks the chain, and `doctor` names the record. `recall`, `list` and `handoff` do not show a record that fails its check, and say so in `warning`; `show` says why it does not show it. A bad retraction record is ignored, so the record it retracted becomes live again. The chain shows edits; it is not a signature: someone who rewrites every hash after an edit cannot be found. Records removed from the end leave no trace in the file, so the search index remembers how far it was kept in step, and `doctor` warns when the file has fewer records (best effort: delete `.oml\memory\search` to accept a shorter file on purpose).

**Search index.** `.oml\memory\search` holds the engine's index of the live records (OML2 segments, memory-mapped; `sync.meta` says up to which record it is in step with the file). It is only a cache: a missing, old, cut or damaged index is deleted and built again by the next command without a message, and the answer is the same. A command that writes adds a segment, and the engine scores all segments with the statistics of the whole store, so a store grown one record per command ranks as the same records indexed together (checked on `tests/memory-bench.json`: 40 records added one per command, then the index rebuilt: the same top 8 for every question, the same weak flags).

**Speed.** Measured on one development machine, one process per command, medians in milliseconds including the 90 ms start of oml, on `oml memory bench` stores (30 modules; `--module Orders`). 2.2.2 first, then now:

| Records | recall --module | recall, whole store | add |
|---|---|---|---|
| 1,000 | 167 / 188 | 202 / 225 | 188 / 228 |
| 3,000 | 162 / 230 | 213 / 223 | 180 / 233 |
| 10,000 | 179 / 362 | 445 / 478 | 286 / 362 |
| 50,000 | 314 / 1,084 | 930 / 1,049 | 706 / 881 |

(ReadyToRun builds as released, a machine in use by other work, so read the ratios, not the milliseconds.) Everything is slower now except a whole-store question at 3,000 records, which is level. A command opens the engine (snapshot of the records, search index mapped, entity graph built for the question) where 2.2.2 searched the module's records only, and oml still reads and checks the whole file for its own views. Real projects have tens to thousands of records, where the difference is 20 to 70 ms.

**Recall quality.** `tests/memory-bench.json` has 40 invented records and two sets of questions. The tune set (34 questions, 10 without an answer) was written first; the blind set (26 questions, 6 without an answer) was written in one go before any run against it, and nothing is tuned on it. 2.2.2, then now. Tune: right record first for 22 of 24 answerable questions, top 3 for 23, MRR 0.95; now first for 23, top 3 for 24, MRR 0.98. Blind: first for 19 of 20, top 3 for 19, MRR 0.96; now first for 18, top 3 for 19, MRR 0.92. All 16 unanswerable questions are flagged weak, as before; so are 3 of 24 answerable tune questions (5 before) and 3 of 20 blind ones (4 before). `oml memory bench --quality <fixture.json> [--details]` prints these numbers for any fixture; the records go into a store of their own in a temporary folder, which is deleted.

**oml memory bench** `<new folder> --records N [--runs R]` is for maintainers (`tests/memory-check.ps1` runs it at 1k and 10k records, and at 100k with `-Speed`): it writes a synthetic store of N records into a new folder (one write of every frame, as an import does) and prints the timings as JSON, with the engine's index rebuilt (`rebuild`) and kept (`cached`). `bench --quality <fixture.json>` scores recall on a fixture and writes no store of yours; a fixture record over the limits of `add` or with a secret is refused. Neither is listed in `oml help --all`.

## Context

`oml context <Module> [--task "<words>"] [--budget N]` gives what to know before touching one module, in one answer inside a token budget (`context.budget`, default 300; 1 token = 4 characters). It is always available. Two kinds of fact, kept apart: COMPUTED (from the stored application map: what the module holds, what it references, data nobody writes or reads, public actions and who calls them, REST it exposes or calls, screens, same names in other modules) and REMEMBERED (live memory records of the module and the project-wide ones: traps first, then what `--task` finds, then decisions, preferences, facts; `T#10` is trap 10). Lines are telegraphic. What the budget leaves out is named in one `LEFT OUT` line with the command that gives it (`oml memory show <id>`, `oml map brief --module <Name>`); the header and that line are always there (`over` says a budget is too small for them). With no map or no memory store it still answers and says what it used; `memory.recall` off gives no record. The answer is `{module, budget, tokens, used, leftOut, context}`.

`oml context --session` is the project line (modules, what they reference, the 3 newest traps) that the session-start hook gives; it needs `context.session`.

Three switches let the same text ride along on its own. All are off by default and absolute when off (a switch that is off never runs, by any route; `oml context --session` says so):

- `context.session`: the session-start hook adds the project line after the profile.
- `context.firstTouch`: the first command in a session that names a module file (`inspect`, `describe`, `find`, `tree`, `flow`, `check`, `validate`, `query`, `export`, `openapi`, `stats`, `header`, `apply`, `tidy`, `review`) carries a `context` field with that module's pack, once per module per session (a session is the agent's own session variable, else 30 minutes without a command; the marker is `.oml/context-session.json`).
- `context.onError`: a failed command carries a `context` field with the memory traps that match it.

Only the user turns a switch on (`oml config set context.firstTouch on`). Turning one on holds back the output of the commands above until they end, to add the field.

## Create a project

`oml create <project | path> [--dir <parent>] [--in <folder|file.oap|file.oml>]... [--author "<name>"] [--hooks claude|copilot|codex|gemini|all] [--no-skill] [--no-library] [--no-doctor]` is the starting point of a project, such as `oml create falcon --in C:\Downloads\falcon` or `oml create C:\work\falcon`. The name is 1-40 lower-case letters, digits and hyphens; a path gives the parent folder and the name, and missing folders are made; the folder `<parent>\<project>` must be new or empty, and nothing is created when an input is wrong. `--hooks` installs one agent's hooks (as `oml hooks install --agent`). `oml create --ask` asks a person for each of these, one question at a time, and shows the command line it stands for; without `--ask`, a missing name prints the usage.

- **Folders:** `modules/` (the project's `.oap` and `.oml` files), `staged/`, `specs/`, `browser/`, `mocks/`, `scenarios/`.
- **Memory:** `.oml/memory/memory.wal`, as `oml memory init` makes it.
- **The agent's instructions:** a copy of the `skill/` that came with this oml, `AGENTS.md` (any agent) and `CLAUDE.md` with `@AGENTS.md` (Claude Code). `--no-skill` leaves them out.
- **No hooks.** Agent hooks are optional: run `oml hooks install` in the project when you want them (see [Agent hooks](#agent-hooks)). `--no-hooks` is still accepted and does nothing.
- **Project profile:** `.oml/oml-config.json` with every default, and `author` from `--author`; see [Project profile](#project-profile).
- **OutSystems docs:** `oml doc library fetch`, once per machine: skipped when the library is there. `--no-library` leaves it out.
- **Setup check:** `oml doctor`; what it finds is in `notes`. `--no-doctor` leaves it out.
- **`.gitignore`** (staged copies, caches, local state) and **`PROJECT.md`** (the layout and the next steps).

The output has `ready`: one row per step with `status` (`done`, `skipped`, `failed` or `attention`) and, when it did not finish, `fix`: the command that repeats it. `optional` lists what a person may still want: `oml config set`, `oml team-rules add`, `oml hooks install`, `oml browser start --headed`, `oml menu explorer`.
- **With `--in`:** the modules are copied into `modules/`, and the application map is built under the project's name (`oml map build <project> --in modules`), so `oml map overview` works there at once.
## Map

`oml map` is an application map of a whole project (for example the 24 applications of one domain), for agents that need to know what is where and what depends on what without loading modules.

- `oml map build <project> --in <folder|file.oap|file.oml>... [--app <Name>]...` reads every module once (the same inputs as `oml architecture`).  Project names are lower-case letters, digits and hyphens, such as `falcon`. The map lives in `%LOCALAPPDATA%\oml-cli\maps\<project>` (`OML_MAPS` overrides it) and is shared by every folder that works on the project. A later `oml map build <project>` reuses the inputs and reads only the files whose bytes changed. A file no module could be read from stays out of the map (`failed`); when no file can be read, the exit code is 1.
- Read store: `describe` (plain form) and `find --text` answers are kept per module file in `maps\_store` and served, byte for byte, while the file is unchanged; at most 512 files and 256 MB, oldest removed first; `OML_STORE=live` reads live.
- The current folder remembers its project in `.oml/map.json`, so the queries there need no `--project`. Elsewhere, add `--project <name>`. `oml map list` lists the maps.
- Every answer says when an input file changed or is gone since the build (`stale`).

| Query | Answer |
|---|---|
| `oml map brief [--module <Name>]` | The project picture in one call, a few KB: `applications` (modules with layer, kind, what they hold); `entryPoints`: `restExposed` (`Module.Api.Method VERB url -> flow`), `timers`, `processes` (launch event), `ui` (`Module/UIFlow/Screen: actions`, screens and blocks alike), `publicActions` called from other modules (call nodes, functions in expressions, JavaScript `$actions`); `data` per `Module.Entity`: `writtenBy` (flow and ops), `readBy`; `notice`: `neverWritten` (read, written by no flow; static entities left out), `neverRead`, `sameNameInSeveralModules`, `neitherReadNorWritten`, `unusedPublic` (no caller in the map: no call node, function use or `$actions` call); `consumedApis` with their callers; `next`: up to 8 commands to try, entry points first (`oml flow <file> <path>`). Every list is whole. `--module` narrows it to one module. Screen aggregates and writers outside the map are not seen. |
| `oml map overview` | Applications, their modules (layer, kind, what they hold), the consumed APIs with base URL and method count, totals. |
| `oml map uses <element>` | Where it is defined and every flow that calls it (`calledBy`: call nodes, and with `use` an action used as a function in a node's expression or named by a JavaScript node through `$actions`, as the platform's check counts it; `calls` names which screen or block action a caller runs, since screens repeat names), reads it (`readBy`, for an entity) or references its module (`referencedBy`). `Module.Element` picks one module; `Module.MainFlow/Screen/Action` one screen action. |
| `oml map impact <element>` | Every flow that runs it, up through the callers (depth 5), the processes launched on an entity, the timers that start the affected flows, and the modules involved. Several elements, `--change` or `--html`: the plain report below. |
| `oml map data <Entity>` | Who writes it (`create`, `update`, `createOrUpdate`, `delete`), who reads it, the processes it launches, and the lineage of its attributes: `valuesFrom` (an API output assigned into it) and `valuesTo` (the API inputs it feeds). |
| `oml map api <Api.Method>` | For an exposed method (`mcp.Rpc`): `exposed: true`, the module, verb, URL, `implementedBy` (the flow), what it `calls`, the consumed methods in the map with the same verb and URL, and `next`. For a consumed one: verb, URL, inputs (`path`, `query`, `body`, `header`), outputs, whether the module holds a sample response, the flows that call it, `inputsFrom`, `outputsTo`, and `chain`: the APIs that run after it, through entities and the processes launched on them. |

**What the lineage follows.** Only what Service Studio itself sees, never field names: an argument expression that reads another call's output (`Fetch.Response.CustomerId`), an assignment into the record a Create or Update saves (`Rec.ExternalId = ...`), an aggregate or entity Get result passed to a call (`FindCustomers.List.Current.Customer.ExternalId`), and the inputs and outputs of wrapper actions in between (an integration module that calls the API inside a public server action). Processes start from an entity event (`launchOn`), an explicit `Launch<Process>` call or a timer. Screens and blocks that only show data are not traced.

**The impact report for people.** `oml map impact <element>... | --change <file> [--versions <file.json>]... [--html <file.html> [--force]]` answers in plain words for developers, testers, analysts and leads: how big the change is (a one-line verdict: wide, medium, small or none, said with a risk word, high, medium or low, and the plain reason), what to test, which applications it touches and what changed. One element without options keeps the JSON above; several elements, `--change`, `--versions` or `--html` give the report. The report is in English.
- `--change` reads what `oml review <before> <after>` printed (its `changes`), what `oml check --diff` printed (the elements of fixed and introduced findings), a JSON array of names, or a text file with one `Module.Element` per line. Save the JSON first: `oml review a.oml b.oml > review.json`.
- `--versions` adds who published what: save `oml studio versions <Module>` to a file and give it; repeat for more modules.
- The JSON: `title`, `headline`, `verdict` (the level in words and its first reason), `story` (plain sentences), `reach` (`level`: `wide`, `medium`, `small`, `none`; `label`; `reason`; `reasons`; `text`: all reasons), `stale` (when the map is older than its files: in plain words, with the rebuild command), `counts`, `changed`, `rings` (`direct`, `near` one step away, `further`: each flow with `why` in words, module, application), `applications` (the closest ring each reaches), `references` (modules to refresh after publishing), `timers`, `processes`, `tests` (`id`: kind:module/name, `what` to do, `why`, closest first), `prepare` (what testers need first: a test environment, who runs the REST lines, Service Center for timers), `throughOthers` (the closest flows with no line of their own), `limits` (what the list leaves out), `dates`, `timeline`, `notFound`, `versionsHow`, `next`. Every list is whole.
- `--html` writes the same report as one offline page in the dashboard's look (light and dark, prints with every list open): the report date and the map's date, the verdict first (an out-of-date map is said inside it), what changed, in short, then what to test as a checklist people tick (ticks kept by test id in the browser; printed, with Pass, Fail, Notes and a Tested by line), what the list does not cover, which applications it touches (checks on screens, REST methods, timers and processes in each), the flows under Details for developers, and a box that explains the words (element, map, flow, direct, one step away, the kinds the report shows, REST method, timer, process, publish, refresh dependencies). It prints `written` and the counts; it never replaces a file without `--force`. The dashboard's Impact page makes it in three steps (module, element, Show impact) and shows it in plain words first.
## Mock

`oml map mock <Api.Method> | --api <Api> | --all [--personas <file.json>] [--out <folder>]` (old name, still works: `oml mock`) writes mock responses for consumed REST APIs, to paste into a mock server such as Castlemock. It reads the application map (`oml map build` first), so the mocks agree with each other across the chain.

- **Personas.** By default five: `normal` (two items in every list), `empty` (empty lists), `many` (five items), `not-found` (404) and `error` (500). Every persona has its own request values, and one value per linked group.
- **Linked groups.** Values the map links share one value per persona: GetClient's `Response.CustomerId`, the `Customer.ExternalId` it is saved in, and the `CustomerId` input of GetCreditLines that reads it. So the CustomerId that GetClient returns for a persona is the value that selects GetCreditLines' answer for the same persona. An input the map links to nothing still gets one value per persona.
- **Real test data.** `<out>/personas.json` lists every persona with its linked values. Copy it, put the dev test values in (an entity of test customers, or names the developer gives), and run again with `--personas <file>`. A value key is a group (`Customer.ExternalId`, `CrmApi.GetClient.Id`) or a plain field name (`FullName`), which sets that field in every response of the persona. A persona may set `items` (list length) and `status`. A value that looks like a secret is refused.
- **Shape.** When the module holds a sample response for the method (imported with the API), the mock keeps its shape, wire names and fields the module does not model; dates stay dates and lists get the persona's length. Without a sample, the shape comes from the API's structures and their types. The same input always gives the same output.
- **Output.** `<out>/<Api>/<Method>/<persona>.json` (the response body) and `<out>/<Api>/checklist.md`: per method the verb, the URL, and per persona the status, the request values to match (`CustomerId=EI-1003 (query)`) and the file to paste. Point the consumed API at the mock in Service Center (its effective URL); the module does not change.
## Flow

`oml flow <module.oml> <Action>` prints one flow (an action, a screen action, a data action or a preparation) as a graph, for the Dif page's flow diagrams and for scripts: `{element, kind, nodes: [{id, name, kind, x, y, detail}], edges: [{from, to, kind}]}`. `x` and `y` are Service Studio positions in model units (Studio's snap grid: 7 steps are 1600 units). A node's `id` is its path under the flow (its name, or `Kind[index]` when it has none), so the same node has the same id in a module and its staged copy. `detail` says in one line what the node does (`if N = 1`, `call Customer_Save`, `Total = 0`; a JavaScript node names every client action it uses: `javascript: uses $actions.ChatStep, $actions.ToolEnd`). Edge kinds are the connector types: `Sequence`, `True`, `False`, `Cycle`, `Otherwise` and so on. A screen or block has no flow of its own: it answers (exit 0) with the flows it holds, `{element, kind, flows: [{path, event}], next}` (no `nodes`), the handler of its lifecycle events first (OnInitialize, OnReady, ... by event binding, `event` names it), then data actions, then by name; `next` is `oml flow` on the first. An element that has no flow and holds none (an entity, a structure) is an error with exit 2 that says its kind first: `'OrderDto' is a Structure, not a flow; oml describe <module> OrderDto shows it.`

## Show change (the Dif page)

`oml dashboard --change <file.md> [--port N] [--no-open]` (old name, still works: `oml show-change`) starts the dashboard on its Dif page for one Markdown file: a change walkthrough an agent writes for a person, such as `specs/orders-export.md`. The person reads what changes and why, opens the elements it names, sees the review of the staged module, and sends comments back. The idea comes from diffmap (MIT); oml rebuilds it for OutSystems modules, inside the dashboard, with no Node or npm.

The page shows normal Markdown (headings, lists, tables, code), and these oml parts. Relative paths are read from the Markdown file's folder.

- **Element links.** `[[Orders.staged.oml#MainFlow/Orders/LoadData]]` shows the element name as a button; a click shows `oml describe` of it under the paragraph. `[[Orders.oml]]` names the module. Paths are the ones `describe`, `tree` and `find --text` print.
- **Call stacks.** A `callstack` fence: one row per line, the first character marks it (`+` new, `-` removed, a space unchanged). Nest with tree marks such as `|--` and `\--` (box-drawing characters work too). A row can end with element links and a `# note`.
- **Review.** A `review` fence with `before: <module.oml>` and `after: <staged.oml>` (and an optional `title:`) runs `oml review` of the two and shows the risks, changes and new check findings, from the model, not from the agent's text.
- **Flows.** A `flow` fence with `module:` and `action:` draws the action's flow as Service Studio lays it out (`oml flow`). A `flow diff` fence with `before:`, `after:` and `action:` draws both versions in one diagram: new nodes and connectors green, removed ones red and dashed, changed nodes (another kind or what they do) amber. An action only one side has is all new or all removed. Select a node to see `oml describe` of it. `action:` takes an element path, such as `Customer_Save` or `MainFlow/Orders/OnSave`; an optional `title:` names the diagram.

The rows of a `callstack` fence:

```text
 Customer_Save(Name) [[Orders.staged.oml#Customer_Save]]
+|-- if Trim(Name) = "": raise InvalidName   # the new check
 \-- CreateCustomer(record)
```

The lines of a `review` fence:

```text
before: Orders.oml
after: Orders.staged.oml
```

- **Images and video.** `![Today](media/save-today.png)` shows the image under the paragraph, with its label as a caption. A `.mp4` or `.webm` path shows a video with controls. The path is relative to the Markdown file's folder and must stay below it. Typical source: `oml browser page <screen url> --screenshot media/save-proposed.png`. A file that is missing or refused shows a red message with the reason, not a broken image.
- **Galleries.** A `:::gallery` block groups images: `side-by-side` (a row that wraps on a narrow window), `grid` (small tiles) or `carousel` (one at a time, **Previous** and **Next** buttons, "n of m"). An optional title goes last in square brackets.

The lines of a gallery (the block ends with a line that holds only `:::`):

```text
:::gallery side-by-side
![Today](media/save-today.png)
![Proposed](media/save-proposed.png)
:::

:::gallery carousel [Saving a record]
![Step 1](media/step1.png)
![Step 2](media/step2.png)
:::
```

**Media route.** The page reads files through `GET /dif-media?key=<key>&md=<full path of the .md file>&path=<relative path>`. The key is in the query because an image or video element cannot send the `X-Oml-Key` header (as for `/download/`). The dashboard refuses (403 for a wrong key or path, 404 for a missing file, 413 for a large one): a wrong key, an `md` that is not an existing `.md` file, an absolute path, a drive letter or `:`, a UNC path, `..`, a path that leaves the `.md` file's folder, a link or junction on the way, an extension other than `.png`, `.jpg`, `.jpeg`, `.gif`, `.webp`, `.svg`, `.mp4` and `.webm`, and a file over 50 MB. The answer has the right `Content-Type`, supports one byte range (video seeking) and carries `Content-Security-Policy: default-src 'none'; style-src 'unsafe-inline'; sandbox`, so a script inside an SVG never runs. The page policy allows `media-src 'self'`.

**Comments.** Select text and press **Comment** (Ctrl+Enter saves, Esc cancels). Comments stay in this browser, per file. **Copy comments** copies them as a numbered list (`1. In "<section>", on "<quoted text>": <comment>`) for the agent.

**Updates.** The page reads the file again when you come back to its tab and shows the new version if the agent saved one (no timer); **Reload** reads it at once. `#/dif?file=<path>` in the dashboard address opens another file. The dashboard only reads the file: at most 2 MB, `.md` only.

## Project profile

`.oml/oml-config.json` in the project root says what agents do, skip and ask in this project, and which oml commands may run. A person sets it; agents must follow it over the defaults of the skill. (Up to 1.22 the file was `.oml/config.json`: that name is still read, `oml config init` renames it, and the next `oml config set` writes the new name.)

- `oml config` starts with `summary`: four plain lines for the next change (how `apply` writes, install, publish with references, deletes and data deletion; the same words the next steps use). Then comes the profile: the lines an agent follows. Only what differs from the default work is listed, plus the author line (see **Author** below) and the approval lines: what agents run without asking (`autoApprove.*` on) and what still needs a yes.
- **Work styles.** `oml config presets` lists four sets of the approval and command keys (`autoApprove.*`, `commands.install`, `publish`, `references`; never `ui.*`, `checks.*` or `author`) and `current`, the one the project's values match, else null. `oml config preset <name> [--dry-run]` writes one and answers `{preset, file, set, unchanged, locked}` (`set`: the keys that changed; `locked`: keys a lock kept; `--dry-run` writes nothing; an unknown name exits 2 and lists the names). `careful`: the defaults (apply writes a staged copy; ask before install, publish, references, deletes and data deletion). `solo`: apply changes the module itself after a backup, install without a question; still ask before publish, references, deletes and data deletion. `devfast`: solo plus publish and references without asking; still ask before deletes and data deletion. `readonly`: install, publish and references commands off (refused) and apply asks first. `oml config set` without a key also takes a work style name, and the menu's settings screen lists them first.
- `oml config show` lists every setting with its value, default, choices and what it does.
- The next step of each command follows the profile: a `next` that names install, publish or references says what this project wants in one sentence with the exact command: ask first (the default), run it without asking (`autoApprove.*` on, with "(project profile: <setting>)"), or the user's step (`commands.*` off). `oml apply` with a staged path while `autoApprove.install` is on also adds `profile` to its report: the same apply without a staged path changes the module in one step.
- `oml config set <key> <value>` changes one setting and makes the file when it is missing: `oml config set ui.targets desktop`, `oml config set ui.themes light`, `oml config set ask.testing off`, `oml config set browser agent`, `oml config set autoApprove.install on`, `oml config set commands.upskill off` (turning a `commands.*` setting on again is the user's step; see the table).
- **Questions for a person.** Run by a person in a terminal without the argument they need, `oml create`, `oml hooks install` (which agent), `oml config set` (which setting, then its value with the choices), `oml team-rules add` (which file) and `oml studio open` (which module) ask for it and print the command line the answers stand for. An agent, a script or CI is never asked: it gets the usage as before. `output.color` (auto, always, never) sets the colours of the readable view; JSON has none.
- `oml config example` prints every setting with its default and a comment, as the file takes it (comments are allowed): copy it, change what you need. The same text is `docs/oml-config.example.jsonc` in the repository and `oml-config.example.jsonc` in the release.
- `oml config init` writes the file with every default. `--dir <project>` works in another folder. The file is found from the current folder upwards.
- **Global config (per user).** `%APPDATA%\oml-cli\oml-config.json` (same format; `OML_GLOBAL_CONFIG` names another file, which the tests use) applies to every project, and to a folder with no project. Per key the order is: default, then the global file, then the project's file, then the variables that exist today (`OML_AUTHOR`, `OML_STUDIO_URL`). `--global` on `oml config set`, `init`, `preset`, `show` and the bare command works on that file alone; without it nothing changes for a person who never makes one. `oml config show` gives every setting a `source` (`default`, `global`, `project` or `env`) and names `globalFile`; the bare command names the file in `summary`, `profile` and `globalFile` when it contributes. With a global file, a project's file holds only the keys it sets (`oml config init` in a project writes none of its own yet, a value written from the defaults would hide the global one); `oml config set --global` writes only the keys you set, `oml config init --global` writes every setting. A switch stays absolute: whichever file gives the effective value `off`, nothing runs by any route; the refusal names the key, that file and the command that changes it (`oml config set <key> on --global` for the global file), and every folder the line concerns counts, the current one too. A project that sets a key overrides the global value either way; a lock (`hooks.omlWrites`) holds in both files; an agent cannot turn a `commands.*` setting back on in either file. A global setting such as `autoApprove.deletes` applies to every project of this user: `oml config show` always names its source, so nothing is hidden. The self-test ignores the global file.

| Group | Settings |
|---|---|
| `ui.*` | `targets` (desktop, tablet, phone), `themes` (light, dark), `rtl`, `accessibility`, `translations`. |
| `checks.*` | `browser` (was `qa`; the old key is still read), `review`, `uiChecklist`, `bestPractices`, `testScenarios`, `testData`: off means agents do not run or offer it unless the user asks in the task. `qa` and `testScenarios` are also refused by the command. |
| `ask.*` | `testing`, `testScenarios`, `devUrl`, `producerChoice`: on means agents ask. |
| `autoApprove.*` | True means agents run the step without asking, then report the exact command and its result: `apply` (on by default; it writes a staged copy), `install` (with `commands.install` on: `oml apply <module.oml> <spec.json>` without a staged path changes the module itself, after a backup `<file>.<time>.bak`, and refuses new errors, so there is no staged copy and no separate `oml install`; `oml review <backup> <module>` shows the change; a staged path still stages), `publish`, `references`, `dataDeletion`. All but `apply` are off by default. (`ask.install`, `ask.publish` and `ask.dataDeletion` were replaced by these; a file that still has them gets a problem line.) |
| `commands.*` | `install`, `publish`, `references`, `pull`, `studio`, `migrate`, `upskill` (reads your agent session history): off means oml refuses the command, however it is called: the CLI, `--no-profile` (it never passes a `commands.*` setting), `oml mcp`, `oml code` (the gated call comes back denied by a policy rule, not paused for an approval), `oml batch`, a warm worker, the dashboard and the menu. The refusal exits 2 with `{error, setting, next}`: the error names the setting and the project file, `next` says to do the step in Service Studio or the environment's own pages, or ask the user. Every project the line could concern counts, and one with the setting off refuses it: the current folder's, each `--dir` (any form). `--help` passes only where the command just prints its usage. Only the user turns one on: `oml config set commands.<x> on` (or a preset that would turn one on) is refused unless a person runs it at a terminal (stdin and stdout not redirected, no agent session variable, not `oml mcp` or `oml code`) and types `on` when asked, or in the Settings page of a dashboard a person started at a terminal. Turning one off is always allowed. A profile that cannot be read refuses every `commands.*` command until it is fixed, and `oml hooks` refuses an agent's edit, write or shell write of `.oml/oml-config.json` (agents use `oml config set`). |
| `apply.autoLayout` | On: `oml apply` lays out new flows whole and places new nodes of existing flows at the change. Off: the same, except that an existing flow is never laid out whole, even when an edit wrote it again; `tidyFlows` still lays out the flows it names. |
| `migrate.*` | `serverStore` (session variables that server logic writes, sensitive ones and records go to the `SessionValue` store; off: they stay manual), `mergeServerCalls` (consecutive server calls of a screen action become one server action; off: they stay), `copyExposed` (as `--copy-exposed`; off by default). |
| `lane.fast` | A change of only CSS values or texts of existing elements takes 2 tool calls: no browser check, review file or questions. |
| `browser` | `oml` (oml browser and its own Edge or Chrome) or `agent` (the agent's built-in browser). |
| `app.devUrl` | The base URL of the app in DEV. |
| `author` | The name oml writes as creator and last modifier of what it creates or changes (see below). One line, at most 100 characters; `""` clears it. The `OML_AUTHOR` variable wins over it. |
| `outsystems.mcpServer` | The address of Service Studio's MCP server (O11), such as `http://127.0.0.1:41820/mcp`. `oml pull`, `publish`, `references`, `studio` and `doctor` use it, and agents are told it. Only this computer (127.0.0.1 or localhost), because the file is shared with the repository. The `OML_STUDIO_URL` or `OML_STUDIO_PORT` variable wins over it. |
| `outsystems.odcMcpServer` | The address of the OutSystems MCP server of your ODC tenant (`https://<tenant>/mcp`). Agents use it for ODC apps; oml does not call it. |
| `code.*` | `use` (agents write `oml code` programs for steps of three or more calls), `maxResultChars` (0 to 1000000, default 0: the whole result and printed output reach the agent; a number cuts there and says so, `limits.max_result_chars` and `limits.max_log_chars`), `maxValueBytes` (default 67108864, `limits.max_value_bytes`), `requireTerminal` (default on, `approval.require_terminal`; `oml config set code.requireTerminal off` warns that agents can then approve their own gated calls), `daemon` (default on: `oml code run` goes through the project's local daemon, see Code mode; off: every run in its own process). They go into the generated `.oml/codemode/config.json`; order: oml's defaults, then `oml config`, then `.oml/codemode.json`, which stays the advanced file and wins for limits (for approval it can only tighten: it cannot turn `requireTerminal` off). |
| `memory.*`, `docs.library`, `map.use` | `recall`, `write`, `reminder`; the docs library; the application map. |
| `search.semantic` | `off`, `gated` (default) or `on`. Gated: `oml doc --search` and `oml spec --search` (also `--in`, `--library`) rank by words, and only a weak result is searched again by words and meaning (the Model2Vec model in `models/` next to `oml.exe`, 8 MB, offline), still reported weak. On: always by words and meaning. Off: the model is never loaded by any route. A missing model means words only, with a note. `oml find --text` always uses words. |
| `hooks.*` | `bigDocs`, `testDataApi`, `externalBrowser`, `sessionProfile`. Locked on: `omlWrites` (the only locked setting). |
| `performance.*` | `warm` (on: model commands run in a warm oml worker, see [Warm workers](#warm-workers-oml-warm)), `warmWorkers` (1 to 8, default 2), `warmIdleMinutes` (1 to 1440, default 20). |

The file holds no secrets: a text value that looks like one is refused. An unknown key or a wrong value is ignored and named in `problems`.

Every decision oml takes from a profile reads it one way, fail closed: the profiles of every project the line could concern (the current folder, the folder oml or its server was started in, a folder the dashboard is handed, each `--dir`). A setting that lets something happen (`commands.*`, `autoApprove.*`, `checks.*`, `migrate.*`, `code.daemon`, `performance.warm`) counts only when all of them have it on; a guard (`hooks.*`, `code.requireTerminal`) when any has it on; `ui.targets` and `ui.themes` offer only what all of them support. A file that cannot be read lets nothing through that needs a setting (the command is refused and says why) and keeps every guard on; values that decide nothing (author, hosts, limits) fall back to the defaults.

`oml browser` follows `ui.targets` and `ui.themes`: a `--width` of a size the project does not support (phone under 600 px, tablet under 1024 px, desktop from there) or a `--theme` it does not support is refused with the reason. `--no-profile` skips the check once, for when the user asks for that size or theme in the task. A command whose check is off is refused first (exit 2): `oml browser page`, `run` and `record` need `checks.browser`, and `oml test scenarios` needs `checks.testScenarios`. The message names the setting and the file; `oml config set checks.browser on` turns it on, and `--no-profile` runs the command once when the user asked for it in the task. `oml browser start`, `stop`, `oml browser` alone and `--help` are never refused. A step inside `oml batch` is not checked.

**Author.** Service Studio shows "Created by" and "Last modified by" on most top-level elements; without a name it shows Unknown. `oml apply` (with what a `copy` pastes) and `oml new` write the author as `CreatedBy` on what the run created and as `LastModifiedBy`, with `LastModifiedDate` set to the local time, on what it created or changed, found as `oml review` finds changes. Other elements are not touched. The apply report has `author` (the name, or null). A field this Service Studio build does not let oml write is skipped; when no element took the name, `warnings` says so once. Without an author (or with an `OML_AUTHOR` that is not a valid name, which `next` then names) the apply still saves, and `next` says to ask the user for a name and run `oml config set author "<name>"`, which the next apply writes; the saved change needs no second apply. The profile always has one author line: the name, or "ask the user before the first change". `oml create --author "<name>"` sets it in a new project.

Agents get the profile from the session-start hook (see [Agent hooks](#agent-hooks)), so it costs no command. Without hooks, the skill tells them to add `oml config` to their read call.

## Agent hooks

`oml hooks install` adds a pre-tool hook to the project for every agent that supports one, so skill instructions become checks the agent cannot skip. A hook costs no tokens; a refused call costs one short message.

**What it refuses** (exit 2; the agent is shown the reason and the command to use instead):

- Reading a large skill reference whole: `skill/reference/commands.md` (about 47k tokens), `spec.md` (about 19k) and `model-api.md` (about 14k). A read needs a `limit` of at most 400 lines, a Grep in content mode a `head_limit` of at most 100, and a `cat`, `type` or `Get-Content` of the file a pipe or a line limit. The refusal points to `oml doc commands#<section>` or `oml spec <key>`. Only paths that end in `reference/<file>` count, so another project's `spec.md` is not refused.
- Changing an `.oml` file (rule 9): an edit or write tool on it (Edit, Write, MultiEdit, StrReplace, write_file, replace, ...), a patch that names it (Codex `apply_patch`), or a shell command that writes it (a `>` redirect, `Set-Content`, `Add-Content`, `Out-File`, `sed -i`, `WriteAllBytes`). `oml apply`, `oml install` and copies are not refused.
- Calling an allowed test-data host other than through `oml test data` (curl, `Invoke-RestMethod`, WebFetch, ...): see [Test data](#test-data).

A read of part of a file is allowed however the agent names the range: `limit` (Claude Code, Cursor, Gemini CLI), `view_range` (Copilot) or a start and end line (VS Code), at most 400 lines.

With `browser` set to `agent` in the [project profile](#project-profile), it also refuses a shell command that starts Edge, Chrome or Firefox or opens a URL; `oml browser` is allowed. `hooks.bigDocs`, `hooks.testDataApi` and `hooks.externalBrowser` turn the guards off; the `.oml` guard stays.

**Session start.** `install` also adds a session-start hook (`oml hooks session`): when the project has `.oml/oml-config.json`, the agent starts with the project profile as context. `hooks.sessionProfile off` turns it off.

**The command line.** The hook is written as `C:/tools/oml/bin/oml.exe hooks check`: forward slashes, no quotes. Claude Code runs hooks in bash and GitHub Copilot on Windows in PowerShell, where a line that starts with a quoted path is not a command: the hook fails and Copilot denies every tool call ("hook errored"). A path with a space keeps its quotes and gets a `powershell` line for Copilot; a folder without spaces is safer. Hooks installed by oml 1.21 or older: run `oml hooks install` again (`oml hooks status` says so).

Anything the hook cannot read is allowed: a broken hook never blocks work. Each check starts `oml.exe` once (about 35 ms).

**Memory reminder** (the end-of-turn hook, `oml hooks stop`): small models often forget `oml memory add`. When the agent finishes, the hook asks it once to save what the next agent should know, and only when all of these hold:

- the session changed something or tested the app (`apply`, `install`, `new`, `publish`, `references`, `extension new`, `app pack`, `browser`) and saved nothing (`memory add`, `retract` or `dream --import`), going by the usage log since the session started (the transcript file's creation time, else the last 2 hours);
- the project folder has a memory store (`.oml/memory/memory.wal`, or the `memory.log` of 2.2.2 and earlier);
- the agent is not already continuing because of a stop hook (`stop_hook_active`), so it never asks twice.

The message says to save one to three short records (recall first, `--supersedes` to correct one), not to save what the module already shows, and to finish with one line when nothing is worth keeping, so it never forces filler. A session that only read or answered gets no extra turn. `OML_MEMORY_REMINDER=0` turns it off.

**Where** (`--dir`, else the current folder; `--agent claude|copilot|codex|gemini` for one, default all):

| File | Read by | Notes |
|---|---|---|
| `.claude\settings.local.json` (PreToolUse, Stop) | Claude Code; Cursor | Cursor reads Claude Code's settings files. |
| `.github\hooks\oml.json` (preToolUse, sessionStart, agentStop) | GitHub Copilot: VS Code agent mode, the Copilot app, Copilot CLI | Copilot's own format (version 1, a `powershell` line on Windows). In VS Code, agent hooks are a preview and run with **Copilot** as the session target; your organization may limit hooks. A file of oml's own: `remove` deletes it. |
| `.codex\hooks.json` (PreToolUse, Stop) | Codex | Codex runs project hooks only after you trust the project. |
| `.gemini\settings.json` (BeforeTool, AfterAgent) | Gemini CLI | oml adds its entries next to your other settings. |

Not covered: the Copilot cloud agent (it runs on GitHub's Linux machines, where this `oml.exe` does not exist), Windsurf, Cline and Kiro (other hook formats). Agents without a hook still follow the same rules from `AGENTS.md` and the skill; only the automatic check is missing.

The files hold this machine's `oml.exe` path, so they are personal and not committed (`oml create` adds them to `.gitignore`). `install` keeps your other settings and hooks and replaces only oml's entry; run it again after you move `oml.exe` (`status` says `exeFound: false`). `remove` takes out only oml's entries and deletes a file that held nothing else. A settings file that is not valid JSON is never changed, and then no file is changed. Agents read hooks when a session starts.
## Menu

`oml menu` is an interactive menu for people at a terminal: tasks in groups, each with a one-line description, the exact command line shown before it runs, a project settings editor and a list of every command. **Agents must not use it** (it waits for keys and never prints JSON). A bare `oml` prints the overview for everyone; a person types `oml menu`. Commands that miss an argument ask for it only with the global `--ask` (`oml create --ask`, `oml config set --ask`, `oml hooks install --ask`, `oml team-rules add --ask`, `oml studio open --ask`); without it they print their usage, so an agent never waits on a question. `oml menu` with redirected input exits 2 with one error line. The menu does not offer anything that needs a yes from a person (install, publish, deploy, changing a module or environment).

## OutSystems docs

`oml doc library fetch` (old name, still works: `oml outsystems-docs`) downloads the OutSystems 11 documentation, so `oml doc --search "<words>" --library` can answer platform questions: Service Center, LifeTime, Platform Server, deployment zones, network, errors. `oml doc --search` without `--library` searches only oml's own docs; a weak match there suggests `--library`.

**Sources.** Three public GitHub repositories of OutSystems: `docs-product` (product documentation, about 1,700 files), `docs-support` (troubleshooting and support, about 770) and `docs-howtos` (how-to guides, about 120). `--source product|support|howtos` fetches only the named ones; without it, all three.

**What is copied.** Only the Markdown files under `src/` (no images) and the `LICENSE`, unchanged, at the newest commit of the default branch: about 12.5 MB, 2,600 files. A fetch makes 2 GitHub API calls per source and reads the files from `raw.githubusercontent.com`; the system proxy settings apply. A fetch of all three took 91 s on one machine. A new fetch replaces a source only when it completed, so a failed fetch keeps the last copy.

**Update.** OutSystems changes these docs every week. `oml doc library update` asks GitHub for the newest commit of each fetched source (1 call each) and fetches again only the sources that changed; the others stay as they are. Each source in the output has `commit` (yours), `latest`, `upToDate`, and for a changed one `commits`, `changedPages` and the first 10 `pages` (paths under `src/`), then `updated` and `files`. `--check` only reports, downloads nothing, and adds `next: "oml doc library update"` when something changed. `--source` limits it to fetched sources. A source imported with `--from` (`"commit": "local copy"`) has no commit to compare, so it always counts as changed. One run on 2026-11-01 found 212 changed product pages, 41 support pages and 3 how-to pages after 9 days, and took about 2 minutes.

**Where.** `%LOCALAPPDATA%\oml-cli\library\<repo>\`, with `source.json` (repository, commit, date, files, size). `oml doc library` prints them. Delete the folder to remove the library.

**Licence.** The docs are CC BY-NC-ND 4.0, (c) OutSystems. oml does not ship them: each user downloads them for their own use. Do not share or change the copy.

**No access to GitHub.** On a machine with access, download the repository as a ZIP (github.com/OutSystems/docs-product: Code > Download ZIP). Unzip it on the target machine, then run `oml doc library fetch --source product --from <unzipped folder>`. `source.json` then says `"commit": "local copy"`.

**Search.** `--library` searches all fetched sources (at most 10,000 files, 64 MB). A saved index, `library\index.bin` (about 55 MB), holds the sections and their term counts, so a search takes about 0.75 s instead of 1.8 s. `fetch` builds it; a search rebuilds it (about 2.5 s) when it is missing, damaged or older than a source. Delete it at any time. Each hit has `kind: "library"` and `open`: the full path of the file plus `#<section>`. Read that file section to answer. `--library` and `--in` do not go together.

## Company skills

A company skill is your team's own way of working, written as Markdown: naming rules, layers, review steps, a Confluence page saved as Markdown. Company skills override oml's OutSystems best practices. They never override `rules.md` (production safety).

**Format.** Frontmatter with `name` (1-40 lower-case letters, digits and hyphens) and `description` (when to use it), then the text. Headings help: `oml doc <name>#<section>` prints one section.

```markdown
---
name: acme-naming
description: Use when you name modules, entities, actions or screens in Acme projects.
---
# Acme naming
## Modules
Core modules end with _CS. ...
```

**add.** `oml team-rules add <file.md>` checks the file and copies it to `%LOCALAPPDATA%\oml-cli\skills\<name>.md` (one set per user). It refuses: no frontmatter, a bad name, a name of an `oml doc` topic, a description under 10 characters, over 8,000 tokens, or a secret (the `oml memory` secret check). It warns, and still adds: over 2,000 tokens, sentences over 25 words, no headings. A skill with the same name needs `--force`. Edit the source file, then add it again with `--force`.

**Use.** `oml team-rules` lists name, description and size. `oml doc` lists them after the topics, and `oml doc <name>` prints one. `oml doc --search` puts company hits first (`kind: "company"`): all of them when they match well, else only one that scores at least as high as the best oml hit. The Standard loop's read call ends with `; oml team-rules`, so the agent sees them at the start of every task.

**remove.** `oml team-rules remove <name>` deletes the installed copy; your source file stays.

## Learn

`oml learn` lets oml learn from what agents actually did. It reads only local evidence: the usage log (`OML_LOG`), the project's memory store, and the `oml check --json` or `oml review` JSON reports you name. It never calls a model or the network. It writes proposals, never changes: a person accepts each one, and every accepted change can be undone.

- `oml learn report [--since <date>] [--file <usage.jsonl>]... [--check <report.json>]... [--review <report.json>]... [--md <file.md>]`: where agents lose turns. JSON with `commands` (failures, `failureRate`, `medianTurns`: runs per pass in a session, `null` when it never passed), `repeatedFailures` (the same message 3 times or more, in 2 sessions or more), `retries` (failed, then passed in the same session; `fix` names the option names added or removed), `specKeys` (keys that failed 2 times or more), `warnings` (`oml doc warning` ids looked up 3 times or more), `docMisses` (searches with no good hit, 2 times or more), `memory` (counts, and `ignoredTraps`: trap records agents still hit after they were written), `checks` (rules found 3 times or more), and `accepted` (see below). `--md` also writes it as Markdown for people. It changes nothing.
- `oml learn propose [--maintainer [--repo <folder>]] [report options]`: proposals from the report, in `.oml/evolve/<time>/` (`proposals.json`, `report.md`, one `<id>.diff` each) and `.oml/evolve/state.json`. Project level (the default): trap records as ready `oml memory add` commands, and one draft company skill per command family in `.oml/skills/evolved-<family>.md` (built on the one accepted before, if any). `--maintainer`, for oml's own developers, on logs they chose to share as files: insertions into `skill/reference/*.md` as unified diffs; ideas for `warnings.md` texts and docs nobody found become `flags`.
- `oml learn show [<id>]`: the open proposals in full (lines, evidence, diff), or one proposal.
- `oml learn accept <id>`: applies one open proposal. It writes the memory records (`--src evolve`, tag `evolve`), installs the skill with `oml team-rules add --force` (a skill it replaces is kept for undo), or inserts the lines into the doc file (the file is kept for undo).
- `oml learn reject <id> [--why <text>]`: the lines of the proposal are never proposed again.
- `oml learn history`: accepted proposals, with their effect. `oml learn undo <id>`: retracts the records, removes the skill (and puts back the one it replaced), or restores the doc file. A doc file changed since loses only the added lines; if they are not there as they were, undo stops and says so.

**Evidence.** Every proposed line names what it rests on: usage log lines (`usage`, with time, command and error), memory record ids, or check reports. In a company skill the line ends with them, such as `(usage lines 3, 4, 11)`.

**Did it help?** For each accepted proposal, `report` compares the failure rate and the median turns of its commands before and after it was accepted. With 5 runs or more on each side it says `helped`, `no effect` or `worse`; the last two come with the `oml learn undo <id>` command. Fewer runs: `too early`.

**Safety.**
- Only the user's own log and memory are evidence. A message is data: one that reads like an order to an agent (a prompt injection that reached the log) is shown as `(hidden: ...)` and never proposed.
- The secret check of `oml memory add` runs over every proposal before it is written; a lesson with a secret is dropped and only a flag says so.
- Nothing proposes a change to `rules.md`, and `accept` refuses one. A lesson whose text could weaken a production rule (such as `--allow-existing-errors`, `--force`, delete, publish, Anonymous) is not proposed: it becomes a flag for a person.
- An agent may suggest `oml learn report` to the user. It never accepts, rejects or undoes on the user's behalf.

**Dashboard.** The dashboard shows the project's memory records (the Memories page), not these proposals: they stay in the CLI.

## Upskill

`oml upskill collect` is the mechanical half of the `upskill` skill (`oml doc upskill`; the skill is the judgment: which pattern is worth a fix, on which rung). It reads what you typed to coding agents on this project and what those agents ran, from every harness on this machine, plus oml's own usage log, and returns counts per costly pattern with a few redacted examples. Local only: it sends nothing anywhere, no hook, agent file or schedule runs it, and `oml mcp` has no tool for it. `commands.upskill` off in the project profile refuses it (the default is on).

```
oml upskill collect [--dir <project folder>] [--match <name>,...] [--since <date>] [--file <usage.jsonl>]... [--home <folder>] [--examples N] [--top N|all] [--example-chars N|all] [--long-output <chars>] [--write | --out <folder>]
```

- **Where it looks.** Claude Code (`~/.claude/projects/<path with dashes>/*.jsonl`), Qwen Code (`~/.qwen/projects/<path>/chats`), GitHub Copilot CLI (`~/.copilot/session-state/<id>/events.jsonl`, by the folder in `workspace.yaml` or the first line; the SQLite `session-store.db` is not read), Codex (`~/.codex/sessions`, by the folder in the first line; `history.jsonl` has none), Cursor (`~/.cursor/projects/<path>/agent-transcripts`, dated by file time), Gemini CLI (`~/.gemini/tmp/<hash of the project path or the project name>`) and VS Code's Copilot chat (prompts only). A project is matched by its folder name as a whole path part, so worktrees inside it count; `--match a,b` adds other names it was logged under. `--home <folder>` reads another user profile, such as a copied one. A harness that is not there is listed under `missing` with the places looked at and why.
- **What it returns.** `project`, `sources` (per harness: files, sessions, prompts, calls, dates), `missing`, `prompts` (total, sessions, days, `from`/`to`, `byHarness`, `weighted`: the last month, or the last third of a history younger than two months, which is where `recent` counts come from; images, pastes, `interrupted`, `slashCommands`), `patterns`, `oml` and `limits`. Each pattern has `count`, `recent`, `sessions`, `days` and `examples`:
  - `failedCommands`: tool calls that failed, with `repeated` (the same command or tool failing 2 times or more, with its last error) and `ofCalls`.
  - `retries`: a failed shell command run again within the next six shell calls of the session; `passedAfter` and `byCommand`.
  - `refusals`: calls a hook, a permission or an oml gate refused, by command and by reason.
  - `longOutputs`: results of `--long-output` characters or more (default 20,000), with `totalChars` and the commands that produced the most.
  - `corrections`: prompts that say something went wrong (`kinds`: `stillBroken`, `revert`, `toldYou`, `wrongTarget`), `share` of all prompts, and `streaks` of corrections in a row. A phrase list is a signal; whether it was an agent failing or you changing your mind is for the skill to read.
  - `repeatedPrompts`: the same prompt word for word three times or more. `askedAgain`: a prompt of six words or more that shares 70 percent of its words with an earlier one.
  - `oml` is the usage log: runs, failures, `failingCommands`, `repeatedFailures`, `retries` with the options that fixed them, `searchesWithNoHit`. `oml learn report` has the same data in more detail.
- **No cut.** Counts are whole. Only the example lists (`--examples`, default 3, newest first), the top lists (`--top`, default 10, `all` for every group) and an example's text (`--example-chars`, default 240, `all` for whole) are limited, and each says how many exist (`of`, `examplesOf`, `chars` with `cut`). `limits` repeats the settings.
- **Private.** Every example and file goes through a redactor first: keys, tokens, passwords and card numbers (the secret check of `oml memory`), connection strings, email addresses, server names, your user folder, addresses, `NAME=value` secrets and `--password` options. It masks secrets, not meaning: describe a prompt that carries a customer's words, never quote it.
- **--write** (or `--out <folder>`) also writes `.upskill/` at the project root: `prompts-001.txt`, ... with every redacted prompt, oldest first, whole, with date, harness and session, in files of at most 90,000 characters, and `collect.json` (this report). The folder is added to `.git/info/exclude`. Give each prompt file to a reader (`oml doc upskill/sources#reader-brief`).
- **Exit.** 0 with the report; 1 when there is no agent history and no usage log (the report says where it looked); 2 for a wrong option or when `commands.upskill` is off.
- **Dashboard.** Not on the dashboard: run it in a terminal.

## Afk

`oml afk` is the end of a session. The person runs it when they stop working (not overnight, not scheduled); the `afk` skill (`oml doc afk`) is the judgment, this command is the mechanical part: evidence, a record of the ideas, checks of the staged copies, and one report. Nothing in it installs, publishes, pulls or reaches a server: it runs oml's read commands in a child process, and a staged file is accepted only inside the run folder `.afk/<date>/` (added to `.git/info/exclude`). `--dir` names the project; the default is the nearest folder upwards with `.afk` or `.oml`. `--date` names a run (2026-12-02, or 2026-12-02-b for a second one that day); without it, `plan` makes today's and the others use the latest.

- `oml afk plan [--module <M.oml>]... [--hours N | --since <date>] [--browser <file|folder>]... [--no-check] [--top N]`: writes `.afk/<date>/evidence.json` and `notes.md` and prints the evidence. The window is the last session of the usage log (else 8 hours). Sources, each listed in `sources` with ok, missing or failed and why: `touched` (files changed in the window), `usage` (commands, failures, gated commands of the session), `check` and `validate` of each module (platform applications are skipped), `map` notices (needs a built map), `browser` (the JSON of `oml browser page` and `sweep` saved read only in `.afk/<date>/browser/`, or named with `--browser`), `memory` (traps, records of the window) and `teamRules`. `candidates` are the evidence grouped and ranked (`id` c1.., `score`, `area`, `kind`, `person`, `evidence` whole, `traps`); a maintainability finding ranks low, a JavaScript error, a slow call or an overflow high, a module touched this session and a matching trap add. `coverage` and `clusterWarning` say when the top candidates sit in one area. `--no-check` skips check, validate and map (the part that loads modules). `--top N` shortens the printed list and says so; the file keeps all. `next` lists the steps.
- `oml afk idea <id> --title "<text>" [--from <candidate>] [--status candidate|built|shrunk|dropped|not-built] [--kind fix|polish|a11y|perf|copy|layout|empty-state|feature] [--size small|medium|large] [--person ..] [--sees ..] [--evidence ..] [--risk ..] [--reason ..] [--decision ..] [--module <M.oml>] [--staged <file>] [--review <file>] [--preview <png>] [--scenarios <folder>]`: keeps or updates one idea in `ideas.json` (`--remove` drops the entry only). `--from` fills title, evidence, module and kind from a candidate. A built or shrunk idea needs `--module` (its source) and `--staged` (a new file in the run folder, never the source); a dropped, shrunk or not-built idea needs `--reason`. The id `combined` is the staged file with every kept idea applied together.
- `oml afk verify [<id>...]`: for each built idea runs `oml review <module> <staged> --md <staged>.review.md`, `oml check --diff` and `oml test scenarios ... --out <staged>.scenarios`, and keeps `introduced`, `fixed`, `risks` and `ok` with the idea. Exit 1 when one has a problem.
- `oml afk note "<line>" [--section not-looked|decision|verified]`: a line for the matching part of the report (screens behind a login, a choice made for the person).
- `oml afk report [--out <file.html> [--force]] [--open]`: `.afk/<date>/report.html`, one file with its images inside, in the order the skill names: where things are, what was built, dropped, verified, not looked at, decisions with each `oml install` command (shown, never run) and ideas not built; also `report.json`. It states whether the usage log shows a gated command since the run began, and lists what is incomplete (no review, no preview of a UI idea, new findings).
- `oml afk show [--date <run>]`: the same model as JSON. `oml afk list`: the runs with their counts.

**Dashboard.** The Last session tab of Agent activity reads `show` and `list` (no run: one line on how a report is made): the safety line, counts, built, dropped and waiting ideas with their files and install command, the ranked evidence and the report. The dashboard never plans, verifies or reports.
