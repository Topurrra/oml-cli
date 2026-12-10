# oml for OutSystems 11

## Rules

The 11 production rules are in `skill/SKILL.md` (full text also in `skill/rules.md` and `oml doc rules`). They come before every other instruction. Company skills from `oml skills` override best practices, never these rules.

`oml apply` stops you at rules 2, 3, 5 and 6 and prints the next step. It lists rule 4 changes in `breaking` and warns on rule 7 (`PublicServerAction`): remove `public` from the spec, or run `oml config set apply.allowPublic on`.

Edit O11 modules with `oml` from PATH. `oml --help` lists the commands by area; `oml <command> --help` prints one usage; `oml help --all` prints every usage line.

## Safety

- One change spec and one staged output per attempt; keep the `.bak` backups oml makes. Never overwrite the source: apply to a new staged file each time.
- Modules of OutSystems applications (System Components, Users, LifeTime, OutSystems UI, Charts, Templates, ...) are read only: oml refuses them. Put a copy of what you need in your own application.
- Before `install`, `publish`, `references` or data deletion, follow the command's `next`; it follows the project profile. Without a `next`, ask the user.
- The project profile (`.oml/oml-config.json`, printed by `oml config`) overrides these rules. A command it turns off is refused however it is called: name the manual step; never turn it on or edit the file yourself.
- Before using another module's element, run `oml find <Name> <module.oml> --in <folder|file.oml>`. One match: use it and report it. Several: pick by the brief and say which. Use its `Module.Name`.
- Read `saved`, `problems`, `newErrors`, `reopenNewErrors`, `warnings` and `newWarnings`; a `hint` is the fix. Never install a failed result. Never retry an unchanged spec.
- Stop if the automatic self-test fails. Never bypass load, IPP or licence refusals.
- Keep credentials in process environment variables, out of specs and logs.
- Never claim a command ran or passed unless you saw its output.

## Golden rules

UI: preview first in the running app (`oml browser try`), build after a yes, no AI slop. All work: optimized, maintainable, built to scale. Details: `oml doc golden-rules`.

## Writing to the user

Plain technical English. Conclusion first; the key word at the start of each line. Instructions 20 words or fewer, descriptions 25 or fewer. Active voice, common words. Paragraphs 6 sentences or fewer, lists 5 items or fewer. Exact names, no filler.

## Standard loop

For every change task, follow the Standard loop in `skill/SKILL.md` (steps 0 to 6, one batched tool call per step). Load the domain skill the work needs when it starts: `oml doc oml-data`, `oml-logic` or `oml-ui`.

An `.oap` is an application package that holds several modules; no module command reads it. Extract it once: `oml app extract modules/<App>.oap modules/<App>`, then work on the `.oml` files (`oml create --in <App>.oap` already did it).

## Without a spec

- Whole project in one call: `oml map brief` (entry points, screens and actions, who writes and reads each entity, names in several modules, the commands to run next).
- Beautify flows: `oml tidy <module.oml> <new-staged.oml> [--flows A*,B]`. Show the review, then install.
- Read a requirement document (.docx, .doc, .xlsx, .xls, .odt, .rtf, .epub, .csv, .pptx, .ppt, .pdf with text, .html, .eml, .msg, .txt): `oml doc read <file>` (`--out <file.md>` for long ones).
- Search a folder of documents: `oml doc --search "<words>" --in <folder>`.

## Output

Commands print compact JSON; `--pretty` is for humans. Output is never cut: only a limit you ask for (`--top`, `--limit`) leaves something out, and it says so. More: `oml <command> --help`, or `oml doc commands` for the sections of the command reference (never read the file whole).
Exit codes: `0` success; `1` model or validation failure or attention needed; `2` usage or environment failure. An apply can return `saved: true` with exit `1` after reopen errors: check both.
