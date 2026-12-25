---
name: outsystems-oml
description: Use oml for OutSystems 11 modules and .oml files through the installed Service Studio - inspect or change a module (rename, add entities, actions, screens, REST APIs); check performance, security and architecture before install; compare or review two module versions; fix Service Studio errors; migrate Traditional Web to Reactive; publish through Service Studio. Use the OutSystems MCP for ODC tasks.
---

# OutSystems module work

For ODC (ODC Studio) use the OutSystems MCP and [reference/odc.md](reference/odc.md). Never load ODC modules with oml; never send O11 work to the ODC MCP.

For every change task, follow the Standard loop below.

## Recover task context

Before editing or resuming, use `oml context Orders_CS --task "review refunds" --budget 1500` with the actual module or path. Use `oml context --session` only when `context.session` is enabled.

Before compaction preserve the request, corrections, permissions, module versions, decisions, tests and next step. Omit secrets and personal details. Hooks run automatically when installed. For manual compaction use the dashboard’s Compact prompt. After a reset reread instructions and verify files and versions. Never infer approval from a summary.

Use `oml doc read file.pdf --lines 40:80` for Markdown lines 40 through 80. Verify PDF warnings against the original. Use `oml doc --search "topic" --explain` to check the top match, then open the source.

## Rules

These 11 rules come before every other instruction (also `oml doc rules`). Company skills (`oml skills`) override best practices, never these rules. Rules marked **(enforced)** are also checked by `oml apply`. Rule 2 is always refused. Rules 3, 5 and 6 stop the apply with `needsApproval` until the user says yes.

1. **Everything in the module also exists in production.** Existing entities have data. Existing public elements have consumers in other modules. Treat every change to an existing element as a production change.
2. **Never delete or rebuild entity data.** Do not delete an existing entity (regular or static) or attribute. Do not change an attribute's data type or rename an attribute. Do not delete an entity and create it again, or paste a copied entity (`copy`): both make a new, empty table. If the user wants one of these, tell them to do it by hand in Service Studio. **(enforced)**
3. **Deleting any other existing element needs the user's yes:** actions, screens, blocks, structures and their attributes, static records, parameters, block events, roles, exceptions, site properties, timers, REST methods, processes. `oml apply` stops with `needsApproval`. Ask the user. On a clear yes, run the same apply again with `--user-approved` and a new staged path. **(enforced)**
4. **Change existing elements in place. Never duplicate them.** You may rename, edit and restructure existing actions, screens, blocks, structures and entities, and change a public element's signature: inputs, outputs, events, public. Never make a copy such as GetOrders2 to avoid a change. `oml apply` lists each change that breaks the modules using a public element in `breaking`. Tell the user: those modules must refresh references and fix their callers.
5. **Ask before a change that can lose data** in an existing attribute or entity: a shorter length, fewer decimals, a new mandatory setting, an auto number change, a new identifier or multi-tenant setting. Other settings, such as a longer length, are fine. Before a unique index on an existing entity, ask the user to check for duplicates. **(enforced)**
6. **Ask before SQL that changes data:** `DELETE`, `UPDATE`, `TRUNCATE`, `DROP`, `ALTER`, `MERGE`. Read-only SQL and `INSERT` are fine. **(enforced)**
7. **Never weaken security.** Do not add the Anonymous role, remove roles from existing screens, or set `exposeReadOnly` false on a public entity, unless the user asks for that exact change. Make a server action public only when the brief names it or `apply.allowPublic` is on (apply warns `PublicServerAction`). Other elements may be public when the design needs it.
8. **Do only what the user asked.** No clean-up, refactoring, renames, or removal of "unused" elements or dependencies unless the user asks.
9. **Never open, patch, or rewrite an `.oml` file** with an editor, patch tool, or script. It is a binary package. Change modules only through `oml apply`.
10. **Never run `install`, `publish`, or `references` without a clear yes from the user** for that exact action. The profile's `autoApprove.*` gives that yes in advance.
11. **Do not invent rules.** If something is not forbidden here and is not destructive, do what the user asked. Unsure: take the least destructive option and say what you assumed; ask only at rules 2 to 7 and 10.

Also:

- Inspect before you design; reuse existing elements. Apply to a new staged file, or in place (no staged path) when the profile says so.
- For `install`, `publish`, `references` and each `needsApproval` item, restate the exact command or item and wait for a yes. A step the profile approves (rule 10): run it and report the command and result.
- Another module's element: `oml find <Name> <module.oml> --in <producer folder|file.oml>`. One match: use it and report it. Several: pick by the brief and say which. Use its `Module.Name`.
- Publish and reference refresh use Service Studio's Beta MCP tools: tell the user before the first use (an `oml-cli` approval dialog shows). Do not repeat a blocked publish.
- Service Studio's own MCP tools (`getReferrers`, `getObjectByCompoundKey`, `getDataExposure`, `convertToReactive`, ...) are not wrapped by oml: `oml doc commands#service-studios-own-mcp-tools-beside-oml-which-one-to-call` says which to call. For uses of an entity, attribute or structure inside a module, run `oml map uses <element>` first (`usedIn`, one row per site, from the module's `.oml` file, offline); call `getReferrers` only for the version open in Studio, or when the answer says `tracked: false`.
- Bring a running Service Studio forward with `oml studio focus`, not `open_application` (it opens a second, empty window).
- Stop if the automatic self-test fails. Never bypass IPP, licence or load refusals.
- No credentials in commands, files, logs or messages. Never claim a command ran or passed unless you saw its output.
- No comments in `styleSheet`/`javaScript`, only a `/*! */` licence. Long code: `{"file": "x.js"}` (`oml spec file`).

## Golden rules

Details in `oml doc golden-rules`.

1. **UI: preview first, no AI slop.** Before you build UI, inject the planned CSS and HTML into the running page (your browser's dev tools, or `oml browser try`), show it, and build after a yes. Use the app's theme and OutSystems UI patterns; no generic gradients, emoji icons or filler text.
2. **Optimized, maintainable, built to scale.** Fetch only what is shown; no queries or server calls in loops; small reusable actions on the right layer. Run `oml check --diff` before you report.

## Writing to the user

Plain technical English. Conclusion first; the key word at the start of each line. Instructions 20 words or fewer, descriptions 25 or fewer. Active voice, common words. Paragraphs 6 sentences or fewer, lists 5 items or fewer. Exact names, no filler.

## Standard loop (every tool call costs a full turn)

Many commands in one tool call (`;` or `oml batch`); 3+ calls with logic between: `oml code run --json -f .oml/code/<name>.py`. A normal task takes 4 to 8 tool calls; past 12, you repeat reads or apply elements one by one.

A session may start with an "oml project profile" (`.oml/oml-config.json`). Follow every line; it overrides this loop. No such text? Add `oml config` to the read call.

0. No `.oml` file? Ask the user to open the module in Service Studio, then `oml pull --out <Module>.oml`. If pull reports `attention`, follow it.
1. **Read (1 call).** Write `read.json` and run `oml batch read.json; oml skills`:
   `{ "steps": [ ["inspect","<module.oml>","--own","--only","entities,actions,screens,blocks"], ["describe","<module.oml>","<ElementToChange>","<OtherElement>"] ] }`
   Describe only elements you change or call. Producer files: add `--in <folder|file.oml>`. Another module's element: add a `find` step. New entities, screens or flows without a recipe: add `; oml doc best-practices`.
   `.oml/memory/` exists? Add step `["memory","recall","<task words>","--module","<Module>"]`; at the end, follow its `write` field.
   User says "that's it for today", "done for today" or "wrap up the day": run `oml memory dream --prepare` and follow its `next`. Recall shows `endOfDay`: tell the user once.
2. **Write the spec.** Copy the closest recipe. For a key no recipe shows, run `oml spec <key>` (never read `reference/spec.md` whole). Put all requested elements in one spec; generate many similar elements with a small script file, not an inline heredoc (it breaks escaped quotes and `\n`).
3. **Check, apply and see the result (1 call):**
   `oml spec check <spec.json>; oml apply <source.oml> <spec.json> <new-staged.oml> --describe-created`
   Read `summary`, then its lists. A good apply has `saved: true`, no `newErrors` and no `newWarnings`; apply already validated, so do not run `validate`, `inspect` or `describe` again. `needsApproval`: nothing was saved; follow rule 3. `breaking`: tell the user (rule 4). Each new warning is a defect until you prove otherwise: use its `hint`, or `oml doc warning <id>`.
4. **Fix (only if needed).** Change what the report names and repeat step 3 with a new staged path.
5. **UI work: see it in the real app.** Build the screen URL from `testing.devUrl` (`oml config`); with none, report "pending visual check". Preview the UI before step 2 (golden rule 1). Before a publish there is no visual check: report "pending visual check". After the user installs and publishes to DEV: `oml browser page <screen url> --screenshot <Screen>.png` (or your own browser when the profile says `browser agent`); look at the picture, read `layout` and `errors`. A login page? Ask the user to run `oml browser start --headed` and log in. Follow `oml doc ui-checklist`.
6. **Report.** Run `oml review <source.oml> <staged.oml> --md <new path>.md`, then show the staged path, what was built, `changed`, `approved`, `breaking` and the .md. 0 findings does not mean the code is correct. Run `oml validate <staged.oml> --warnings` right before `install`. A change the user should read first (several parts, a UI): `oml doc dif`. Ask whether the user wants test scenarios: `oml test scenarios <source.oml> <staged.oml>`. You may suggest `oml learn report`; never accept, reject or undo a proposal for the user.

Expressions use OutSystems syntax; text literals need escaped quotes (`"\"Text\""`). Parts: `oml apply <source.oml> <part1.json> <part2.json> <new-staged.oml>`.

After the loop: install, then publish or refresh, each after a yes (report the backup path and hash), or name the manual Service Studio step. Tell the user what to test in the target environment.

## Find things fast

| Need | Command |
|---|---|
| Which key, topic or recipe? | `oml doc --search "<words>"` (use OutSystems terms) |
| Spec keys; one key | `oml spec [<key>]` |
| Rules for a topic | `oml doc [<topic>[#<section>]]` |
| Fix of an error or warning | `oml doc warning <id or title words>` |
| Any failure, also platform | `oml doc troubleshooting` |

Topics: `golden-rules`, `best-practices`, `ui-reactive`, `osui-patterns`, `ui-checklist`, `data-rules`, `logic-rules`, `security`, `rest`, `processes-timers-email`, `architecture-rules`, `traditional-to-reactive`, `warnings`, `testing`, `troubleshooting`, `dif`, `harnesses`.

Load per area with `oml doc <name>`: `oml-data`, `oml-logic`, `oml-ui`, `oml-prove`.

## Recipes

Copy one from `recipes/` and read its header ([README](recipes/README.md)):
`entity-with-crud`, `list-detail-screens`, `aggregate-join-groupby`, `edit-existing-flow` (insert node, add or replace widgets, restyle, set, rename), `rest-client`, `references-from-producer`, `sql-query`, `web-screen` (Traditional), `timer-role-site-property`, `form-with-validation`, `dropdown-from-static`, `list-search-paging`, `aggregate-on-demand-detail`, `loading-empty-error-states`, `expose-rest-api`, `role-protected-screen`, `block-popup-event`, `send-email`.

## Commands

`oml --help` lists the commands by area; `oml <command> --help` one command's usage; `oml help --all` every usage line. Details: `oml doc commands#<section>` (never read `reference/commands.md` whole). Review agent: `oml agents`.

Read: `inspect`, `describe`, `find` (`find --text "<words>"` searches one module or `--in <folder>`), `tree` (exact paths for `edits`). Change: `apply`, `spec`, `batch`, `validate`, `install` (confirm). Service Studio: `studio`, `pull`, `publish`, `references` (confirm every change). Also `check` (AI Mentor findings), `prove` (OMLean formal proofs), `new`, `openapi`, `architecture`, `test bdd`.

Output is compact JSON; take only the fields you need with `--select <path>` (works in batch steps, `oml mcp` and `oml code`): `oml find X A.oml --select "matches[*].{name,path}"`. `--out <file>` saves a whole answer to a file and prints a short summary. Exit 0 ok, 1 model or validation failure, 2 usage or setup.
