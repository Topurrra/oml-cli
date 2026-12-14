# Migrate Traditional Web to Reactive

[Back to the guide](README.md)

Prepare the move of a Traditional Web module to Reactive. oml cannot run Service Studio's converter. It copies logic and data definitions, references what must stay in the old module, translates screens, blocks and emails as far as it can, and leaves you a worklist for the rest.

## The common case

```powershell
oml migrate plan modules\Orders.oml --name OrdersApp --in modules --template Starter.oml --out migrate\OrdersApp
oml migrate status modules\Orders.oml OrdersApp.oml --plan migrate\OrdersApp
oml migrate check modules\Orders.oml OrdersApp.oml
```

- `plan` reads the old module and writes numbered spec files into `--out`. It changes no module. `--template` is a Reactive module whose layout the new screens use. `--in` points at the folder with the producer modules.
- `status` compares the two modules by name: done, still to do, only in the new one, duplicates.
- `check` asks whether the new module is a correct copy: it validates, copied actions keep their inputs and outputs, no screen lets in someone the old one did not, and it counts the `TODO migrate` stubs left. Exit 1 means a check failed.

## What you see

`plan` prints `next`, a list of commands in order, plus notes and a count by status. It writes:

| File | Holds |
|---|---|
| `plan.json` | Each element and the decision made for it. |
| `1-prepare-old.json` | Spec for the old module: makes entities, static entities and roles public, and adds wrapper actions. |
| `2-source.json` | Edits that make a copy source. Never install this copy. |
| `3-new-module.json` | Spec for the new module: references, then copied logic. |
| `4-screens.json`, `4-screens.md` | Translated screens and blocks, and a worklist of what is left, with checkboxes. |
| `css/` | One sheet per old style sheet. |

Apply them in order with the usual [stage, check, install loop](change-a-module.md): spec 1 on the old module, then 2, then create the new module with `oml new --template`, then 3 and 4. Then work through `4-screens.md`.

## What stays and what is copied

- Entities, static entities and roles stay in the old module. The new module references them.
- Server and service actions, structures, exceptions, site properties, timers, processes and consumed REST are copied.
- Exposed REST and SOAP services stay in the old module so their consumers keep working. `plan` asks whether to copy them too. If yes, plan again with `--copy-exposed`.
- Migrate producers before consumers.

The full mapping, with every widget and logic rule, is in [traditional-to-reactive.md](../../skill/reference/traditional-to-reactive.md).

## If it fails

- `unresolved` producers in the plan: pass their folder with `--in`, or add them in Service Studio's Manage Dependencies.
- `check` fails on a TODO stub: finish that element from `4-screens.md`, then run `check` again.
- Migration is a gated command. If it is refused as turned off, see [Config and gates](config-and-gates.md).
- More: [Troubleshooting](troubleshooting.md).

Next: [The running app and tests](running-app-and-tests.md).
