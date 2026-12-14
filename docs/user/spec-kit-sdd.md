# Spec-driven development with GitHub Spec Kit

[Back to the guide](README.md)

Plan a feature in writing first, then build it, with every step checked against your real modules. GitHub Spec Kit (`specify`) runs the plan. oml's Spec Kit extension adds the OutSystems knowledge.

Spec Kit works in four stages, each a slash command in your agent: `/speckit.specify` writes the feature spec, `/speckit.plan` designs it, `/speckit.tasks` lists the tasks, `/speckit.implement` does them. Spec Kit cannot read or safely edit `.oml` files. The oml extension hooks into those stages for that.

## The common case

New project, with `specify` installed:

```powershell
oml create my-project --in modules --speckit claude
```

Existing project:

```powershell
specify init --here --integration claude --script ps --non-interactive
specify extension add --dev <oml folder>/speckit
specify extension list
```

Replace `claude` with your agent (`copilot`, `gemini`, `qwen`, `codex` and others). `oml create` skips the Spec Kit step cleanly when `specify` is not installed. `oml create --ask` asks about it.

## What you see

`specify extension list` shows five oml commands and five hooks, all enabled. During a feature run, the hooks write files under `specs/<feature>/oml/`.

| When | Hook | Required | What it does |
|---|---|---|---|
| Before plan | `speckit.oml.ground` | Yes | Reads the real modules and writes `oml/context.md`, so the plan uses real module, entity and action names. |
| After plan | `speckit.oml.plan-check` | No | Checks the plan against your modules and the [production rules](../../skill/rules.md). Writes `oml/plan-check.md` and flags destructive renames and deletes before any code. |
| After tasks | `speckit.oml.tasks` | No | Tags each task `[oml apply]`, `[by hand in Service Studio]` or `[not oml]`. |
| Before implement | `speckit.oml.implement` | No | Writes one oml change file (JSON) per task, applies it to a staged copy, and stops for your yes on risky changes. |
| After implement | `speckit.oml.verify` | Yes | Runs `oml check --diff`, `oml review` and `oml map impact` on the staged result and writes `oml/verify.md`. |

An **oml change file** is the JSON spec that `oml apply` reads. Spec Kit already uses the word "spec" for `spec.md`, so the JSON files have another name.

The source `.oml` stays untouched. `install`, `publish` and `references` never run without your approval.

## Example

You ask for an optional `Notes` attribute on `Order`, a `GetOrderNotes` action, and, unsafely, a rename of `Order.Status`:

1. `/speckit.specify` writes `specs/001-order-notes/spec.md`.
2. `/speckit.plan` first writes the real `Order` columns into `oml/context.md`, then flags the `Status` rename as a manual Service Studio step (rule 2).
3. `/speckit.tasks` tags the safe work `[oml apply]` and the rename `[by hand in Service Studio]`.
4. `/speckit.implement` writes `oml/T003.json` and `oml/T004.json`, applies them to `staged/`, skips the manual task, then writes `oml/verify.md`.

You read `verify.md`, then decide on `oml install`.

## If it fails

- `specify` not found: install Spec Kit's `specify-cli`, then run the two commands under "Existing project".
- The hooks do not run: `specify extension list` must show the oml extension enabled.
- The manifest and the commands: [speckit/README.md](../../speckit/README.md).

Next: [Config and gates](config-and-gates.md).
