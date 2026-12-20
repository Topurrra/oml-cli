# Project memory

For command examples, see the [user guide](../user/memory.md). This page explains how the CLI resolves a record and what to check when the result looks wrong.

## Records and revisions

Each project keeps its records in `.oml/memory/memory.wal`. An addition, correction or retraction appends a frame. The numeric ID identifies that frame. A correction points back to the frame it replaces.

`memory show` returns two identifiers. The `revision` is the current frame’s chain hash. The `logicalId` is the hash of the first frame in the correction chain. Copies of a store share identifiers until their histories diverge. Renumbering records during an export can change both identifiers.

For a checked edit, [MemoryStore](../../src/Memory/MemoryStore.Revisions.cs) takes the project writer lock before checking the revision. If two writers correct the same revision, the second must read the new record and reconsider its change. Use `memory history` to trace replacements and `memory doctor` to diagnose damaged or incomplete frames.

## Recall and scope

For `--kind`, `RecallFiltered` counts eligible records under the same read lock as the search. Scoped searches use the filtered candidate list. Global searches count live matches without building a second list. The original engine `Recall` method keeps its scope-wide count for existing callers.

The CLI treats a module name as a case-insensitive scope. A module query includes global notes unless the caller supplies `--exact-module`. The engine filters the candidate set before ranking, so excluded notes cannot displace a local hit. Archived notes stay out of recall even with `--include-stale`.

`--explain` exposes the engine score, usage adjustment, query coverage and revision for each ranked hit. Optional [intent ranking](../../src/Memory/MemoryRecallRanking.cs) looks for a decision with a reason, a date in the text or an exact element name. A matching name alone can still give a misleading result. Check the module with `memory doctor --module Orders.oml` when an element has moved or changed names.

## Evidence and retention

[MemoryLinks](../../src/Memory/MemoryLinks.cs) validates and stores links. Retention and adaptive ranking use its linked IDs directly, so neither needs to invoke a command handler.

| File | Contents | How to inspect it |
|---|---|---|
| `links.v1` | Up to 4,096 links between specific revisions in the same scope | `memory inspect` shows direct links. `memory why` follows confirmed support for up to two hops. |
| `retention.v1` | Explicit usage counts and reversible archive flags keyed by record and revision | `memory usage` separates explicit and inferred use. `memory retention --archived` lists archived logs. |

Each file holds a checksum and UTF-8 JSON, up to 4 MiB in total. [MemorySidecar](../../src/Memory/MemorySidecar.cs) replaces a complete file under the project lock. The checksum detects damage. It cannot establish who wrote the file. Back up the whole memory directory together. Older clients that read only the WAL ignore archive flags.

A missing, superseded, retracted, expired or archived source cannot support a claim. Confirmation records the caller’s judgment about the source. The CLI cannot verify an external test result. The maintenance importer refuses to replace or retract linked and archived records.

`why`, `inspect` and `consolidate` default to five rows and limit replies to 20 rows and a 16 KiB budget. Check `truncated` before drawing conclusions. A version token covers the displayed page. Repeat the same query with the same limit when checking for changes.

An explicit confirmation counts once per UTC hour. The combined count takes the larger of inferred successes and confirmations. This avoids counting overlapping events twice and may undercount independent events. Optional adaptive ranking applies only to strong general matches on unlinked temporary logs. The boost starts at 3%, caps at 5% and halves every 30 days.

## Tests

Run `./tests/regress.ps1 -Only memory-check` for revision, evidence, scope, retention and recovery checks. Use [the intent fixture](../../tests/memory-intent.ps1) to compare ranking modes and [the growth benchmark](../../tests/memory-growth.ps1) to measure latency, storage and concurrent writes on synthetic projects.
