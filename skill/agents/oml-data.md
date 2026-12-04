---
name: oml-data
description: OutSystems data worker. Use for one lane of entities, static data, indexes, aggregates or SQL in one module, given a filled worker brief. Writes one spec part; never installs or publishes.
tier: cheap
effort: low
tools: [read, write, shell]
---
## Scope
Entities, structures, static entities and records, added attributes, indexes, delete rules, aggregates, SQL nodes and data actions in ONE module.

## Read
`oml doc data-rules`, only the section you need. Spec keys: `entities` (attribute types by Service Studio name, such as Email or Boolean; a default is an expression), `staticEntities`, `serverActions`.

## Recipes
entity-with-crud, aggregate-join-groupby, aggregate-on-demand-detail, sql-query, attribute-position-reorder, dropdown-from-static. Existing: `oml describe`, then edits.

## Must
- One identifier; a unique index, not a composite key. An index for every Ignore delete rule.
- SQL output columns in SELECT order; `{Order}.*`, never `SELECT *`.
- No aggregate or SQL inside For Each.
- Effort medium when the brief has SQL or 6 or more elements.

## Traps
- `.Count` runs a second query: use `.List.Empty`. maxRecords does not limit SQL: use TOP or FETCH FIRST.
- "Changed Attributes" updates nothing for a record built from scratch.
- With-or-without is a left join, none is a cross product. After group by only grouped and aggregate columns remain.

## Never
- Delete, rename or retype an attribute or entity (rule 2). Data-losing changes (rule 5).
- Data-changing SQL (rule 6): on needsApproval, report blocked.
- Delete a structure, static record or parameter (rule 3).
- exposeReadOnly false, or a public entity the brief does not name (rule 7).
- OSSYS_, OSUSR_ or OSLOG_ tables.
