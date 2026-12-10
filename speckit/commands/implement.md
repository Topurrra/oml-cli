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
2. Run `oml apply <source.oml> <change file> <staged.oml>`. It validates the file and the module. Do not validate twice.
3. Read the summary. `needsApproval` (rules 3, 5, 6) or a `PublicServerAction` warning the plan did not name (rule 7): stop, tell the person what and why, and wait. On a clear yes run the same command again with `--user-approved` and a new staged path. A no to a public action: remove `"public"` from the change file and apply again.
4. `breaking` lists consumers of a public element. Put them in the final report.
5. Tick the task in tasks.md only after the apply succeeds.

`[by hand in Service Studio]` tasks: do not try them. List them for the person at the end.

Never run `oml install`, `oml publish` or `oml references` without a clear yes for that exact action. Ask once, after all tasks, and name the modules.
