# Project memory

[Back to the guide](README.md)

Record a decision once so the next developer or agent can find the reason for it. A trap records a mistake to avoid.

## Save and recall a decision

```powershell
oml memory add "Orders_CS owns Order and OrderItem; no screens here" --kind decision --why "keeps the core service free of UI" --tags architecture
oml memory recall "Orders_CS screens"
```

`oml create` sets up memory in the project’s `.oml` folder. Use `oml memory init` only in a folder that has none.

## Read the result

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

## Keep the response small

```powershell
oml memory pack "order totals" --module Orders --budget 250
```

The budget applies to the estimated size of `context`. Metadata in the reply is separate. The pack can skip a long record or omit its reason. Check `cited` and use `oml memory show <id>` for exact wording. Similar claims with different limits or sources keep separate citations.

In `oml context`, the `LEFT OUT` line can group consecutive records. For example, `#8..#6` means records 8, 7 and 6. The JSON field `leftOut` lists each omitted ID separately.

## Privacy

Records stay in the project folder. Avoid storing credentials or personal data. If you send recalled text to an agent, that agent’s privacy settings apply.

## Troubleshooting

- "No memory store in ...": run `oml memory init` in the project root folder. Memory commands look in the current folder.
- `--tag` is not an option: use `--tags`.
- An agent never saves anything: check the reminder with `oml hooks status`, and the settings `memory.write` and `memory.reminder` in `oml config show`.

Continue with [Search and document parser](search-and-parser.md).
