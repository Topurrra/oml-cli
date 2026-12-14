# Architecture

[Back to the guide](README.md)

See how your modules fit together: layers, dependencies, who calls what, and what a change affects.

## The common case

```powershell
oml architecture --in modules --out architecture.html --json now.json
```

This writes one HTML page, zoomable, with applications, modules, layers, dependencies and findings. `--json` also writes the same data as a file. Open the page in a browser. If `architecture.html` already exists, add `--force` to overwrite it.

## What you see

The command prints counts: modules, applications, dependency edges and findings by severity. The page draws each module in its layer, with arrows for references, and lists the findings. `--layers layers.json` sets your own layers.

## What changed since an earlier run

Keep the JSON of a run. Next time, pass it to `--compare`:

```powershell
oml architecture --in modules --out architecture.html --json later.json --compare now.json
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

## Who is affected by a change: the map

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
| What breaks if I change it? | `oml map impact GetCustomer` |
| Who writes and reads this entity? | `oml map data Customer` |
| Where does this API's data go? | `oml map api CrmApi.GetClient` |
| Impact of a whole change | `oml map impact --change review.json --html impact.html` |

`--html` writes one offline page for people: the verdict, what to test, who is affected, and what changed. It opens in any browser and can be mailed. The dashboard shows the same under Your module, then Impact.

Rebuilds read only the files that changed.

## If it fails

- `--compare file not found`: give the `--json` file an earlier run wrote.
- `module(s) are in more than one input` warning: the same module was found twice (for example a loose `.oml` next to its package). Each is read once.
- A map question returns nothing: build the map first with `oml map build`.
- More: [Troubleshooting](troubleshooting.md).

Next: [Agents, MCP and code mode](mcp-vs-cli.md).
