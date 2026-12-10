---
name: oml-data
description: Load before you add or change entities, static entities, indexes, delete rules, aggregates or SQL in an OutSystems module. Data traps and the spec keys to use.
---
# Data

The 11 rules and the Standard loop in SKILL.md apply (rules 2, 3, 5, 6 and 7 touch data most). Details: `oml doc data-rules`, one section.

Spec keys: `entities` (attribute types by Service Studio name, such as Email or Boolean; a default is an expression), `staticEntities`, `serverActions`. Recipes: entity-with-crud, aggregate-join-groupby, aggregate-on-demand-detail, sql-query, attribute-position-reorder, dropdown-from-static. Existing elements: `oml describe`, then edits.

## Must
- One identifier; a unique index, not a composite key. An index for every Ignore delete rule.
- SQL output columns in SELECT order; `{Order}.*`, never `SELECT *`.
- No aggregate or SQL inside For Each.
- Lengths and defaults (describe hides them): `oml query <try> "Root { Entities { Name Attributes { Name Length IsMandatory DefaultValue } } }"`. No length given: the type's default.

## Traps
- `.Count` runs a second query: use `.List.Empty`. maxRecords does not limit SQL: use TOP or FETCH FIRST.
- "Changed Attributes" updates nothing for a record built from scratch.
- With-or-without is a left join, none is a cross product. After group by only grouped and aggregate columns remain.
- Never read or write OSSYS_, OSUSR_ or OSLOG_ tables in SQL. A public entity only when the user names it; exposeReadOnly stays true.
