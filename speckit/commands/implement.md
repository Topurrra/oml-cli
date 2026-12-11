---
description: How to do the tasks with oml. oml change files, oml apply, approvals.
---

Do the `[oml apply]` tasks of specs/<feature>/tasks.md with oml. Input: $ARGUMENTS (a feature folder; none: the newest folder in specs/).

Rules for oml work:
- Never open or edit an .oml file. Change modules only with `oml apply`.
- An "oml change file" is JSON. Keys: `oml spec <key>` prints one; `oml doc recipes` lists ready recipes.
- Tasks that build the same element share one change file, named after the first task id. `oml apply` takes several change files at once.
- Give every public action, and each of its inputs and outputs, a "description"; `oml check --diff` reports it missing otherwise.

For each task, in order:
1. Write specs/<feature>/oml/<task id>.json.
2. Run `oml apply <source.oml> <change file> <staged.oml>` (for a task that builds on an earlier task, pass the latest `<staged.oml>` as the input, and pass it to `oml spec check --module` if you check first). It validates the file and the module; do not validate twice.
3. Read the summary. `needsApproval` (rules 3, 5, 6): `oml apply` stops; tell the person what and why, wait, and on a clear yes run the same command again with `--user-approved` and a new staged path. `PublicServerAction` warning (rule 7): `oml apply` saves with a warning; if the plan did not name it, ask the person, and on a no remove `"public"` from the change file and apply again.
4. `breaking` lists consumers of a public element. Put them in the final report.
5. Tick the task in tasks.md only after the apply succeeds.

`[by hand in Service Studio]` tasks: do not try them. List them for the person at the end.

Follow `oml config` (`autoApprove.install`, `autoApprove.publish`, `autoApprove.references`). When a setting is off, ask once after all tasks and name the modules before running `oml install`, `oml publish` or `oml references`.
