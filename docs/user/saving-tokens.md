# Saving tokens

[Back to the guide](README.md)

Ask for the smallest result that answers your question. Use a selector for a few fields, a file for a full report or Code Mode for several related calls.

## Narrow the answer before returning it

```powershell
oml inspect modules\Orders.oml --own --only entities,actions
oml describe modules\Orders.oml SaveOrder
oml find X modules\Orders.oml --select "matches[*].{name,path}"
```

| Instead of | Use | Why |
|---|---|---|
| Dumping a whole module | `inspect --own --only entities,actions` | Skips other modules' elements and sections you did not ask for. |
| Reading 50 elements | `describe M.oml <Element>` | One element, a few lines. |
| A big JSON answer | `--select <fields>` or `--out <file>` | Keeps only the fields you name, or writes the whole answer to a file and prints a summary. |
| Re-reading project facts | `oml context <Module> --task "<words>" --budget N` | Facts about a module, cut to a token budget. Refresh the map to include current dependencies. |
| Searching by reading files | `oml find M.oml --text "<words>"` | Ranks elements instead of loading them. |

For a direct call that only needs the context text, select it by name.

```powershell
oml context Orders --budget 300 --json --select context
```

Omit `--select context` when you need the list of omitted records or the budget estimate.

## Fewer calls

Twenty reads are twenty round trips. Use [code mode](code-mode.md): one Python program, one answer. `oml batch steps.json` also runs several commands in one process.

## Smaller instructions

- The default skill load is about 3,000 tokens. Longer references load only when an agent asks for them with `oml doc <topic>`.
- `oml doc --search "<words>"` returns the 3 best sections instead of whole files.
- The agent that works loads only the OutSystems rules for its task: `oml doc oml-data`, `oml-logic` or `oml-ui`.

## Replay browser tests with no model

An `act` step is done by an agent once, then recorded and replayed with no model. See [The running app and tests](running-app-and-tests.md).

## Find repeated or slow commands

```powershell
oml learn usage --hours 12
oml upskill collect
```

`learn usage` shows command counts, failures and median durations. With `--hours`, each session shows elapsed time, total command work and gaps. Two 10-second calls that start a second apart take 11 seconds of elapsed time and account for 20 seconds of work.

For MCP calls, the log counts the UTF-8 bytes in the text your client receives, including any saved-file summary. `--select` can reduce that size. Help requests stay in usage reports and do not count as successful retries.

`upskill collect` reviews your local agent prompts for costly patterns. Neither report measures billable tokens. Turn off usage logging with `oml config set usage.log off`.

## Troubleshooting

- `--select` returns nothing: the path does not match. Run the command without `--select` first, then pick fields. `oml help --all` shows the syntax.
- `oml context` says the module is not in the map: build it with `oml map build orders --in modules` (see [Architecture](architecture.md)).

Continue with [Code mode](code-mode.md).
