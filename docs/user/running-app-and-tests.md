# The running app and tests

[Back to the guide](README.md)

Inspect a page in a development environment and turn a proposed module change into a test plan. Browser commands need a running application. You can plan scenarios from local files before publishing.

Run `oml doctor` to check which browser is available. Replace the example URL with a development URL you can access.

## Capture a page and plan regression tests

```powershell
oml browser page https://dev.example.com/Orders/OrderList --screenshot page.png
oml test scenarios modules\Orders.oml staged\Orders.oml --out scenarios\task1
```

- `browser page` opens one screen, takes a screenshot and lists what it shows: actions, inputs, tables, messages, layout problems, OutSystems calls (and slow ones), console errors and accessibility findings.
- `test scenarios` lists what to test after a change: BDD cases for each changed public action, and a scenario with a ready browser script for each changed screen.

## Read the result

`browser page` prints JSON, and the screenshot goes to the file you named. `test scenarios` writes its plan and the scripts into the folder.

## Look closer

| Question | Command |
|---|---|
| Why does this widget look wrong? | `oml browser look <url> <widget>` shows its box, computed styles, the CSS rule that wins, and what hides it. Add `--state hover` or `--theme dark`. |
| Does it fit on a phone? | `oml browser sweep <url> --widths 390,768,1366` |
| What if I add this CSS? | `oml browser try <url> --css new.css` previews in the page and saves nothing. |
| What changed between two visits? | `oml browser page <url> --snapshot a.json`, later `oml browser diff a.json <url>` |
| Keep a login | `oml browser start --headed`, sign in once, later commands reuse it. `oml browser stop` closes it. |

## Run a test script

A script is a JSON file of steps like a manual tester: open, click, fill, select, press, check, expect, and more.

```powershell
oml browser record https://dev.example.com/Orders --out browser\orders.jsonc
oml browser run browser\orders.jsonc --junit results.xml
```

- `record` writes a script from your own clicks and typing. Close the window or press Ctrl+C to finish.
- `run` plays it. Exit 1 means a step failed. `--retries N` retries, `--trace on` writes `trace.md` with what each step hit, and `--junit` writes a file CI reads.
- A target is a widget name, or `text:`, `css:`, `role:button[name="Save"]`, `label:`, `placeholder:`, `testid:`, `xpath:`, or `frame:#pay >> ...` for an iframe. The full list of step types is in [commands.md](../../skill/reference/commands.md).
- `expect` can compare against a saved screenshot (`--update-snapshots` replaces it) and can be `soft`, so the run goes on and fails once at the end.

### Pay once, replay for free

`{ "act": "add a todo called milk" }` is a step an agent does once, with `oml browser do`. oml records what it did in `.oml/browser-cache/` and replays it with no model. Exit 3 means a step is waiting for the agent. `--strict-cache` (for CI) never waits and exits 5 on a missing or stale recording. `oml browser cache list|show|clear|save` manages the recordings. To save a passing run as a plain script: `oml browser run flow.json --save flow.replay.json`.

## Test data and mocks

- `oml test bdd` builds a spec for BDDFramework test screens of public server actions.
- `oml test data module` builds a dev-only module that creates, updates, reads and deletes test records through your own wrapper actions. Then `oml test data create|update|check|cleanup` work on DEV, and `cleanup` removes exactly what the run created. The test-data API has no key, so use it on DEV only, and allow each host first with `oml test data allow <dev host>`.
- `oml map mock --all --out mocks` writes a mock response for every consumed API, for a mock server such as Castlemock. One persona keeps the same values across APIs. `--personas personas.json` gives real DEV test values. Needs the application map (see [Architecture](architecture.md)).

## Troubleshooting

- `oml browser page` refuses: the setting `testing.browser` is `off`, or `agent`. `oml config set testing.browser oml` turns it back on (see [Config and gates](config-and-gates.md)).
- No browser found: run `oml doctor`.
- Chrome 136 and later refuse debugging on the default profile, so oml uses its own profile folder. Log in once with `oml browser start --headed`.
- A step fails only on a slow app: each step has a time limit. Raise it with `--timeout <ms>`.
- More: [Troubleshooting](troubleshooting.md).

Continue with [Architecture](architecture.md).
