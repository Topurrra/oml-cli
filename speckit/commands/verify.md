---
description: Check done with oml and write specs/<feature>/oml/verify.md as a checklist.
---

Check that the work is done. Input: $ARGUMENTS (a feature folder; none: the newest folder in specs/).

Run these for each module changed by the feature. Before is the source .oml, after is the staged or installed one.

1. `oml check --diff <before.oml> <after.oml>`: pass when no finding is introduced.
2. `oml review <before.oml> <after.oml>`: pass when it lists no rule risk that was not approved.
3. `oml map impact <element>` for each changed public element: pass when every consumer is listed in the report.
4. Testing set up (the project has tests or a browser script): `oml test scenarios <before.oml> <after.oml>`, then run what it names with `oml browser run <script.json>`. Not set up: write "no tests set up".

Write specs/<feature>/oml/verify.md. One line per check:
- `- [x] check --diff <module>: pass, 0 introduced` or `- [ ] ...: fail, <finding>`
- one line of what the output said, not the output itself.

Then tick in tasks.md each task whose module passed all checks. Leave the others open and name the failing check next to them.

Do not fix findings here. Report them.
