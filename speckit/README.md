# oml extension for GitHub Spec Kit

Spec Kit owns the feature flow: `specs/<feature>/spec.md`, `plan.md`, `tasks.md`, `data-model.md` and
`.specify/memory/constitution.md`. This extension adds what Spec Kit cannot do for OutSystems:
ground the plan in the real modules, turn tasks into oml changes, and check done. Spec Kit is not part of oml.

oml's JSON files are called "oml change files". They live in `specs/<feature>/oml/*.json` and go through
`oml spec check` and `oml apply`. The extension also writes `context.md`, `plan-check.md` and `verify.md` there too.

## Install

Needs `oml` on PATH and Spec Kit (`specify`). From the oml folder:

    specify extension add --dev <oml folder>/speckit

## Commands and hooks

| Command | Hook | What it does |
|---|---|---|
| `speckit.oml.ground` | before_plan, mandatory | writes `oml/context.md`: real names, new versus changed |
| `speckit.oml.plan-check` | after_plan, optional | plan and data model against the modules, oml rules 2-7, the constitution |
| `speckit.oml.tasks` | after_tasks, optional | tags tasks `[oml apply]`, `[by hand in Service Studio]`, `[not oml]` |
| `speckit.oml.implement` | before_implement, optional | one oml change file per task, `oml apply`, approvals |
| `speckit.oml.verify` | after_implement, mandatory | `oml check --diff`, `oml review`, impact, tests; writes `oml/verify.md` |

Why: ground and verify only read modules and write notes, and they catch wrong names and a false "done"; the
others change the agent's route, so the user chooses them.

Follows `oml config` (`autoApprove.*`); nothing installs, publishes or refreshes references without approval. See `oml doc harnesses#spec-kit`.
