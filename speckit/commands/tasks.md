---
description: Tag each task in tasks.md as oml apply, by hand in Service Studio, or not oml, and name the module.
---

Tag the tasks. Input: $ARGUMENTS (a feature folder; none: the newest folder in specs/).

Read specs/<feature>/tasks.md and oml/context.md. Add one tag and the module name to the end of each task line:

- `[oml apply]` the task creates or changes elements in a module: entities, actions, screens, blocks, roles, REST, static records. oml does it with an oml change file.
- `[by hand in Service Studio]` oml refuses it: delete or rename an attribute, change an attribute type, delete an entity, rebuild an entity. This is oml rule 2. Name the exact step for the person.
- `[not oml]` documentation, deployment, a tool outside OutSystems.

Example: `- [ ] T004 Add Status to Order [oml apply] OrdersCore`

Rules:
- One tag per task. A task with both kinds of work: split it into two tasks.
- A task that deletes another existing element (rule 3) or changes data (rules 5, 6) stays `[oml apply]`. Add "needs yes" after the tag.
- Check a name with `oml find "<Name>" --in modules` when context.md does not hold it.
- Put the whole of one action (parameters and flow) in one task.
- Keep each task's id, order and text. Change nothing else in tasks.md.
