# oml for OutSystems 11

## Rules

The 11 production rules, the Standard loop (steps 0 to 6, one batched tool call per step), the safety notes and the command list are in `skill/SKILL.md` (rules also in `skill/rules.md` and `oml doc rules`). They come before every other instruction; company skills from `oml skills` override best practices, never them.

`oml apply` stops you at rules 2, 3, 5 and 6, lists rule 4 changes in `breaking` and warns on rule 7 (`PublicServerAction`: remove `public` from the spec, or `oml config set apply.allowPublic on`).

Edit O11 modules with `oml` from PATH. `oml --help` lists the commands by area; `oml <command> --help` prints one usage; `oml help --all` every usage line.

## Safety

- One change spec and one staged output per attempt; keep the `.bak` backups oml makes. Apply to a new staged file each time; never overwrite the source.
- Modules of OutSystems applications (System Components, Users, LifeTime, OutSystems UI, Charts, Templates, ...) are read only: oml refuses them. Put a copy of what you need in your own application.
- The project profile (`.oml/oml-config.json`, printed by `oml config`) overrides these rules. A command it turns off is refused however it is called: name the manual step; never turn it on or edit the file yourself.
- Before `install`, `publish`, `references` or data deletion, follow the command's `next`; without one, ask the user.
- Read `saved`, `problems`, `newErrors`, `reopenNewErrors`, `warnings` and `newWarnings`; a `hint` is the fix. Never install a failed result. Never retry an unchanged spec.
- Keep credentials in process environment variables, out of specs and logs.

## Golden rules

UI: preview first in the running app (`oml browser try`), build after a yes, no AI slop. All work: optimized, maintainable, built to scale. Details: `oml doc golden-rules`.

## Writing to the user

Plain technical English. Conclusion first; the key word at the start of each line. Instructions 20 words or fewer, descriptions 25 or fewer. Active voice, common words. Paragraphs 6 sentences or fewer, lists 5 items or fewer. Exact names, no filler.

## Standard loop

Follow the Standard loop in `skill/SKILL.md` for every change task. Load the domain skill when the work starts: `oml doc oml-data`, `oml-logic` or `oml-ui`.

An `.oap` holds several modules and no module command reads it: `oml app extract modules/<App>.oap modules/<App>`, then work on the `.oml` files (`oml create --in <App>.oap` already did it).

## Without a spec

- Whole project in one call: `oml map brief`.
- Beautify flows: `oml tidy <module.oml> <new-staged.oml> [--flows A*,B]`. Show the review, then install.
- Read a requirement document (.docx, .xlsx, .pptx, .pdf with text, .html, .eml, .txt and more): `oml doc read <file>` (`--out <file.md>` for long ones).
- Use `oml context Orders_CS --task "review refunds" --budget 1500` for a focused module summary before a change or after a reset. Substitute the actual module or file path. Use `oml context --session` for a project overview only when `context.session` is enabled. After compaction follow the recovery steps in `skill/SKILL.md`.
- Use `oml doc read file.pdf --lines 40:80` for lines 40 through 80 of the converted Markdown. Line numbers start at 1. Use a separate call for `--out` or `--assets`. Verify PDF warnings against the original page before citing an amount or rule. Add `--explain` to `oml doc --search "topic"` to check visible matches in the top hit. Open the source before relying on a weak match.
- Search a folder of documents: `oml doc --search "<words>" --in <folder>`.

## Output

Commands print compact JSON; `--pretty` is for humans. Output is never cut: only a limit you ask for (`--top`, `--limit`) leaves something out, and it says so. More: `oml doc commands` lists the command reference sections (never read the file whole).
Exit codes: `0` success; `1` model or validation failure or attention needed; `2` usage or environment failure. An apply can return `saved: true` with exit `1` after reopen errors: check both.
