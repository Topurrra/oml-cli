---
description: Write specs/<feature>/oml/context.md, the real modules, entities, actions, screens and consumers the feature touches.
---

Ground the feature in the real OutSystems modules. Facts only, short. Input: $ARGUMENTS (a feature folder; none: `feature_directory` in .specify/feature.json, else the newest folder in specs/).

1. Find the modules. Run `oml map brief`. "No map named": run `oml map build <project> --in modules`, then `oml map brief` again. Still none: `oml find "<Name>" --in modules` for each name in spec.md. No modules found: write "no oml modules" in context.md and stop.
2. Pick the modules the feature touches. Take names from spec.md, never guess them.
3. Read each one:
   - `oml describe <module.oml> <Element>` for the elements the spec names.
   - `oml inspect <module.oml> --own --only entities,actions,screens` to list names, keeping only what the feature needs.
   - `oml map uses <element>` and `oml map impact <element>` for consumers of anything the feature would change.
4. Write specs/<feature>/oml/context.md with these headings:
   - Modules: name, file, kind.
   - Entities and attributes: real names and types.
   - Actions, screens, blocks, roles: real names.
   - Consumers: which modules call each public element.
   - New: elements the spec needs that do not exist.
   - Changed: existing elements the spec changes, and how.
5. Mark every name that was not found as "not found". Do not fill gaps with guesses.

Do not edit plan.md, spec.md or any module. Do not write change files here.
