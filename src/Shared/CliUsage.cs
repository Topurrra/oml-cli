namespace OmlCli.Shared;

// The usage text. No model types: the launcher also compiles this file, so `oml <command> --help` works for the
// commands it runs itself (font, doctor, menu explorer, image, dashboard), even when Service Studio cannot load.
static class CliUsage
{
    // The exit code of an exception nothing handled, as the usage text names it (Program.Guard, an oml batch step, oml mcp,
    // oml app): 2 when it is a path or argument the person fixes, 4 (oml crashed) for anything else. A path problem is an
    // IOException (file and folder not found, path too long, in use), UnauthorizedAccessException, or an ArgumentException
    // of exactly that type (Path and File throw it for a bad path). Its subclasses ArgumentNullException and
    // ArgumentOutOfRangeException are oml's own null and index bugs: 4, never "check the path".
    public static bool PathProblem(Exception e) => e is IOException or UnauthorizedAccessException || e.GetType() == typeof(ArgumentException);

    // Every usage line, under its area ("Project:", ...): `oml help --all` prints it. The overview below names the same
    // areas with the same commands (`oml commands --check` compares them). A command word belongs to one area.
    public const string Text = """
        Project:
        oml create [<project|path>] [--dir <parent>] [--in <folder|.oap|.oml>]... [--author "<name>"] [--hooks <agent>] [--no-skill] [--no-library] [--no-doctor]   (a project ready to work in; --ask: one question per value)
        oml config [show | init | example | presets | preset <name> [--dry-run] | set <key> <value>] [--dir <project>]   (the profile .oml/oml-config.json: every setting with its value and a comment; presets: work styles; example: all settings)
        oml project refresh [--dir <project>] [--dry-run]   (update skill/, AGENTS.md, config file, agent files, hooks to this oml; --dry-run lists the changes)
        oml hooks [status|install|remove] [--dir <project>] [--agent claude|copilot|codex|gemini|all]   (agent guards: no big references read whole, no .oml edits, no test-data API; the profile at session start)
        oml agents [status|install|remove] [--dir <project>] [--agent claude|copilot|codex|gemini|qwen|cursor|all] [--model <tier>=<id>] [--force] [--retired]   (the review agent per harness; edited files stay; --retired: the old lane agent files; tiers: cheap, mid)
        oml doctor [--text] [--selftest]   (checks the setup and says what to fix)
        oml doctor --install [--text]   (fresh-install checks: .NET, oml on PATH, Service Studio, the studio add-on, Python for oml code, oml mcp, Copilot and Claude Code MCP config; one fix each; changes nothing)
        oml doctor --selftest --show   (the whole self-test report; runs by itself on a new Service Studio build)
        oml version
        Read a module:
        oml inspect <module.oml> [--own] [--only entities,structures,actions,screens,blocks,references,timers,roles,processes,rest,static,siteProperties,uiFlows,otherContent,content,images,scripts,resources,themes,locales,translations,folders] [--history] [--changed-since <yyyy-mm-dd>]
        oml inspect --in <folder> [--recursive] [--own] [--only ...]   (every .oml in the folder in one process: {modules:[{file,...}]}, a broken file gives an error entry)
        oml inspect <module.oml> --stats [--own]   (how many of each element kind)
        oml inspect --header <file.oml>...   (the module header without loading the model: name, version, upgrade level, key, hashes, signature, type)
        oml inspect --header --diff <a.oml> <b.oml>   (which header fields differ)
        oml describe <module.oml> <Element>... [--depth N] [--in <folder|file.oml>]... [--history] [--css|--js|--sql [--out <file>]]
        oml find <Name|Pat*> [module.oml]... [--in <folder|file.oml>]...  (which module has it; none given: the project's; callers: oml map uses)
        oml find <module.oml>... [--in <folder|file.oml>]... --text "<words>" [--top N]  (elements ranked by name, description, expressions, SQL, labels; several modules in one ranking)
        oml query <module.oml> "<ModelQL>" [--limit N] [--max-chars N] [--live] | --fields <Type>   (read-only model questions: "Root { Entities { Name } }"; Studio may be closed)
        oml tree <module.oml> <ElementName> [--depth N]   (object tree of one action, screen, entity, ...; at most 250 parts)
        oml flow <module.oml> <Action>   (one flow as a graph: nodes, their positions and what they do, connectors; callers: oml map uses)
        oml export <module.oml> <Element>...   (a screen, web block, email, server action or OnException action as JSON for tools; read with describe)
        The whole system:
        oml map build <project> [--in <folder|file.oap|file.oml>]... [--app <Name>]...   (the map of a project's modules: calls, APIs, entities, processes; rebuilds only changed files)
        oml map brief [--module <Name>] | overview | uses <element> | impact <element> | data <Entity> | api <Api.Method> | list [--project <name>]   (short answers from the map, without Service Studio; brief: the whole picture)
        oml map impact <element>... | --change <review.json|diff.json|names.txt> [--versions <file.json>]... [--html <file.html> [--force]] [--project <name>]   (the plain impact report for people: verdict, what to test, who is affected, what changed; --html: one offline page)
        oml map mock <Api.Method> | --api <Api> | --all [--personas <file.json>] [--out <folder>] [--project <name>]   (mock responses for a mock server such as Castlemock, chained by the map: one persona keeps its values across APIs)
        oml architecture [--in <folder|file.oml|file.oap>]... [--app <Name>]... [--layers <layers.json>] [--out <file.html>] [--json <file.json>] [--force]
        oml architecture --in <folder|file.oml|file.oap>... --publish-order [--changed <names file|folder>] [--app <Name>]... [--layers <layers.json>]   (JSON: the modules producers first, cycles; writes no file)
        Change a module:
        oml spec [<key>]   (reference for one spec key; no key lists them. Runs without Service Studio)
        oml spec --search "<words>" [--top N]   (ranked search of the spec keys and sections)
        oml spec check <spec.json> [--module <source.oml>]   (checks a spec's shape; with --module also its names, nothing saved; exit 1 on problems)
        oml spec schema [--out <file.json>] [--force]   (JSON Schema for spec files)
        oml spec model-types [<TypeName>...]   (members of model/plugin types on the installed build; no name lists the useful types)
        oml spec widget-types   (registered widget descriptors)
        oml spec expr "<text>"   (parse an expression: ok and its canonical form, or the parse error; exit 1 on invalid)
        oml apply <source.oml> <spec.json>... [<staged-out.oml>] [--describe A,B,...] [--describe-created] [--report <report.json>] [--user-approved]   (no staged path: in place, with autoApprove.install)
        oml apply --batch <index.json>   (many modules in one process: {items:[{source,spec,staged}]}; one combined summary; exit 1 if any item failed)
        oml tidy <module.oml> [<staged-out.oml>] [--flows <pattern>[,<pattern>...]]   (redraws whole flows, no spec file: apply with tidyFlows; no --flows: every flow; no staged path: in place)
        oml new <out.oml> [--name N] [--kind WebResponsive|Mobile|Service|ReactiveLibrary|...]
        oml new <out.oml> --template <name-or-exported.oml> [--name N]
        oml new <out.oml> --from-template <template.oml> [--name N] [--kind K]
        oml new --templates   (local template/sample modules and bundles)
        oml batch <steps.json> [--continue]   (several commands in one process, so Service Studio loads once; "-" reads the steps from stdin)
        oml migrate plan <old.oml> --name <NewModule> [--in <folder|file.oml>]... [--out <folder>] [--template <reactive.oml>] [--migrated <Old>=<New>]... [--copy-exposed]   (a Traditional Web module's move to Reactive: plan, specs for old and new module, screens translated or listed; changes no module)
        oml migrate status <old.oml> <new.oml> [--plan <folder>]   (by name: done, still to do, only in new, duplicates, screens by status)
        oml migrate check <old.oml> <new.oml>   (is the new module a correct copy: validation, action signatures, screen inputs and roles, block inputs, TODO stubs; exit 1 on a failed check)
        Quality:
        oml check [<module.oml>] [--in <folder|file.oml|file.oap>]... [--app <Name>]... [--layers <layers.json>] [--rules <oml-rules.json>] [--baseline <old-check.json>] [--out <report.html>] [--json <report.json>] [--fail-on high|medium|low] [--by-rule] [--all-rules]   (one entry per finding; --by-rule: grouped by rule, rules[f.rule] has title, fix, detail)
        oml check --init-rules [--out <oml-rules.json>]   (team rules file)
        oml check --diff <before.oml> <after.oml> [--rules <oml-rules.json>] [--by-rule]   (findings fixed and introduced per rule; exit 1 if one is introduced)
        oml validate <module.oml> [--warnings]
        oml review <before.oml> <after.oml> [--md <file.md>] [--out <file.html>] [--notes <file.md>] [--rules <oml-rules.json>]   (what changed, rule risks, new findings)
        oml review <before.oml> <after.oml> --prepare <folder> | --import <findings.json>   (blind logic review: a packet for a reviewer agent; its findings checked)
        oml skills [list]   (your skills: Markdown rules that override OutSystems best practices; oml doc <name> prints one)
        oml skills add <file.md> [--force]   (check a skill file (frontmatter, size, secrets) and install it for this user)
        oml skills remove <name>   (uninstall one skill; the source file stays)
        oml skills sync [<git-url|folder>]... [--force] [--dry-run] [--apply [--agent claude|copilot|vscode]] [--dir <project>]   (pull skills from shared repos or folders; lists hooks and MCP servers, --apply writes them for one agent tool)
        Service Studio:
        oml pull [Module] [--out file.oml]  (save the module open in Service Studio to a file; needs 11.55.93+)
        oml install <staged.oml> <target.oml> [--allow-existing-errors]
        oml install --batch <index.json> [--allow-existing-errors]   (items {staged,target}; checks all first, installs none if any is refused)
        oml publish <Module | file.oml> [--close]   (1-Click Publish through Service Studio)
        oml publish --in <folder> --order <order.json>   (publish many modules in that order; stops at the first failure)
        oml references <Module | file.oml>  (Refresh All references through Service Studio)
        oml studio   (Service Studio's MCP server and oml studio: reachable? open modules)
        oml studio tabs | focus | close <Module> | open <Module> [--environment <host>]   (module tabs; bring it forward; close a saved tab; open from the server)
        oml studio start | setup [--remove] | permit [--until <time> --environment <host> | --revoke]   (Service Studio with oml studio inside; a Start-menu shortcut; permit: the person lets their agent launch it on one environment, 24 h max)
        oml studio status   (oml studio inside Service Studio and the update canary: the build last seen, which oml studio tools are off and why; exit 1 when some are)
        oml studio apps [--filter <text>] | modules [--app <Name>] [--filter <text>] | versions <Module> | deps <App>   (the environment through oml studio, no login; lists take --limit N, --refresh)
        oml studio consumers <Module>[,<Module>...] [--element <Name>[,<Name>...] [--kind <Kind>]] | search "<text>" [--producer <Module>] [--kind <Kind>]   (modules that reference it, not uses: oml map uses; public elements)
        oml studio uses <Element>[,<Element>...] [--producer <Module>] [--kind <Kind>] [--project <name>] [--no-count]   (references and uses in one answer: modules that reference it with their usage counts, flows that call it from oml map, safeToDelete; without Service Studio the map half alone)
        oml studio layout <Module> [--flows <path>[,<path>...]]   (where every node and comment of the open module's logic flows sits, whole; no width or height in the model)
        oml studio api <App> | changes [--since <date>] [--app <Name>]   (what an application exposes, who uses it (consumedBy), what it uses (consumes), its live URL; what was published lately: module, version, who, when, commit message; exit 1 when a part has problems)
        oml studio pull <Module> [--version N|published|latest] --out <file.oml> | --app <Name>[,<Name>...] | --all [--no-prefix] --out <folder>   (folder: <App>/<Module>.oml, manifest; a rerun gets only changes)
        oml studio check <Module> [--keys <key>[,<key>...]] [--cached]   (Service Studio's own TrueChange messages of the module open in it, every one; exit 1 with errors or keys the open copy lacks, 2 when Studio could not verify)
        oml watch [--dir <project>] [--app <Name>[,<Name>...]] [--since <date>]   (one run, no scheduler: download what changed since the last run, review each changed module, new findings, broken references, change feed (--since moves only its start); report in .oml/watch; changes nothing)
        Test:
        oml test bdd <module.oml> <ServerAction>... --bdd <BDDFramework.oml> [--out <spec.json>] [--module-name <TestModule>] [--producer <path>]   (spec for BDD test screens in a separate test module)
        oml test scenarios <source.oml> <staged.oml> [--out <folder>]   (what to test after a change: BDD per changed public action, scenarios and a browser script per screen)
        oml test data module <producer.oml> --entity <Entity>:Create=<A>,Delete=<B>[,Get=..][,Update=..][,CreateOrUpdate=..]... [--name <Module>] [--out <spec.json>]   (dev-only test-data module through your wrapper actions)
        oml test data allow <dev host> | create <Entity> --values <json> [--run <id>] | update <Entity> <Id> --values <json> | check <Entity> <Id> [--expect <json>] [--absent] | cleanup [--run <id>] | status   (DEV test data, BDD style; cleanup removes exactly what the run created)
        oml browser page <url> [--headed] [--width N] [--height N] [--timeout <ms>] [--screenshot <file.png>] [--max-width N] [--style-conflicts <class prefix>] [--snapshot <file.json>] [--engine auto|cdp|uia] [--no-session]   (look at a running app: actions, inputs, tables, messages, layout, OutSystems calls and slow ones, errors, accessibility)
        oml browser run <script.json> [--save <new.json>] [--base-url <url>] [--headed] [--width N] [--height N] [--timeout <ms>] [--out <folder>] [--continue] [--engine auto|cdp|uia] [--no-session] [--strict-cache] [--retries N] [--trace on|off|retain-on-failure] [--junit <file>] [--update-snapshots]   (browser steps like a manual tester: open, click, fill, select, press, check, uncheck, upload, drag, wait, expect (not, soft, enabled, checked, attribute, screenshot...), handoff, raw, act; targets: a widget Name, text:, css:, or role:button[name="Save"], label:, placeholder:, testid:, shown:, xpath:, frame:#f >> ..., has:(..), or:(..); $unique:x is new each run; exit 1 a step failed, 3 an act step waits for you, 5 a --strict-cache miss)
        oml browser record <url> [--out <script.jsonc>] [--engine auto|cdp|uia] [--width N] [--height N]   (a browser script from what you click and type; close the window or press Ctrl+C to finish)
        oml browser start [--engine auto|cdp|uia] [--headed] [--width N] [--height N] [--attach [<port>]]   (keep one browser open: later browser commands skip the start and keep the login; --attach: a new tab in your own Chrome)
        oml browser look <url> <widget | text:<text> | css:<selector>> [--state hover|focus|active|focus-visible] [--theme dark|light] [--screenshot <file.png>] [--width N] [--no-session]   (one element: screen > blocks > widget, box, computed values, the CSS rule that wins each property, what hides or covers it)
        oml browser try <url> [--css <file.css>] [--html <target>=<file.html>] [--append <target>=<file.html>] [--js <file.js>] [--screenshot <file.png>] [--no-session]   (preview planned UI in the running page before building it; nothing is saved)
        oml browser sweep <url> [--widths 390,768,1366] [--out <folder>] [--no-session]   (the page at each width the project supports: overflow and its causes, layout findings, widgets shown or hidden per width)
        oml browser diff <before.json> <after.json | url>   (what changed between two snapshots (page --snapshot): widgets added, removed, moved, resized, restyled, new text)
        oml browser stop | accounts   (close the browser of oml browser start; the test accounts by role)
        oml browser raw <CDP method> [<params json>]   (any DevTools call on the session's page)
        oml browser do <action> <target> [<text>] | recorder [--full] | cache list|show|clear|save   (you do an act step: in the session, or in your own browser with the snippet; oml records it and replays it)
        Agents:
        oml code run [-f <program.py> | -] [--arg <name>=<value>]... [--detach] [--json]   (a Python program calls oml many times, in parallel, and returns only what it needs; exit 3: waits for approval)
        oml code get | wait | approve | reject | cancel <id> | doctor | init | prompt | instructions | serve | ...   (code mode; approve is for a person at a terminal)
        oml mcp   (MCP server on stdio: tools read, write, gated; Service Studio loads once)
        oml plugin export --out <dir> [--name oml] [--skills <dir>] [--agents <dir>] [--helper-models a,b,c] [--claude-model <alias>] [--marketplace <dir>] [--force]   (oml as a plugin for GitHub Copilot and Claude Code: one folder with both layouts, the skill, team rules, four read-only helper agents and extras; refuses to overwrite without --force)
        oml memory init [--module <file.oml> | --dir <folder>] [--force]   (create .oml/memory/memory.wal in the project root, the current folder; only init does)
        oml memory add "<one fact>" [--kind fact|decision|pref|trap|log|glossary|answer] [--module <Name>] [--elements A,B] [--why "<reason>"] [--tags a,b] [--supersedes <id>] [--conf 0-100] [--src <agent>] [--valid-from <date>] [--valid-until <date>]   (one record, 300 bytes at most)
        oml memory recall "<question>" [--module <Name>] [--kind K] [--top N] [--include-stale]   (the best records for a question; read only)
        oml memory list [--module <Name>] [--kind K] [--top N] [--all]   (newest first; --all adds replaced ones; read only)
        oml memory show <id>   (one record and its status; read only)
        oml memory history <id>   (what replaced what; read only)
        oml memory retract <id> --why "<reason>"   (mark a record no longer true)
        oml memory doctor [--module <file.oml>] [--file <usage.jsonl>]   (check the chain and index; with a module, that elements exist; repeated failures)
        oml memory handoff [--module <Name>] [--top N]   (a brief for the next agent; read only)
        oml memory traps [--command "<command>"] [--module <Name>] [--top N]   (live traps; --command: those it may hit; read only)
        oml memory pack "<question>" [--module <Name>] [--budget N] [--level L]   (the best records in a token budget, LOSSY: says what it leaves out)
        oml memory graph <Entity> [--depth 1-3]   (records sharing it)
        oml memory dream --prepare [<folder>] | --import <ops.json> | --status   (end-of-day tidy)
        oml context <Module> [--task "<words>"] [--budget N] [--dir <folder>] [--project <map>]   (a module's facts in a token budget; see Context)
        oml learn usage [--hours N] [--file <usage.jsonl>]   (the usage log per command: count, failures, median ms, top failures; --hours: oml vs agent time)
        oml learn report [--since <date>] [--file <usage.jsonl>]... [--check <report.json>]... [--md <file.md>]   (where agents fail and retry, from the local log and memory; changes nothing)
        oml learn propose [--maintainer [--repo <folder>]] [report options]   (proposals with evidence: trap records, a draft company skill, doc patches; nothing applied)
        oml learn show [<id>] | accept <id> | reject <id> [--why <text>] | history | undo <id>   (a person accepts; each accepted change can be undone)
        oml upskill collect [--dir <project folder>] [--match <name>,...] [--since <date>] [--file <usage.jsonl>]... [--examples N] [--top N|all] [--example-chars N|all] [--long-output <chars>] [--write | --out <folder>]   (what you typed to coding agents on this project (every harness on this machine) and oml's usage log: counts per costly pattern, redacted examples; --write saves the redacted prompts to .upskill/, --out to <folder>, replacing their prompts-*.txt; local, only when asked)
        oml afk plan [--dir <project>] [--module <M.oml>]... [--date <YYYY-MM-DD>] [--hours N | --since <date>] [--browser <file|folder>]... [--no-check] [--top N]   (the end of a session: what it touched and what the project says, ranked, into .afk/<date>/; changes no module)
        oml afk idea <id> --title "<text>" [--from <candidate>] [--status candidate|built|shrunk|dropped|not-built] [--kind K] [--size small|medium|large] [--person ..] [--sees ..] [--evidence ..] [--risk ..] [--reason ..] [--module <M.oml>] [--staged <file>] [--preview <png>] | --remove   (keep one idea; a staged file only inside the run folder)
        oml afk verify [<id>...] | note "<line>" [--section not-looked|decision|verified]   (review, check --diff and test scenarios of each built idea; a line for the report)
        oml afk report [--out <file.html> [--force]] [--open] | show | list [--date <run>]   (one HTML file; the run as JSON for the dashboard; the runs; install commands are shown, never run)
        Look things up:
        oml doc [<topic>[#section]]   (OutSystems rules for agents by topic; no topic lists them; no Service Studio needed)
        oml doc --search "<words>" [--top N] [--in <folder> | --library]   (ranked search of doc sections, spec keys, recipes, warnings, commands; --in: .md files, documents; --library: OutSystems 11 docs; docs.folders notes too)
        oml doc open "<note | [[Note#Heading]]>"   (a note of docs.folders, or one section of it; lists its [[links]])
        oml doc read <file> [--out <file.md> [--force]] [--assets <folder>] [--format <fmt>] [--anydoc-compat] [--hidden] [--formulas] [--no-front-matter] [--full]   (Office, OpenDocument, RTF, EPUB, PDF text, HTML, email, CSV, text as Markdown; --anydoc-compat: the 2.2.2 output)
        oml doc warning <id | title words>   (cause and fix of a validation message, such as NoErrorHandlingInFlow)
        oml doc recipes [<name>]   (list the recipes, or print one)
        oml doc warning --catalog [<prefix>]   (list the verification ids oml knows; a prefix narrows, such as Entity_)
        oml doc library [status]   (the local copy of the OutSystems 11 docs for doc --search --library: sources, commit, files)
        oml doc library fetch [--source product|support|howtos]... [--from <unzipped repository>]   (download or update the OutSystems 11 docs from GitHub, about 15 MB of Markdown)
        oml doc library update [--check] [--source product|support|howtos]...   (refetch only the changed sources; --check lists the changed pages, downloads nothing)
        Other files:
        oml app list <file.oap|file.osp>
        oml app extract <file.oap|file.osp> <outdir>
        oml app check <file.oap|file.osp> --producers <folder|package> [--deep]
        oml app pack <out.oap> --name <AppName> <module.oml|extension.xif>...
        oml extension inspect <file.xif>
        oml extension new <out.xif> --name <Name> [--spec <spec.json>]
        oml openapi <module.oml> [--api <RestServiceName>] [--out <file.json|folder>] [--server <url>]...
        oml translations export <module.oml> <file> [--format Excel|xlsx|ResX]
        oml font woff2 <input> [output.woff2] [--force]
        oml font batch <folder> [--out folder] [--force]
        oml image <input> [--to png|jpeg|webp|svg|ico] [--max-width N] [--max-height N] [--quality 1-100] [--out file] [--force] [--precision 0-10] [--strip-title] [--remove-ids] [--aggressive]   (convert, resize or optimize a raster image or SVG)
        oml image <logo.png> --to svg [--mode trace|embed] [--colors 1-32] [--tolerance 0.1-5] [--min-area N] [--alpha-threshold 1-255] [--transparent-bg]   (trace a logo or icon to vector paths)
        oml image <input> --to ico [--sizes 16,32,48]   (multi-size Windows icon or favicon; sizes 1-256)
        oml image batch <folder> [same options] [--out folder]
        For people:
        oml dashboard [--port N] [--no-open] [--module <file.oml>]   (local web dashboard for developers; reads only, on 127.0.0.1)
        oml dashboard --change <file.md> [--port N] [--no-open]   (an agent's change walkthrough: call stacks, flows, element links, review, comments)
        oml menu   (an interactive menu of everyday tasks, showing each command; agents never use it)
        oml menu explorer [--remove | --status]   (Explorer right-click entries for the current user: fonts, images, .oml files, folders)
        Output is compact JSON on stdout. Global --pretty includes empty fields and indents; --human prints the terminal view for people; --ask asks a person for a missing argument (oml create --ask, oml config set --ask). Exit 0 ok, 1 model/validation failure, 2 usage/environment, 4 oml crashed (a bug).
        --timings on a command that loads a module adds "timings": milliseconds per phase.
        --select <path> keeps part of any JSON output: a.b [n] [*] [?f=v] {a,b} keys length; --out <file> saves it whole and prints a summary
        """;

    // `oml`, `oml help` and `oml --help`: the overview, about 600 tokens. The areas of Text in its order, each with every
    // command word of its lines (tests/doc-check.ps1 and `oml commands --check` check it). `oml help --all` prints Text instead.
    public const string Overview = """
        Commands by area (OutSystems 11 modules; compact JSON out, --human for a readable view; oml menu for a menu):
        Project: create, config, project, hooks, agents, doctor, version (a folder ready to work in; what agents do, skip and ask; bring a project up to date with this oml; agent guards; specialist agent files; the setup and build check)
        Read a module: inspect, describe, find, query, tree, flow, export (what a module holds, its counts and header; one element; search; model questions; one flow; JSON for tools)
        The whole system: map, architecture (every app of a project: who calls what, API mocks chained by the map; module layers and publish order)
        Change a module: spec, apply, tidy, new, batch, migrate (spec keys, model types, expressions; edit by spec into a staged copy; tidy flows without a spec; new module, templates; one process; Traditional to Reactive)
        Quality: check, validate, review, skills (rules and findings; validation; a change before and after; your own skills)
        Service Studio: pull, install, publish, references, studio, watch (save to a file; install after checks; publish; refresh references; open modules; the environment through oml studio; what changed since the last run)
        Test: test, browser (BDD specs, what to test after a change, dev test data; look at, drive and replay a running app)
        Agents: code, mcp, plugin, memory, context, learn, upskill, afk (Python programs over many oml calls; an MCP server; oml as a Copilot and Claude Code plugin; project facts and traps; lessons and the usage log; costly patterns in your agent sessions; the end-of-session improvements run)
        Look things up: doc (OutSystems rules by topic, search; cause and fix of a warning; the OutSystems 11 docs)
        Other files: app, extension, openapi, translations, font, image (.oap and .osp packages; .xif extensions; OpenAPI; translations; woff2 fonts; images)
        For people: dashboard, menu (the local web dashboard and change walkthroughs; a menu of tasks; Explorer right-click entries)

        Usage of one command, with its options: oml <command> --help
        Every usage line, by area: oml help --all
        Output is compact JSON on stdout. Global --pretty includes empty fields and indents; --human prints the terminal view for people; --ask asks a person for a missing argument (oml create --ask, oml config set --ask). Exit 0 ok, 1 model/validation failure, 2 usage/environment, 4 oml crashed (a bug).
        --timings on a command that loads a module (apply, inspect, describe, validate, install, batch, ...) adds "timings": milliseconds per phase.
        --select <path> keeps only the fields you need of any JSON output, also in batch steps, oml mcp and oml code: oml find X A.oml --select "matches[*].{name,path}" (syntax: oml help --all); --out <file> saves the whole answer there and prints a summary (oml mcp does it above 32 KB)
        """;

    // Usage lines of commands that were merged into another one (the new form is in Text). Only `oml <old> --help` and
    // `oml help <old>` print them, so the old name keeps its exact help; help, search and docs show the new form.
    const string MergedText = """
        oml templates           (local template/sample modules and bundles)
        oml stats <module.oml> [--own]
        oml header <file.oml>...   (the module header without loading the model: name, version, upgrade level, key, hashes, signature, type)
        oml header --diff <a.oml> <b.oml>   (which header fields differ)
        oml expression "<text>"   (parse an expression: ok and its canonical form, or the parse error; exit 1 on invalid)
        oml mock <Api.Method> | --api <Api> | --all [--personas <file.json>] [--out <folder>] [--project <name>]   (mock responses for a mock server such as Castlemock, chained by the map: one persona keeps its values across APIs)
        oml outsystems-docs [status]   (the local copy of the OutSystems 11 docs for doc --search --library: sources, commit, files)
        oml outsystems-docs fetch [--source product|support|howtos]... [--from <unzipped repository>]   (download or update the OutSystems 11 docs from GitHub, about 15 MB of Markdown)
        oml outsystems-docs update [--check] [--source product|support|howtos]...   (fetch again only the sources OutSystems changed; --check lists the changed pages and downloads nothing)
        oml recipes [<name>]   (the spec recipes of skill/recipes: no name lists them; a name prints the recipe)
        oml explain-warning <id | title words>       (cause and fix of a validation message, such as NoErrorHandlingInFlow)
        oml explain-warning --catalog [<prefix>]      (list the verification ids oml knows; a prefix narrows, such as Entity_)
        oml model-types [<TypeName>...]   (members of model/plugin types on the installed build; no name lists the useful types)
        oml widget-types             (registered widget descriptors)
        oml selftest   (build check; also runs by itself on a Service Studio build not seen before)
        oml show-change <file.md> [--port N] [--no-open]   (an agent's change walkthrough: call stacks, flows, element links, review, comments)
        oml explorer-menu [--remove | --status]   (Explorer right-click entries for the current user: fonts, images, .oml files, folders)
        oml log summary [--hours N] [--file <usage.jsonl>]   (per command: count, failures, median ms, top failures; --hours: oml vs agent time)
        """;

    // Merged commands: the new form (the command, then subcommand words and flags) and the command that runs it. Normalize
    // turns the new form into that command, so the two run the same code and give the same output and exit code; the old
    // name stays a hidden alias. A flag of the form may stand anywhere after the command, a subcommand word comes first.
    public static readonly (string Form, string Runs)[] Merged =
    [
        ("inspect --header", "header"), ("inspect --stats", "stats"), ("doc library", "outsystems-docs"), ("doc warning", "explain-warning"), ("doc recipes", "recipes"),
        ("spec model-types", "model-types"), ("spec widget-types", "widget-types"), ("spec expr", "expression"), ("new --templates", "templates"),
        ("learn usage", "log summary"), ("menu explorer", "explorer-menu"), ("doctor --selftest --show", "selftest"),
        ("dashboard --change", "show-change"), ("map mock", "mock"),
    ];

    // The areas of Text in order, each with the command words of its lines.
    public static readonly (string Area, string[] Commands)[] Areas = ReadAreas();

    // An area heading of Text: "Read a module:".
    public static bool IsArea(string line) => line.Length > 1 && char.IsUpper(line[0]) && line.EndsWith(':') && !line.Contains("  ");

    static (string, string[])[] ReadAreas()
    {
        var areas = new List<(string Area, List<string> Commands)>();
        foreach (var line in Text.Split('\n').Select(l => l.TrimEnd('\r')))
        {
            if (IsArea(line)) areas.Add((line[..^1], []));
            else if (line.StartsWith("oml ", StringComparison.Ordinal) && areas.Count > 0 && line[4..].Split(' ')[0] is { Length: > 0 } word && !areas[^1].Commands.Contains(word))
                areas[^1].Commands.Add(word);
        }
        return areas.Select(a => (a.Area, a.Commands.ToArray())).ToArray();
    }

    // The area of a command word, or null.
    public static string? AreaOf(string command) => Areas.FirstOrDefault(a => a.Commands.Contains(command)).Area;

    // Old command names that still work, hidden: they are never in help, search or docs (one "Old names" note in
    // skill/reference/commands.md lists them). Normalize turns one into its new name once, at the start of argument
    // handling (the launcher, Cli.Run and the steps of `oml batch`), so everything after it sees the new name only.
    static readonly Dictionary<string, string> Aliases = new()
    {
        ["census"] = "stats",
        ["meta"] = "header",
        ["expr"] = "expression",
        ["api"] = "model-types",
        ["widgets"] = "widget-types",
        ["setup"] = "explorer-menu",
        ["run"] = "batch",
        ["evolve"] = "learn",
        ["library"] = "outsystems-docs",
        ["warn"] = "explain-warning",
        ["dif"] = "show-change",
        ["qa"] = "browser",
    };

    // The new name of a command word, or the word itself.
    public static string NewName(string command) => Aliases.TryGetValue(command, out var name) ? name : command;

    // The arguments with an old command name replaced: `test scaffold` -> `test bdd`; also the
    // command asked about in `oml help <command>`. A merged command's new form becomes the command that runs it
    // (`inspect a.oml --stats` -> `stats a.oml`); with --help it asks for the new form's lines (`help "inspect --stats"`).
    // A copy; the input is not changed.
    public static string[] Normalize(string[] args)
    {
        if (args.Length == 0) return args;
        var copy = (string[])args.Clone();
        var at = copy[0] == "help" && copy.Length > 1 ? 1 : 0;
        copy[at] = NewName(copy[at]);
        if (copy[0] == "test" && copy.Length > 1 && copy[1] == "scaffold") copy[1] = "bdd";
        return at == 0 ? HtmlOut(Merge(copy)) : copy;
    }

    // ---- Options agents guess: the same thing under another name, and the closest real option ----

    // Flags every command takes: the launcher and Cli.Run read them before the command sees its arguments.
    static readonly string[] GlobalOptions = ["--json", "--human", "--pretty", "--timings", "--ask", "--debug", "--help", "-h", "--no-profile", "--select"];

    // Words agents use for an option the command names otherwise; the first one the command has is offered.
    static readonly Dictionary<string, string[]> Synonyms = new(StringComparer.OrdinalIgnoreCase)
    {
        ["--html"] = ["--out"],
        ["--out"] = ["--html"],
        ["--output"] = ["--out", "--html"],
        ["-o"] = ["--out", "--html"],
        ["--file"] = ["--out", "--html"],
        ["--report"] = ["--out", "--html"],
        ["--to"] = ["--out"],
        ["--save"] = ["--out"],
        ["--module"] = ["--in", "--module"],
        ["--modules"] = ["--in", "--module"],
        ["--oml"] = ["--in", "--module"],
        ["--folder"] = ["--dir", "--in"],
        ["--directory"] = ["--dir", "--in"],
        ["--path"] = ["--in", "--dir"],
        ["--dir"] = ["--in"],
        ["--in"] = ["--dir"],
        ["--project"] = ["--dir"],
        ["--query"] = ["--text"],
        ["--search"] = ["--text"],
        ["--limit"] = ["--top"],
        // A count of items (query --limit, find --text --top), never --max-chars, a cap in characters.
        ["--max"] = ["--limit", "--top"],
        ["--count"] = ["--limit", "--top"],
        ["-n"] = ["--limit", "--top"],
        ["--severity"] = ["--fail-on"],
        ["--element"] = ["--only"],
        ["--recurse"] = ["--recursive"],
        ["-r"] = ["--recursive"],
    };

    // Options a parser takes that its usage lines leave out (another name, or a rare switch): never unknown.
    static readonly Dictionary<string, string[]> Unlisted = new(StringComparer.Ordinal)
    {
        ["find"] = ["--module"],
        ["describe"] = ["--check", "--all"],
    };

    // Words for the module where a command takes it as its first argument (describe, tree, flow, inspect, query).
    static readonly string[] ModuleWords = ["--module", "--modules", "--oml"];

    // The usage lines of a command that fit these arguments: the subcommand's lines when the second word is one.
    static List<string> LinesFor(string[] args)
    {
        if (args.Length == 0) return [];
        var lines = Lines(Text, args[0]);
        if (lines.Count == 0) lines = Lines(MergedText, args[0]);
        if (args.Length > 1 && !args[1].StartsWith('-'))
        {
            if (lines.Where(l => l.StartsWith($"oml {args[0]} {args[1]} ", StringComparison.Ordinal) || l == $"oml {args[0]} {args[1]}").ToList() is { Count: > 0 } sub) return sub;
            if (Alternative(lines, args[0], args[1]) is { } one) return [one];
        }
        return lines;
    }

    // Several subcommands on one line (`oml map brief [--module <Name>] | overview | uses <element> | ... | list
    // [--project <name>]   (...)`): the one asked for, with the options that close the line (they are for each of them).
    // map uses then has --project only, never brief's --module nor map build's --in.
    static string? Alternative(List<string> lines, string command, string sub)
    {
        var head = $"oml {command} ";
        foreach (var line in lines.Where(l => l.StartsWith(head, StringComparison.Ordinal)))
        {
            var body = line[head.Length..];
            if (body.IndexOf("   (", StringComparison.Ordinal) is var comment and >= 0) body = body[..comment];
            var parts = body.Split(" | ");
            if (parts.Length < 2) continue;
            var at = Array.FindIndex(parts, p => p == sub || p.StartsWith(sub + " ", StringComparison.Ordinal));
            if (at < 0) continue;
            var shared = at == parts.Length - 1 ? "" : string.Concat(System.Text.RegularExpressions.Regex.Matches(parts[^1], @"\[--[^\]]*\]").Select(m => " " + m.Value));
            return head + parts[at] + shared;
        }
        return null;
    }

    static List<string> OptionsIn(IEnumerable<string> lines) =>
        lines.SelectMany(l => System.Text.RegularExpressions.Regex.Matches(l, @"(?<![\w-])--[a-z][a-z0-9-]*").Select(m => m.Value)).Distinct().ToList();

    // The options the usage lines of a command name (with a subcommand given, that subcommand's lines only).
    public static List<string> OptionsOf(string[] args) => OptionsIn(LinesFor(args));

    // Does a usage line of this form (command first) name the option? Three words (`test data module`) pick their own lines.
    // A command with no usage line (a maintainer command) counts as naming it, so nothing takes the option from it.
    public static bool Names(string[] args, string option)
    {
        var lines = LinesFor(args);
        if (lines.Count == 0) return true;
        var words = args.TakeWhile(a => !a.StartsWith('-')).Take(3).ToArray();
        if (words.Length == 3 && lines.Where(l => l.StartsWith("oml " + string.Join(' ', words) + " ", StringComparison.Ordinal) || l == "oml " + string.Join(' ', words)).ToList() is { Count: > 0 } deep) lines = deep;
        return OptionsIn(lines).Contains(option);
    }

    // Every option any usage line of the command names: what is not unknown (a subcommand may take another's option).
    static List<string> KnownOptions(string[] args) => OptionsOf(args).Union(OptionsIn(Lines(Text, args.FirstOrDefault() ?? "")).Concat(OptionsIn(Lines(MergedText, args.FirstOrDefault() ?? ""))))
        .Concat(Unlisted.GetValueOrDefault(args.FirstOrDefault() ?? "", [])).Distinct().ToList();

    // --html where the command writes its HTML page with --out (check, architecture, review, server check, afk report),
    // or --out <file.html> where it writes it with --html (map impact): the same thing, so it is accepted as written.
    // Only when the fitting usage lines have the one and not the other, and the arguments do not have both.
    static string[] HtmlOut(string[] args)
    {
        var (from, to) = args.Contains("--html") ? ("--html", "--out") : args.Contains("--out") ? ("--out", "--html") : (null, null);
        if (from is null || args.Contains(to!) || args.Length < 2) return args;
        var lines = LinesFor(args);
        // Lines that hold every other option given: `check --init-rules --out <oml-rules.json>` is not the HTML report.
        var given = args.Where(a => a.StartsWith("--", StringComparison.Ordinal) && a != from && !GlobalOptions.Contains(a)).ToList();
        if (lines.Where(l => given.All(o => OptionsIn([l]).Contains(o))).ToList() is { Count: > 0 } fitting) lines = fitting;
        bool Html(string option) => lines.Any(l => System.Text.RegularExpressions.Regex.IsMatch(l, System.Text.RegularExpressions.Regex.Escape(option) + @" <[^>]*\.html>"));
        if (OptionsIn(lines).Contains(from) || !Html(to!)) return args;
        var at = Array.IndexOf(args, from);
        // --out given where --html is meant: only a value that is an .html file (map mock's --out is a folder).
        if (from == "--out" && !(at + 1 < args.Length && args[at + 1].EndsWith(".html", StringComparison.OrdinalIgnoreCase))) return args;
        var copy = (string[])args.Clone();
        copy[at] = to!;
        return copy;
    }

    // oml studio's verbs: those of oml's part inside Service Studio (run by StudioBridge) and those of Service Studio's own
    // server (tabs, focus, open, close: run here in Core). One list for both, so the unknown-verb answers agree.
    public static readonly string[] StudioVerbs = ["start", "setup", "permit", "status", "apps", "modules", "versions", "consumers", "uses", "search", "deps", "layout", "api", "changes", "check", "pull"];
    public static readonly string[] StudioCoreVerbs = ["tabs", "focus", "open", "close"];

    // The real option closest to one a command does not have: a known synonym it has first, then the nearest spelling.
    public static string? ClosestOption(string[] args, string option) => ClosestIn(OptionsOf(args), option);

    // The same among the options a parser knows itself (image, font, afk, learn, memory, upskill).
    public static string? ClosestIn(IEnumerable<string> known, string option)
    {
        // Never the option itself: it was refused, so offering it back would send the agent round in circles.
        var options = known.Distinct().Where(o => o != option).ToList();
        if (Synonyms.TryGetValue(option, out var same) && same.FirstOrDefault(s => s != option && options.Contains(s)) is { } synonym) return synonym;
        var typed = option.TrimStart('-').ToLowerInvariant();
        if (typed.Length == 0) return null;
        return options.Select(o => (o, word: o.TrimStart('-'))).Select(x => (x.o, d: Distance(typed, x.word), prefix: typed.Length >= 3 && (x.word.StartsWith(typed, StringComparison.Ordinal) || typed.StartsWith(x.word, StringComparison.Ordinal))))
            .Where(x => x.d <= Math.Max(1, typed.Length / 3) || x.prefix).OrderBy(x => x.d).ThenBy(x => x.o, StringComparer.Ordinal).Select(x => x.o).FirstOrDefault();
    }

    // The first argument that looks like an option and is not one of the command's (nor a global flag), or null.
    // A value after an option of the command is skipped (find --text "--x" searches for --x).
    public static string? UnknownOptionIn(string[] args)
    {
        if (args.Length == 0 || LinesFor(args).Count == 0) return null;   // a command with no usage line: nothing to compare with
        var options = KnownOptions(args);
        for (var i = 1; i < args.Length; i++)
        {
            var a = args[i];
            if (!a.StartsWith('-') || a.Length < 2 || double.TryParse(a, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _)) continue;
            if (GlobalOptions.Contains(a)) continue;
            if (options.Contains(a)) { if (i + 1 < args.Length && !args[i + 1].StartsWith("--", StringComparison.Ordinal)) i++; continue; }
            return a;
        }
        return null;
    }

    // The answer to an option a command does not have: the closest real one and the usage lines that hold it, whole.
    // command: how the command is named in the message (args[0], or "doc read").
    // form: the usage lines of the form the parser reads (find's name form, not find --text), when one command has several.
    public static string UnknownOption(string[] args, string option, string? command = null, Func<string, bool>? form = null)
    {
        command ??= args.FirstOrDefault() ?? "";
        var all = LinesFor(args);
        var lines = form is null ? all : all.Where(form).ToList() is { Count: > 0 } fitting ? fitting : all;
        var options = OptionsIn(lines);
        string Usage(IEnumerable<string> shown) => string.Join(Environment.NewLine, shown) is { Length: > 0 } u ? " Usage: " + u : "";
        // The module as an option where it is the first argument: the call in the right order (describe --in is not it).
        if (ModuleWords.Contains(option) && !options.Contains(option) && lines.Count > 0
            && lines.All(l => l.StartsWith($"oml {command} <module.oml>", StringComparison.Ordinal)))
        {
            var at = Array.IndexOf(args, option);
            var value = at >= 0 && at + 1 < args.Length && !args[at + 1].StartsWith("--", StringComparison.Ordinal) ? args[at + 1] : null;
            var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;
            var rest = args.Select((a, i) => (a, i)).Where(x => x.i >= words && x.i != at && !(value is not null && x.i == at + 1)).Select(x => QuoteArg(x.a));
            var call = value is null ? "" : $": oml {command} {QuoteArg(value)}{string.Concat(rest.Select(r => " " + r))}";
            return $"oml {command} takes the module as its first argument, not {option}{call}.{Usage(lines)}";
        }
        // An option this form has with a value (or takes unlisted), refused all the same and nothing after it: the value
        // is missing.
        var at2 = Array.IndexOf(args, option);
        var bare = at2 < 0 || at2 + 1 >= args.Length || args[at2 + 1].StartsWith("--", StringComparison.Ordinal);
        var holding2 = lines.Where(l => OptionsIn([l]).Contains(option)).ToList();
        var takesValue = Unlisted.GetValueOrDefault(args.FirstOrDefault() ?? "", []).Contains(option)
            || holding2.Any(l => System.Text.RegularExpressions.Regex.IsMatch(l, System.Text.RegularExpressions.Regex.Escape(option) + @" [<A-Za-z0-9""]"));
        if (bare && takesValue) return $"{option} for oml {command} needs a value after it.{Usage(holding2.Count > 0 ? holding2 : lines)}";
        // An option of the command refused here (find --top is for find --text, doctor --show goes with --selftest): the
        // lines that hold it, never the option itself as the fix.
        if (options.Contains(option) || OptionsIn(all).Contains(option))
            return $"Unknown option {option} for oml {command} here: it goes with another form.{Usage(all.Where(l => OptionsIn([l]).Contains(option)))}";
        var closest = ClosestIn(options, option);
        if (closest is not null && lines.Where(l => OptionsIn([l]).Contains(closest)).ToList() is { Count: > 0 } holding) lines = holding;
        if (closest is null && options.Count == 0) return $"Unknown option {option}: oml {command} takes no option.{Usage(lines)}";
        return closest is not null
            ? $"Unknown option {option} for oml {command}. Did you mean {closest}?{Usage(lines)}"
            : $"Unknown option {option} for oml {command}. Its options: {string.Join(", ", options)}.{Usage(lines)}";
    }

    static string QuoteArg(string s) => s.Contains(' ') ? "\"" + s + "\"" : s;

    // The usage-line answer for a command the launcher runs: "map impact", "doc read", "watch".
    public static string UnknownOption(string command, string option) => UnknownOption(command.Split(' ', StringSplitOptions.RemoveEmptyEntries), option, command);

    // " Did you mean --x?" for a message that keeps its own wording (an unknown or incomplete option), or "".
    public static string DidYouMean(string command, string option) =>
        !OptionsOf(command.Split(' ', StringSplitOptions.RemoveEmptyEntries)).Contains(option) && ClosestOption(command.Split(' ', StringSplitOptions.RemoveEmptyEntries), option) is { } closest
            ? $" Did you mean {closest}?" : "";

    // The answer for a parser that knows its options: the closest one, else all of them, whole.
    public static string UnknownOptionAmong(IEnumerable<string> known, string option)
    {
        var options = known.Distinct().Order(StringComparer.Ordinal).ToList();
        return ClosestIn(options, option) is { } closest
            ? $"Unknown option {option}. Did you mean {closest}?"
            : $"Unknown option {option}. Its options: {string.Join(", ", options)}.";
    }

    // Edit distance for close names: insertions, deletions, changes and two neighbours swapped (agnet for agent) count 1.
    public static int Distance(string a, string b)
    {
        var d = new int[a.Length + 1, b.Length + 1];
        for (var i = 0; i <= a.Length; i++) d[i, 0] = i;
        for (var j = 0; j <= b.Length; j++) d[0, j] = j;
        for (var i = 1; i <= a.Length; i++)
            for (var j = 1; j <= b.Length; j++)
            {
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1), d[i - 1, j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
                if (i > 1 && j > 1 && a[i - 1] == b[j - 2] && a[i - 2] == b[j - 1]) d[i, j] = Math.Min(d[i, j], d[i - 2, j - 2] + 1);
            }
        return d[a.Length, b.Length];
    }

    static string[] Merge(string[] a)
    {
        foreach (var (form, runs) in Merged)
        {
            var words = form.Split(' ');
            if (a[0] != words[0] || a.Length < 2) continue;
            var rest = a.Skip(1).ToList();
            var fits = true;
            foreach (var word in words.Skip(1))
            {
                if (word.StartsWith("--", StringComparison.Ordinal) ? !rest.Remove(word) : rest.Count == 0 || rest[0] != word) { fits = false; break; }
                if (!word.StartsWith("--", StringComparison.Ordinal)) rest.RemoveAt(0);
            }
            // `oml doc warning` alone is the warnings topic (prefix of `warnings`), as before; an id or option follows the new form.
            if (!fits || form == "doc warning" && rest.Count == 0) continue;
            if (rest.Contains("--help") || rest.Contains("-h")) return ["help", form];
            return [.. runs.Split(' '), .. rest];
        }
        return a;
    }

    // The help request: no arguments, or help, --help or -h first. Such a request prints Overview, or Text with --all.
    public static bool IsHelp(string[] args) => args.Length == 0 || args[0] is "help" or "--help" or "-h";
    // `oml <command> ... --help` or `-h` anywhere: the usage of the command, nothing run (Core's Cli.Run, the launcher's Help entries).
    public static bool AsksHelp(IEnumerable<string> args) => args.Contains("--help") || args.Contains("-h");
    // `oml help <command>` is the same as `oml <command> --help`, and `oml help map impact` (or "map impact") the same as
    // `oml map impact --help`: only that subcommand's lines.
    public static string HelpText(string[] args) =>
        args.Contains("--all") ? Text
        : args.Length > 1 && args[0] == "help" && !args[1].StartsWith('-')
            ? ForLine(For(args[1]), [.. args[1].Split(' ', StringSplitOptions.RemoveEmptyEntries), .. args.Skip(2)])
        : Overview;

    // `oml <command> --help`: only that command's usage lines; the whole usage when the command has none. A merged
    // command's old name gets its old lines; a new form ("inspect --stats", "doc library") the lines that hold all its words.
    public static string For(string? command)
    {
        if (command is null or "help" or "--help" or "-h") return Text;
        var lines = Lines(Text, command);
        if (lines.Count == 0) lines = Lines(MergedText, command);
        return lines.Count > 0 ? string.Join(Environment.NewLine, lines) : Text;
    }

    // `oml <command> <subcommand> ... --help`: only the lines of that subcommand (`oml map impact --help` prints the
    // `oml map impact` line) when the usage has lines for it; otherwise the usage of the command whole, as bare
    // `oml <command> --help` prints it. args: the command line, command first.
    public static string ForLine(string usage, IReadOnlyList<string> args)
    {
        if (args.Count < 2 || args[1].Length == 0 || args[1][0] is < 'a' or > 'z' || !args[1].All(c => c is (>= 'a' and <= 'z') or '-')) return usage;
        var head = "oml " + args[0] + " " + args[1];
        var lines = usage.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l == head || l.StartsWith(head + " ", StringComparison.Ordinal)).ToList();
        return lines.Count > 0 ? string.Join(Environment.NewLine, lines) : usage;
    }

    static List<string> Lines(string text, string command)
    {
        var words = command.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l == "oml " + command || l.StartsWith("oml " + command + " ", StringComparison.Ordinal)
            || words.Length > 1 && l.StartsWith("oml " + words[0] + " ", StringComparison.Ordinal) && words.Skip(1).All(UsageWords(l).Contains)).ToList();
    }

    // The words of a usage line before its description in parentheses.
    static List<string> UsageWords(string line) => line[4..].Split(' ', StringSplitOptions.RemoveEmptyEntries).TakeWhile(w => !w.StartsWith('(')).ToList();

    // The new form a usage line of Text shows ("inspect --stats" for `oml inspect <module.oml> --stats`), or null.
    public static string? FormOf(string line)
    {
        if (!line.StartsWith("oml ", StringComparison.Ordinal)) return null;
        var words = UsageWords(line);
        foreach (var (form, _) in Merged)
        {
            var parts = form.Split(' ');
            if (words.Count > 0 && words[0] == parts[0] && parts.Skip(1).All(p => p.StartsWith("--", StringComparison.Ordinal) ? words.Contains(p) : words.Count > 1 && words[1] == p)) return form;
        }
        return null;
    }

    // A command name as an older usage log wrote it ("lt status", "test scaffold", "census"): the new name.
    public static string NewLogName(string cmd)
    {
        if (cmd == "test scaffold") return "test bdd";
        var space = cmd.IndexOf(' ');
        return space < 0 ? NewName(cmd) : NewName(cmd[..space]) + cmd[space..];
    }
}
