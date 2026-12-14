# Saving tokens

[Back to the guide](README.md)

Agents pay for what they read and for each round trip. These habits cut both. A **token** is the unit an AI model is billed in; a few letters make one.

## The common case

Ask for the smallest answer that does the job:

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
| Re-reading project facts | `oml context <Module> --task "<words>" --budget N` | Facts about a module, cut to a token budget. The module must be in the project map. |
| Searching by reading files | `oml find M.oml --text "<words>"` | Ranks elements instead of loading them. |

## Fewer calls

Twenty reads are twenty round trips. Use [code mode](code-mode.md): one Python program, one answer. `oml batch steps.json` also runs several commands in one process.

## Smaller instructions

- The default skill load is about 3,000 tokens. Longer references load only when an agent asks for them with `oml doc <topic>`.
- `oml doc --search "<words>"` returns the 3 best sections instead of whole files.
- The agent that works loads only the OutSystems rules for its task: `oml doc oml-data`, `oml-logic` or `oml-ui`.

## Replay browser tests with no model

An `act` step is done by an agent once, then recorded and replayed with no model. See [The running app and tests](running-app-and-tests.md).

## See where tokens go

```powershell
oml learn usage --hours 12
oml upskill collect
```

`learn usage` shows, per command, how often it ran, how often it failed, and its median time. `upskill collect` reads what you typed to your coding agents on this project and counts costly habits. Both run on your PC and only when you ask. The usage log stays local. `oml config set usage.log off` turns it off.

## If it fails

- `--select` returns nothing: the path does not match. Run the command without `--select` first, then pick fields. `oml help --all` shows the syntax.
- `oml context` says the module is not in the map: build it with `oml map build` (see [Architecture](architecture.md)).

Next: [Code mode](code-mode.md).
