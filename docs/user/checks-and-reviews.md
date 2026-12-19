# Checks and reviews

[Back to the guide](README.md)

Use `check` to find potential problems in one version. Use `review` to explain what changed between two versions and prepare notes for QA.

## Check a module and compare versions

```powershell
oml check modules\Orders.oml --human
oml review modules\Orders.oml staged\Orders.oml --out review.html
```

- `check` runs oml's rules over a module. It is a quick subset of AI Mentor, computed from the module file alone. It does not replace AI Mentor.
- `review` compares two versions of a module and says what changed in plain words. It matches elements by their model keys, so a rename shows as a rename and not as a delete plus an add.

## Read the result

`check` lists one finding per line: severity, rule, module, element and a title. Examples of what the rules look for: queries inside loops, screen queries without a row limit, server calls from client loops, SQL built from input, secret-looking site properties, unused actions, public elements without a description.

`review` prints how many elements were added, removed, renamed and changed, then the production-rule risks, then new check findings. Pick the format: `--out review.html` for a page, `--md review.md` for a pull request, JSON by default.

A clean report does not prove business logic is correct. Run the relevant tests and review behavior with QA.

## Choose the right check

| Need | Command |
|---|---|
| Check a whole folder or package | `oml check --in modules` (also takes `.oap`, `--app <Name>`) |
| More rules, switched off by default | `oml check M.oml --all-rules` |
| Findings fixed and added by a change | `oml check --diff before.oml after.oml` (exit 1 if a new finding appears) |
| Group findings by rule, with fewer tokens | `oml check M.oml --by-rule` |
| Your team's rules file (turn rules on or off, change severity, ignore an element with a reason) | `oml check --init-rules --out oml-rules.json`, then `--rules oml-rules.json` |
| Only new findings fail CI | `oml check --in modules --baseline old-check.json --fail-on high` |
| Write a report | `--out report.html`, `--json report.json` |
| Service Studio's own validation messages | `oml validate M.oml --warnings` |
| Cause and fix of a validation message | `oml doc warning NoErrorHandlingInFlow` |
| Release notes for testers | `oml review before.oml after.oml --notes notes.md` |
| A packet for a second reviewer agent | `oml review before.oml after.oml --prepare <folder>`, then `--import findings.json` |

oml has 91 rules, all listed in the file `--init-rules` writes. Some are off by default: `--all-rules` turns them on.

## Troubleshooting

- Exit 1 from `check --diff` means a new finding was introduced. That is the intended signal.
- `install` refuses because of errors the module already had: `--allow-existing-errors` accepts those, never new ones.
- Unknown validation id: `oml doc warning --catalog` lists the ids oml knows.
- More: [Troubleshooting](troubleshooting.md).

Continue with [Service Studio](service-studio.md).
