# Studio, Safety Rules & Migration

[Back to User Guide](README.md)

## 1. Whole-Environment Studio Commands (`oml studio`)

`oml` ships a lightweight add-on (`ServiceStudioBridge`) that loads into Service Studio 11 when started via `oml`:

```powershell
# Start Service Studio with the oml add-on
oml studio start

# Or create/remove the Start-menu shortcut "Service Studio (oml)" once,
# so Service Studio launches outside any terminal's Job Object and stays open when terminals close
oml studio setup
oml studio setup --remove

# Check connection & status
oml studio status

# Download every application's modules (<App>/<Module>.oml) and extensions (<App>/<Extension>.xif
# extracted from each application's .oap package); incremental on subsequent runs, and extension-only
# apps are no longer pulled empty
oml studio pull --all --out modules
oml studio pull --app Orders --out modules

# Search consumers, versions, and dependencies across the environment
oml studio consumers MyEntity --module Orders_CS
oml studio versions Orders_CS
oml studio search "CalculateTotal"

# Watch for environment changes and generate a review report in .oml/watch
oml watch
```

## 2. Production Safety Rules

`oml` treats every module as if it is already in production:
- **Always refused:** Deleting an existing entity or attribute, changing an attribute's data type, renaming an attribute, or recreating/copying an entity (which would create a new empty table). `oml` prints the manual Service Studio step instead.
- **Requires `--user-approved` (`needsApproval`):** Deleting other existing elements, shortening text lengths, reducing decimals, adding mandatory flags/identifiers, or SQL that modifies data (`DELETE`, `UPDATE`, `DROP`, etc.).
- **OutSystems' own apps are read-only:** System Components, Users, OutSystems UI, Charts, Templates, etc. are detected using Service Studio's own checks and cannot be modified, installed over, or published.
- **Config gates (`oml-config.json`):** Teams can disable specific commands (`commands.*`) across every route (`cli`, `mcp`, `batch`, `dashboard`, `warm`).

Full rule list: [skill/rules.md](../skill/rules.md).

## 3. Traditional Web to Reactive Migration (`oml migrate`)

Move Traditional Web modules to Reactive cleanly:
- `oml migrate plan` — Analyzes a Traditional Web module and generates a migration plan.
- `oml migrate` — Translates screens, blocks, logic, and UI widgets using `ui-library-map.json`.
- `oml migrate status` / `oml migrate check` — Tracks progress and validates migrated modules.

## 4. Browser E2E Testing (`oml browser`)

Verify your running OutSystems web app visually and behaviorally:
- `oml browser run <suite>` — Finds elements like a manual tester (`role:`, `label:`, `testid:`, `frame:`, `has:`, `or:`), supports soft assertions, screenshot diffs, `trace.md`, and JUnit XML output.
- `oml browser do` / `oml browser recorder` — Records `act` steps once into `.oml/browser-cache/` for zero-token replay.
- `oml look` / `oml sweep` — Checks rendered screens across multiple viewport widths.

## Next Steps

- [How oml Works](how-oml-works.md)
- [Engineering & Maintainer Docs](../tech-docs/README.md)
