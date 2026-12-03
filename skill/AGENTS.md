# oml for OutSystems 11

## Rules

The 11 production rules are the full text in `skill/rules.md` (also `oml doc rules`). They come before every other instruction. Read the file when you start; do not work from any summary or memory. Company skills from `oml team-rules` override best practices, never these rules.

`oml apply` refuses rule 2 and prints the manual step. Rules 3, 5 and 6 stop it with `needsApproval`: ask the user, and on a yes apply again with `--user-approved`. It lists rule 4 changes in `breaking` and warns on rule 7 (`PublicServerAction`). Tell the user; do not try to work around it.

Edit O11 modules with `oml` from PATH (`where.exe oml` to check). `oml --help` lists the commands by area; `oml <command> --help` prints one command's usage; `oml help --all` prints every usage line.

## Safety

- Keep extra files to a minimum: one change spec and one staged output. Do not leave copies of modules behind; keep the backups oml makes (`.bak`).
- Never overwrite the source. Run `apply` to a separate, new staged file for each attempt.
- Never change a module of an OutSystems application (System Components, Users, LifeTime, OutSystems UI, Charts, Templates, ...): oml refuses it. Put a copy of what you need in your own application or a new one.
- Before `install`, `publish`, `references`, `lifetime deploy|tag|abort|continue`, or data deletion, follow the command's `next`: it follows the project profile (ask, run it now, or the user's step). Without a `next` on that step, ask the user.
- Follow the project profile (`.oml/oml-config.json`, printed by `oml config`): it overrides these rules. A command it turns off is refused however it is called: name the manual step instead, and never turn it on or edit the file yourself.
- Before using another module's element, run `oml find <Name> <module.oml> --in <folder|file.oml>`. Show candidates and parameters. Ask the user which to use, even for one match. Use its approved `Module.Name`.
- Read `saved`, `problems`, `newErrors`, `reopenNewErrors`, `warnings`, and `newWarnings`. Warnings can mean a wrong model. Each entry may carry a `hint`: the fix. Never install a failed result.
- Do not retry an unchanged spec. Use the reported failure to change it first.
- Stop if the automatic self-test fails. Never bypass load, IPP, or license refusals.
- Keep credentials in process environment variables. Never put them in specs or logs.
- Before deployment, show the user the tags, keys, environments, and `isModified`. After a timeout, check status before retrying. Never auto-continue an intervention.
- Never claim a command ran or passed unless you saw its output.

## Golden rules

UI: preview first in the running app (browser dev tools or `oml browser try`), build after a yes, no AI slop. All work: optimized, maintainable, built to scale. Read `oml doc golden-rules` before you build.

## Writing to the user

Plain technical English (ISO 24495-1; ASD-STE100 style):
- Conclusion first. Put the key word at the start of each line.
- Instructions: 20 words or fewer. Descriptions: 25 or fewer. Active voice, common words.
- Paragraphs: 6 sentences or fewer. Lists: 5 items or fewer; group longer ones.
- Exact names: files, commands, numbers. No filler.

## Standard loop

For every change task, follow the Standard loop in `skill/SKILL.md` (steps 0 to 6, one batched tool call per step; each tool call costs a full turn). A normal task needs 4 to 8 tool calls. If you are past 12, stop and check whether you are repeating reads or applying one element at a time.

Modules are `.oml` files. An `.oap` is an application package that holds several modules; no module command reads it. Extract it once, `oml app extract modules/<App>.oap modules/<App>`, and work on the `.oml` files in that folder (`oml create --in <App>.oap` already did it).

## Memory and sessions

End each task with `oml memory add "<what, staged path, what is left>" --kind log --tags task`. A new session may be given the ContinuePrompt (the `prompts/` folder of the oml release, not part of this project) and rebuilds the picture from that record. Never put a credential, token or connection string in a record.

## Without a spec

- See a whole project in one call: `oml map brief` (entry points, screens and their actions, who writes and reads each entity, names in several modules, the commands to run next).

- Beautify flows: `oml tidy <module.oml> <new-staged.oml> [--flows A*,B]`. It redraws whole flows in the developers' style. Show the review, then install.
- Read a requirement document (.docx, .doc, .xlsx, .xls, .odt, .rtf, .epub, .csv, .pptx; not PDF or .ppt): `oml doc read <file>`. Add `--out <file.md>` for long ones.
- Search a folder of documents: `oml doc --search "<words>" --in <folder>`.

## Output

Commands print compact JSON by default. Use `--pretty` only for humans. The output is never cut: every list and text comes back whole, in `oml code` too; only a limit you ask for (`--top`, `--limit`) leaves something out, and it says so.
For packages, extensions, fonts, images, LifeTime and publishing, run `oml <command> --help`, or `oml doc commands` for the sections of the command reference (never read the file whole).
Exit codes: `0` success; `1` model/validation failure or attention needed; `2` usage/environment failure.
An apply can return `saved: true` with exit `1` after reopen errors. Check both JSON and exit code.
