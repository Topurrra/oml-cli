# Service Studio

[Back to the guide](README.md)

Use your signed-in Service Studio session to download modules, inspect dependencies and publish approved changes. For a local export, you can [read the module](read-a-module.md) with Studio closed.

## Metadata and timings

Restart Service Studio through `oml studio start` after upgrading the add-on. A pull can reuse its own fresh module list for up to 30 seconds, within the cache lifetime. A new listing, account change or invalidation prevents reuse. Concurrent refreshes of the same metadata for the same account share one server call. Downloads still verify the published version.

Run `oml studio performance` to see recent call counts, averages, p95, maxima and cache counters. Use `--history` for individual timings or `--reset` to clear measurements while keeping cached data. The most recent 60 timing records can include both a tool and the server operations it called. Their durations overlap.

In the dashboard, open **Settings → Service Studio and library**. Enter an **Application prefix** and leave **Studio metadata prefetch** on **Use prefix**, the default. A blank prefix keeps prefetch inactive. The same prefix also limits which applications `oml studio pull --all` downloads. Choose **off** to keep that filter without background reads. Existing projects with an explicit `off` keep that choice.

The equivalent CLI settings for an example project are

```sh
oml config set project.prefix Orders
oml config set performance.prefetch project
```

After a Studio command checks the connection, the bridge waits for three seconds without foreground bridge requests. With one signed-in environment it warms the module and application lists, then version metadata for up to three modules in matching applications. Previously accessed versions take priority. It stops between requests if foreground work resumes. Prefetching can add server traffic. It never downloads module files. Checking `oml studio performance` or `oml studio status` does not interrupt the idle period. Use `oml config set performance.prefetch off` to disable background reads.

## Download application files

Close any open Service Studio windows, then start Studio through oml.

```powershell
oml studio start
```

Sign in to the intended environment. Run `oml studio` to confirm the session before downloading files.

```powershell
oml studio pull --all --out modules
```

- For a reusable Start menu shortcut, run `oml studio setup` once. Remove the shortcut with `oml studio setup --remove`.
- `oml studio pull --all` saves every application of the environment to `modules\<App>\<Module>.oml`, plus extensions as `<App>\<Extension>.xif`. A manifest lets the next run download only what changed. OutSystems' own applications are left out of `--all` unless you name them.

Other options: `oml studio pull --app Orders --out modules` for one application, and `oml studio pull <Module> --out file.oml` for one module. `--version N|published|latest` picks a version.

### Pull after an in-place edit

After editing a tracked file with `oml apply`, publish **that file** with `oml publish <file.oml>`.
On the same machine and user account, the next `oml studio pull --app` or `--all` can refresh
the file when the server returns a newer published version. If Studio serialized the module
differently, the pull saves the local file beside it as a unique `.bak` and reports the backup
in `files[].backup`. Identical downloads need no replacement.

Later edits stay protected. A manual Studio publish, a publish by module name alone or a
publish with an older CLI leaves no file digest to check. If the bytes differ, pull into a
separate folder and compare before replacing anything. This recovery also applies when
the local publish record is missing or the download cannot confirm a newer publication.

## Read the result

For a tracked module with local edits, `skipped[]` includes `locallyModified: true`,
`baselineVersion` (the last version pulled) and `remoteVersion` (the version Studio
returned for this pull). Unknown versions are omitted. When both versions are known
and differ, the reason is `Local and remote changes detected`. Otherwise it is
`Local changes detected`. An untracked file has no baseline and carries no edit flag.

`oml studio` says whether Service Studio is ready and which modules are open. `oml studio status` says which oml add-on tools work with your Service Studio build, and exits 1 when some are off.

## Read the environment

| Question | Command |
|---|---|
| Which applications and modules exist? | `oml studio apps`, `oml studio modules --app Orders` |
| Which versions does a module have? | `oml studio versions Orders_CS` |
| Who uses this module or element? | `oml studio consumers Orders_CS --element Order` |
| Where is this element used? | `oml studio uses Order` |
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
- `oml references Orders_CS` runs Refresh All. On MCP contract 5, use
  `oml references Orders_CS --producers Customers_CS,Products_CS` to refresh only
  those existing dependencies. Other producers and broken references stay untouched.
  Finish any edit session first. Check `result.unmatchedProducers` if the command exits
  with code 1. A server without the filter cannot run a targeted refresh.

`publish`, `references` and `pull` use Service Studio's own MCP server (`oml pull` needs it too). Start it in Service Studio with **Edit, then MCP Server, then Start MCP server**. `oml doctor` warns when it is off. The first time (and after Service Studio restarts) it shows an Approve dialog for 'oml-cli' in Service Studio: a person must click Approve, and oml waits up to 5 minutes. If it was missed, click Approve and run the same command again.

These commands change an environment or a module, so they need your clear yes. From an agent, they go through the gated step of [oml mcp or code mode](mcp-vs-cli.md), where you approve each call. An agent cannot open a file in a new Service Studio on its own. You can allow that for a time with `oml studio permit --until <time> --environment <host>` in your own terminal (24 hours at most).

## Troubleshooting

- "oml studio does not answer": Service Studio is not running with oml's add-on. Close it, run `oml studio start` (or use the shortcut), sign in, then run `oml studio`.
- A warning that Service Studio changed build: run `oml studio status` once after starting it, so oml learns which tools work.
- `publish` or `references` cannot connect: start the MCP server as above.
- The next start is refused with a time: oml starts Service Studio at most 3 times in 10 minutes.
- An OutSystems system application: read only, so publish and references refuse it.
- More: [Troubleshooting](troubleshooting.md).

Continue with [Migration](migration.md).
