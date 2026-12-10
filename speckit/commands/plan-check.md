---
description: Check plan.md and data-model.md against the real modules and the oml rules.
---

Check the plan against the real modules. Input: $ARGUMENTS (a feature folder; none: the newest folder in specs/).

1. Read specs/<feature>/plan.md, data-model.md and oml/context.md. No context.md: run the oml ground command first.
2. For each entity, attribute, action, screen and API the plan names, check it with `oml find "<Name>" --in modules` or `oml describe <module.oml> <Element>`. List names that do not exist and are not marked new.
3. List each of these, with the module and the element:
   - an attribute type change, an attribute rename, an entity or attribute delete: oml rule 2
   - another element delete: rule 3
   - a signature change on a public element, with its consumers from `oml map uses <element>`: rule 4
   - a shorter length, fewer decimals, a new mandatory attribute, a unique index: rule 5
   - SQL that changes data: rule 6
   - a new public server action, the Anonymous role, a public entity made less open: rule 7
4. Rules 2 to 7 need the user's yes. List them in specs/<feature>/oml/plan-check.md under "Needs a yes". Do not ask now.
5. If .specify/memory/constitution.md exists, list each plan item that breaks one of its principles, with the principle.
6. Write "Not found", "Needs a yes", "Constitution" and "Clean" sections. Facts only.

Do not edit plan.md or data-model.md.
