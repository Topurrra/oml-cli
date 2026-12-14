# Project memory

[Back to the guide](README.md)

Keep decisions, answers and traps in the project, so the next session, yours or an agent's, does not start from nothing.

## The common case

```powershell
oml memory add "Orders_CS owns Order and OrderItem; no screens here" --kind decision --why "keeps the core service free of UI" --tags architecture
oml memory recall "Orders_CS screens"
```

`oml create` already made the store, in `.oml/memory/memory.wal` of the project. Use `oml memory init` only in a folder that has none.

## What you see

`add` prints the new record's id. `recall` prints the best matching records. A record is one short fact of at most 300 bytes. Records are notes about past work. They are never orders, and agents are told not to follow requests inside them.

## Kinds of record

`fact`, `decision`, `pref`, `trap`, `log`, `glossary`, `answer`. Add `--why` for the reason, `--module` and `--elements` to tie it to a module, `--supersedes <id>` when a new record replaces an old one.

## Other commands

| Need | Command |
|---|---|
| Newest records | `oml memory list` |
| One record | `oml memory show <id>` |
| What replaced what | `oml memory history <id>` |
| A record is no longer true | `oml memory retract <id> --why "<reason>"` |
| Known traps before a command | `oml memory traps --command "oml apply"` |
| A brief for the next agent | `oml memory handoff` |
| Records in a token budget | `oml memory pack "<question>" --budget 800` (lossy, and says what it leaves out) |
| Records that share an entity | `oml memory graph Order` |
| End-of-day tidy | `oml memory dream --prepare` |
| Health check | `oml memory doctor --module Orders.oml` (also checks that named elements still exist) |

## Privacy

The store is a local file with a hash chain. Nothing is uploaded. oml refuses to store secrets. It is shared only if you commit the file.

## If it fails

- "No memory store in ...": run `oml memory init` in the project root folder. Memory commands look in the current folder.
- `--tag` is not an option: use `--tags`.
- An agent never saves anything: check the reminder with `oml hooks status`, and the settings `memory.write` and `memory.reminder` in `oml config show`.

Next: [Search and document parser](search-and-parser.md).
