# Dashboard & Interactive Menu

[Back to User Guide](README.md)

You do not have to memorize CLI flags to use `oml`. Two built-in interfaces make everyday work visual and guided.

## `oml dashboard` (Local Web UI)

Run `oml dashboard` in your project folder to open a local web page (`127.0.0.1`) in your browser.

What you can do in the dashboard:
- **Modules & Explorer:** Browse your downloaded `.oml` modules, entities, screens, and actions.
- **Check & Architecture:** Run quality/architecture checks and view interactive architecture diagrams and impact reports.
- **Diff & Review:** Compare original vs. staged `.oml` changes visually.
- **Watch & Activity:** Inspect `oml watch` environment change reports and recent command logs.
- **Memory, Learned & Recipes:** Browse `oml memory` records and reusable spec recipes.
- **Tools & Config:** Inspect or adjust project settings (`oml-config.json`), respecting all safety gates (the dashboard cannot bypass gated commands like `pull` unless allowed).

> **Tip:** Run `oml dashboard --change` to jump straight into change/review workflows.

## `oml menu` (Interactive Terminal Menu)

Run `oml menu` in your terminal for a keyboard-driven menu (`Up`/`Down`, `Enter` to run, `Esc` to go back).

- Shows every `oml` command it runs before executing it, so you can learn the CLI syntax as you go.
- Includes `oml menu explorer` for browsing module structure interactively.
- Includes a built-in Settings editor for `oml-config.json`.

## Next Steps

- [How oml Works](how-oml-works.md)
- [Studio, Safety Rules & Migration](studio-safety-and-migration.md)
