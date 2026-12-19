# Read a module

[Back to the guide](README.md)

Find the owner of an element, inspect its inputs and follow its logic without opening Service Studio. Run these examples from the project folder.

## List elements and inspect one action

```powershell
oml inspect modules\Orders.oml --own --only entities,actions,screens --human
oml describe modules\Orders.oml SaveOrder
```

- `inspect` lists what the module holds. `--own` leaves out elements that come from other modules. `--only` picks sections, for example `entities`, `structures`, `actions`, `screens`, `blocks`, `references`, `timers`, `roles`, `processes`, `rest`, `siteProperties`.
- `describe` explains one element in a few lines. Add `--css`, `--js` or `--sql` for that part of the element.
- `--human` prints a table. Without it you get compact JSON, which is what scripts and agents read. `oml config set output.format human` makes `--human` the default for a project.

## Read the result

`inspect` prints one block per section, with names, types and flags such as `public` or `mandatory`. `describe` prints the element as text plus what it uses.

## More ways to read

| Question | Command |
|---|---|
| How many of each element? | `oml inspect M.oml --stats --own` |
| Who owns `GetOrders`? | `oml find GetOrders --in modules` |
| Which elements mention "invoice"? | `oml find M.oml --text "invoice" --top 5` |
| Read every module of a folder at once | `oml inspect --in modules --own` |
| What steps does the action contain? | `oml flow M.oml SaveOrder` |
| The parts of one element | `oml tree M.oml Customer` |
| A custom question | `oml query M.oml "Root { Entities { Name } }"` |
| An element as JSON for other tools | `oml export M.oml SaveOrder` |
| Who changed what and when | `oml inspect M.oml --history` |
| Exposed REST APIs as OpenAPI | `oml openapi M.oml --out api.json` |

To find who calls an element across modules, use `oml map uses <element>` (see [Architecture](architecture.md)).

## Limit a large response

`--select <path>` keeps only the fields you name: `oml find X M.oml --select "matches[*].{name,path}"`. `--out <file>` writes the whole answer to a file and prints a summary. `oml help --all` shows the select syntax.

## Troubleshooting

- Exit 1 and a model error: the file may not be a valid `.oml`. Run `oml validate M.oml`.
- Exit 2: a usage or environment problem. `oml doctor` finds it.
- The command is slow the first time: Service Studio's model loads on the first model command. See [Install](install.md) for when it stays warm.

Continue with [Change a module](change-a-module.md).
