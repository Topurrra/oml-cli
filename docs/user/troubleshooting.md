# Troubleshooting

[Back to the guide](README.md)

Run `oml doctor --text` first. For an installation or PATH problem, use `oml doctor --install --text`. Check the exit code and follow the relevant fix below.

## Exit codes

| Code | Meaning |
|---|---|
| 0 | Done. |
| 1 | The module or a check failed: validation errors, a failed `migrate check`, a new finding in `check --diff`, a failed browser step. |
| 2 | Wrong usage, a missing file, a refused command or a setup problem. The message says what to do. |
| 3 | `oml code run` or `oml browser run` is waiting for a person: an approval, or an `act` step. |
| 4 | oml crashed. That is a bug in oml. |
| 5 | `oml browser run --strict-cache` found a missing or stale recording. |

Most errors carry a `next` or `hint` field with the fix.

## Problems and fixes

| What you see | Do this |
|---|---|
| `oml` is not recognized | Put oml's `bin` folder on PATH and open a new window. `oml doctor` prints the line for this session. |
| Another oml runs than you expect | `where.exe oml`. The first path wins. Remove old copies from PATH. |
| Service Studio is missing, or the model API does not load | `oml doctor` shows the path it looked at. Service Studio 11 must be installed on this PC. |
| A model command takes 2 to 5 seconds every time | It starts Service Studio's model each time. Warm workers (about 0.1 s after the first one or two) should take over with either install. Run `oml warm`: it says why no worker runs and the one thing to do. |
| `oml studio does not answer` | Close Service Studio, run `oml studio start` (or the "Service Studio (oml)" shortcut), sign in, then run `oml studio`. |
| `publish`, `references` or `pull` cannot connect | In Service Studio: Edit, then MCP Server, then Start MCP server. |
| `oml code` fails | `oml code doctor` checks Python, the config, the sandbox and the oml connector. Install Python 3.9 or newer if it is missing. |
| `No memory store in ...` | `oml memory init` in the project root, or go to the project folder. |
| `... exists and is not empty` from `oml create` | It never writes into a folder with files. Choose another name or `--dir`. |
| `unknown key` from `apply` or `spec check` | A typo in the spec. `oml spec --search "<words>"` finds the right key. |
| `needsApproval` | The change deletes or risks data. Read the list, and run `apply` again with `--user-approved` if you agree. |
| A refusal for a delete, retype or rename on an entity | Always refused. Do it by hand in Service Studio, as the message says. |
| `install` refuses | The staged file has new validation errors: `oml validate <staged> --warnings`. |
| `commands.<name> is off for this project` | A person turned that command off. Only a person turns it on: `oml config set commands.<name> on` in a terminal. |
| `would loosen a safety setting` | Run that `oml config set` yourself in a terminal. |
| `oml browser` refuses | `testing.browser` is `off` or `agent`. `oml config set testing.browser oml`. |
| No browser found | Install Chrome. `oml doctor` shows what it found. |
| An output is huge | Add `--select <fields>` or `--out <file>`. |
| Output is JSON and you want a table | Add `--human`, or `oml config set output.format human`. |

## Still stuck

- `oml <command> --help` shows the usage of one command, and `oml help --all` shows all of them.
- `oml doc --search "<words>"` searches oml's own help and the OutSystems rules.
- Use `oml learn usage --hours 12` to check recent sessions. Compare elapsed time, command work and idle gaps in [Saving tokens](saving-tokens.md#find-repeated-or-slow-commands).
- [Config and gates](config-and-gates.md) explains refusals that come from settings.
