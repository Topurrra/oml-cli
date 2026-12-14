# Change a module safely

[Back to the guide](README.md)

Describe a change in a small JSON file, write it to a staged copy, look at it, and install it only when you are happy. Your real module changes at the last step only.

## The common case

A **spec** is a JSON file that says what to add or change. This one adds an entity:

```json
{ "entities": [ { "name": "Note", "attributes": [ { "name": "Text", "type": "Text", "length": 50 } ] } ] }
```

Save it as `changes\note.json`, then:

```powershell
oml spec check changes\note.json --module modules\Orders.oml
oml apply modules\Orders.oml changes\note.json staged\Orders.oml
oml review modules\Orders.oml staged\Orders.oml --out review.html
oml validate staged\Orders.oml --warnings
oml install staged\Orders.oml modules\Orders.oml
```

1. `spec check` finds typos and unknown names in the spec. It saves nothing.
2. `apply` writes the staged copy. The source file is never touched.
3. `review` shows what changed, in plain words (see [Checks and reviews](checks-and-reviews.md)). Read it.
4. `validate` runs Service Studio's own checks on the staged file.
5. `install` replaces the target with the staged file. It refuses when the staged file has new validation errors, and it keeps a backup next to the target (`<file>.<time>.bak`).

Run `install` yourself, or tell your agent yes. Agents are told to ask first. The setting `autoApprove.install` skips that question (see [Config and gates](config-and-gates.md)).

## What you see

`apply` prints a summary with `saved`, `newErrors` and `newWarnings`, the staged path, and a `next` line with the command to run. If something was refused or needs your yes, `saved` is `false` and the output says why and what to do.

## Writing specs

- All spec keys: `oml spec` lists them, `oml spec <key>` shows one, `oml spec --search "<words>"` finds the key you need. The full reference is [spec.md](../../skill/reference/spec.md).
- 20 ready recipes are in `skill/recipes/` (entity with CRUD, list and detail screens, REST client, and more). List or print them with `oml doc recipes [<name>]`.
- Editor help: `oml spec schema --out spec.schema.json` writes a JSON Schema for autocomplete.
- A new empty module: `oml new Out.oml --name Orders --kind WebResponsive`. `oml new --templates` lists the samples.
- Tidy flow layout without a spec: `oml tidy M.oml staged\M.oml`.
- Many modules at once: `oml apply --batch index.json` and `oml install --batch index.json`.

## What oml refuses

oml treats every module as already in production, with data in its tables and other modules calling it.

- **Always refused**, with any flag: deleting an existing entity or attribute, changing an attribute's type, renaming an attribute, deleting an entity and creating it again, or copying one. These would lose data or make a new empty table. oml prints the manual step to do in Service Studio.
- **Stops and asks** (`needsApproval`, nothing saved): deleting other existing elements; a shorter length, fewer decimals, a new mandatory flag or auto number change on an existing attribute; SQL that changes data (`DELETE`, `UPDATE`, `TRUNCATE`, `DROP`, `ALTER`, `MERGE`). After your yes, run the same `apply` again with `--user-approved` and a new staged path.
- **OutSystems' own applications** (System Components, Users, OutSystems UI, Charts, Templates and the like) are read only: no apply, install or publish on them. Copy what you need into your own application.

Everything else saves, including renames and edits to existing elements. If a public signature changes, the output lists it under `breaking`: the modules that use it must refresh references and fix their callers.

All 11 rules: [rules.md](../../skill/rules.md).

## If it fails

- `unknown key` or a bad name in `spec check`: the message names the path. Check the key with `oml spec <key>`.
- `needsApproval`: read what it lists, then rerun with `--user-approved` if you agree.
- `install` refuses: the staged file has new errors. `oml validate staged\M.oml` lists them. `--allow-existing-errors` ignores errors the target already had.
- A refusal for a destructive change: do that step by hand in Service Studio, as the message says.
- More: [Troubleshooting](troubleshooting.md).

Next: [Checks and reviews](checks-and-reviews.md).
