# Architecture

[Back to the guide](README.md)

Export a dependency diagram, compare it with an earlier version and trace the impact of an action change across modules.

## Create a dependency diagram

```powershell
oml architecture --in modules --out architecture.html --json now.json
```

This writes one HTML page, zoomable, with applications, modules, layers, dependencies and findings. `--json` also writes the same data as a file. Open the page in a browser. If `architecture.html` already exists, add `--force` to overwrite it.

## Read the result

The command prints counts: modules, applications, dependency edges and findings by severity. The page draws each module in its layer, with arrows for references, and lists the findings. `--layers layers.json` sets your own layers.

## What changed since an earlier run

Keep the JSON of a run. Next time, pass it to `--compare`:

```powershell
oml architecture --in modules --out architecture-later.html --json later.json --compare now.json
```

The output gains a `compare` block, and the page and the JSON list the modules and dependencies added or removed since `now.json`:

```text
"compare":{"since":"<time of now.json>","addedModules":1,"removedModules":0,"addedEdges":1,"removedEdges":0}
```

- `--compare` takes a file written by an earlier `--json`. A missing file gives an error that says so.
- It does not work with `--publish-order`, which writes no page and no JSON.
- It compares architecture only, not module contents. For those, use [review](checks-and-reviews.md).

## Publish order

```powershell
oml architecture --in modules --publish-order
```

Prints the modules with producers first, and any dependency cycles. It writes no file. Use it with `oml publish --in <folder> --order <order.json>` (see [Service Studio](service-studio.md)).

## Trace the impact of a change

The map reads every module of a project once. After that, questions are answered without loading modules. `oml create --in` builds it for you. To build or refresh it later:

```powershell
oml map build orders --in modules
oml map overview
oml map impact GetCustomer --html impact.html
```

| Question | Command |
|---|---|
| What is in this project? | `oml map overview` (or `oml map brief` for the whole picture) |
| Who uses this element? | `oml map uses GetCustomer` |
| Which flows call one API's GetCount method? | `oml map uses Inventory.GetCount` |
| Which callers should I check? | `oml map impact GetCustomer` |
| Who writes and reads this entity? | `oml map data Customer` |
| Where does this API's data go? | `oml map api CrmApi.GetClient` |
| Impact of a whole change | `oml map impact --change review.json --html impact.html` |

`--html` writes one offline page for people: the verdict, what to test, who is affected, and what changed. Review module names and dependency details before sharing it. The dashboard shows the same under Your module, then Impact.

If several modules use the same action name, include the module in the query. For example, `oml map impact Sales.SaveOrder` includes timers that run the action directly or through a caller. A timer listed as `Web.Nightly -> Sales.SaveOrder` runs in Web and calls the action in Sales. Inspect the action in Sales.

Refresh the map after changing the inputs. Rebuilds read only changed files. Check stale or missing inputs before relying on the report. The `unusedPublic` list in `oml map brief` counts flow callers. A scheduled action can still appear there. Check timers and other uses before removing it.

## Troubleshooting

- `--compare file not found`: give the `--json` file an earlier run wrote.
- If copies of a module differ, the map uses the newest input for that module and its outgoing references. Check the filenames in the warning to verify which copy won.
- A map question returns nothing: build the map first with `oml map build orders --in modules`.
- More: [Troubleshooting](troubleshooting.md).

Continue with [Agents, MCP and code mode](mcp-vs-cli.md).
