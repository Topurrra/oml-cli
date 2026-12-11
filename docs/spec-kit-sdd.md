# Spec-Driven Development with GitHub Spec Kit

[Back to User Guide](README.md)

## 1. What Is GitHub Spec Kit (SDD)?

**GitHub Spec Kit** (`specify-cli`) turns AI coding into a structured, reviewable 4-stage pipeline instead of ad-hoc prompting:

1. **`/speckit.specify`** — writes a plain-English feature specification (`specs/<feature>/spec.md`).
2. **`/speckit.plan`** — designs the architecture and data model (`plan.md`, `data-model.md`) against the project's rules (`.specify/memory/constitution.md`).
3. **`/speckit.tasks`** — breaks the plan into an ordered task checklist (`tasks.md`).
4. **`/speckit.implement`** — executes the tasks one by one.

Spec Kit supports **extensions** (`extension.yml`) that register extra slash commands and **hooks** (`before_*` / `after_*`) into those 4 stages.

## 2. How Spec Kit Works with `oml`

Spec Kit knows how to plan and track software features, **but it cannot read or safely edit OutSystems `.oml` binaries**. The `oml` Spec Kit extension (`speckit/extension.yml`) bridges that gap with **5 commands hooked directly into Spec Kit's lifecycle**:

| Spec Kit Stage | `oml` Hook | Mode | What it does |
|---|---|---|---|
| Before `plan` | `speckit.oml.ground` | **Mandatory** | Inspects the real `.oml` modules (`oml map brief`, `oml inspect`, `oml find`) and writes `specs/<feature>/oml/context.md` so the plan uses real module, entity, and action names — no hallucinated names. |
| After `plan` | `speckit.oml.plan-check` | Optional | Checks `plan.md` and `data-model.md` against the real modules and `oml` production safety rules (`skill/rules.md`), writing `oml/plan-check.md` (flags destructive renames/deletes *before* coding starts). |
| After `tasks` | `speckit.oml.tasks` | Optional | Tags every task in `tasks.md` as `[oml apply]`, `[by hand in Service Studio]` (for unsafe or manual steps like renaming an entity attribute), or `[not oml]`. |
| Before `implement` | `speckit.oml.implement` | Optional | Writes one JSON **oml change file** per task in `specs/<feature>/oml/<task>.json`, validates and applies to a **staged** `.oml` via `oml apply` (never touches the source `.oml`), and stops for human approval on risky changes (`needsApproval`). |
| After `implement` | `speckit.oml.verify` | **Mandatory** | Runs `oml check --diff`, `oml review`, and `oml map impact` on the staged output and writes `specs/<feature>/oml/verify.md` so "done" is proven, not assumed. Never runs `install`, `publish`, or `references` without explicit user approval. |

> **Why "oml change files"?** Spec Kit already owns the word *spec* (`specs/<feature>/spec.md`), so `oml` JSON payloads in `specs/<feature>/oml/*.json` are called **oml change files** across all Spec Kit prompts.

## 3. Quick Setup

**Option A — One command for a new project** (when `specify` is installed on `PATH`; if not installed, `oml create` skips the Spec Kit step cleanly):

```powershell
oml create my-project --in modules --speckit qwen
# Or interactive wizard (asks about Spec Kit automatically when specify is on PATH):
oml create --ask
```

**Option B — Existing project** (after `oml create` and installing `specify-cli`):

```powershell
# 1. Initialize Spec Kit for your coding agent (claude, copilot, gemini, qwen, codex, ...)
specify init --here --integration qwen --script ps --non-interactive

# 2. Register the oml extension from your oml installation folder
specify extension add --dev <oml-folder>/speckit

# 3. Verify all 5 commands and 5 hooks are enabled
specify extension list
```

## 4. What a Feature Run Looks Like

Suppose you ask your agent to add an optional `Notes` attribute to `Order`, add a `GetOrderNotes` action, and (intentionally unsafe) rename `Order.Status` in place:

1. `/speckit.specify` creates `specs/001-order-notes/spec.md`.
2. `/speckit.plan` triggers `before_plan` (`speckit.oml.ground`), writing real `Order` columns into `oml/context.md`, then `after_plan` (`speckit.oml.plan-check`) flags the `Status` rename in `oml/plan-check.md` as a Service Studio manual step (`rule 2`).
3. `/speckit.tasks` triggers `after_tasks` (`speckit.oml.tasks`), tagging safe model work as `[oml apply]`, the rename as `[by hand in Service Studio]`, and documentation/cleanup as `[not oml]`.
4. `/speckit.implement` triggers `before_implement` (`speckit.oml.implement`), writing `oml/T003.json` and `oml/T004.json`, chaining `oml apply` into `staged/` (skipping the `[by hand in Service Studio]` task), and `after_implement` (`speckit.oml.verify`) writes `oml/verify.md` with `oml check --diff` and `oml review` results. Your source `.oml` stays untouched until you review and approve `oml install` / `oml publish`.

## 5. Next Steps

- [Studio, Safety Rules & Migration](studio-safety-and-migration.md)
- [Extension Manifest & Command Reference](../speckit/README.md)
- [Engineering & Maintainer Docs](../tech-docs/README.md)
