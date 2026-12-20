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
| A brief for the next agent | `oml memory handoff --explain` includes revision IDs and counts of current and invalid support links |
| Records in a token budget | `oml memory pack "<question>" --budget 800` (lossy, and says what it leaves out) |
| Records that share an entity | `oml memory graph Order` |
| End-of-day tidy | `oml memory dream --prepare` |
| Health check | `oml memory doctor --module Orders.oml` (also checks that named elements still exist) |

## Check a match and correct it

```powershell
oml memory recall "Why does SaveOrder retry?" --module Orders --exact-module --intent auto --explain
```

`--module Orders` normally includes project-wide notes. Add `--exact-module` to exclude them. `--explain` shows the ranking signals. Optional `--intent auto` looks for a reason, a time or a named element. You can also choose `why`, `when`, `entity` or `general`. Check the original module or test before relying on a match, especially one marked weak.

Use the ID from your own results in place of 12. Read the note before editing it.

```powershell
$note = oml memory show 12 --module Orders | ConvertFrom-Json
$note
oml memory revise 12 "SaveOrder retries only on timeout" --revision $note.revision --why "Checked the exception handler"
oml memory history 12
```

The correction gets a new numeric ID and keeps the same `logicalId`. If the revision changed, read the latest note and reconsider the edit. History shows the latest 20 revisions by default. Use `--top` for up to 200. For a renamed element, save the new `--elements` with `add --supersedes` and check the result with `doctor --module`.

## Check the evidence

Run `oml memory why <id>` for confirmed support and `oml memory inspect <id>` for nearby links, including proposals and invalid sources. Both ends of a link must belong to the same module or both be global. For example, propose that a test note supports a decision using two current IDs from your store.

```powershell
$decision = oml memory show 15 | ConvertFrom-Json
$test = oml memory show 16 | ConvertFrom-Json
oml memory link 15 supported_by 16 --revision $decision.revision --target-revision $test.revision
oml memory inspect 15
```

Other relations are `depends_on`, `contradicts` and `related_to`. To remove a link, repeat the link command with `--remove`. To confirm a proposal, remove it and add it again with `--confirm --why "…"`, describing the check you actually performed. Confirmation records your judgment. It cannot verify a test run or a deployed module. A replacement, retraction or expiry ends support. Recheck renamed elements in Studio.

`oml memory consolidate 15` previews related and conflicting notes without replacing them. Repeat with `--version <previous-version>` to check whether the displayed evidence changed. Use the same `--top` on both calls. The maintenance importer refuses to replace or retract linked records. Review the links before making a direct correction.

## Keep or archive a note

`oml memory usage <id>` separates inferred outcomes from explicit use. If a note helped, use `oml memory confirm <id> --revision <hash>` once. This records use only. Optional `recall --adaptive` gives eligible temporary logs at most a 5% boost.

Use a durable kind such as `decision` or `pref` and `--src owner` for owner instructions. Reserve `--kind log --tags ephemeral` for temporary agent observations. `oml memory retention` previews eligibility. Linked, recent and durable records are protected.

Use `oml memory archive <id> --revision <hash> --why "<reason>"` to hide an eligible log. Find it with `oml memory retention --archived` and use `restore` with the same ID, revision and a reason. Neither action deletes the original. Back up the whole `.oml/memory` folder together, including `links.v1` and `retention.v1` when present.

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
