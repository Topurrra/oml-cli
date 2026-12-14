# Service Studio

[Back to the guide](README.md)

Download modules from your environment, publish a change, refresh references, and read the whole environment. These commands work through Service Studio, so Service Studio 11 must run for most of them.

## The common case: download everything once

```powershell
oml studio setup
oml studio pull --all --out modules
```

- `oml studio setup` adds a Start-menu shortcut named "Service Studio (oml)". It starts Service Studio with oml's add-on loaded. Run it once. `oml studio setup --remove` removes it. You can also run `oml studio start` instead of the shortcut. Close Service Studio first, and sign in to your environment after it starts.
- `oml studio pull --all` saves every application of the environment to `modules\<App>\<Module>.oml`, plus extensions as `<App>\<Extension>.xif`. A manifest lets the next run download only what changed. OutSystems' own applications are left out of `--all` unless you name them.

Other options: `oml studio pull --app Orders --out modules` for one application, and `oml studio pull <Module> --out file.oml` for one module. `--version N|published|latest` picks a version.

## What you see

`oml studio` says whether Service Studio is ready and which modules are open. `oml studio status` says which oml add-on tools work with your Service Studio build, and exits 1 when some are off.

## Read the environment

| Question | Command |
|---|---|
| Which applications and modules exist? | `oml studio apps`, `oml studio modules --app Orders` |
| Which versions does a module have? | `oml studio versions Orders_CS` |
| Who uses this module or element? | `oml studio consumers Orders_CS --element Order` |
| Who uses an element, and is it safe to delete? | `oml studio uses Order` |
| Where is a public element? | `oml studio search "CalculateTotal"` |
| What does an application depend on? | `oml studio deps Orders` |
| What was published lately, by whom? | `oml studio changes --since 2026-12-01` |
| Service Studio's own messages for the open module | `oml studio check Orders_CS` |
| What changed since the last run? | `oml watch` |

Answers are cached for 5 minutes. Add `--refresh` to read again.

`oml watch` is one run, not a service. It downloads what changed since the last run, reviews each changed module, and writes a report to `.oml/watch`. It changes no module.

## Save, publish and refresh

```powershell
oml pull Orders --out modules\Orders.oml
oml publish Orders_CS
oml references Orders_CS
```

- `oml pull` saves the module that is open in Service Studio. It needs Service Studio 11.55.93 or newer.
- `oml publish` runs 1-Click Publish. To publish many modules in a set order: `oml publish --in modules --order order.json`. `oml architecture --publish-order` works out the order (see [Architecture](architecture.md)).
- `oml references` runs Refresh All.

`publish`, `references` and `pull` use Service Studio's own MCP server (`oml pull` needs it too). Start it in Service Studio with **Edit, then MCP Server, then Start MCP server**. `oml doctor` warns when it is off. The first time (and after Service Studio restarts) it shows an Approve dialog for 'oml-cli' in Service Studio: a person must click Approve, and oml waits up to 5 minutes. If it was missed, click Approve and run the same command again.

These commands change an environment or a module, so they need your clear yes. From an agent, they go through the gated step of [oml mcp or code mode](mcp-vs-cli.md), where you approve each call. An agent cannot open a file in a new Service Studio on its own. You can allow that for a time with `oml studio permit --until <time> --environment <host>` in your own terminal (24 hours at most).

## If it fails

- "oml studio does not answer": Service Studio is not running with oml's add-on. Close it, run `oml studio start` (or use the shortcut), sign in, then run `oml studio`.
- A warning that Service Studio changed build: run `oml studio status` once after starting it, so oml learns which tools work.
- `publish` or `references` cannot connect: start the MCP server as above.
- The next start is refused with a time: oml starts Service Studio at most 3 times in 10 minutes.
- An OutSystems system application: read only, so publish and references refuse it.
- More: [Troubleshooting](troubleshooting.md).

Next: [Migration](migration.md).
