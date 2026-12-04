# oml studio: oml inside Service Studio

oml's part that runs inside Service Studio. It gives `oml studio apps`, `modules`, `versions`, `consumers`, `search`,
`deps` and `pull` the OutSystems 11 environment Service Studio is signed in to, with Service Studio's own session: no
login, no server API permission, no database. It started from the Service Studio add-on of `o11-mcp` (a fork of
OutSystems `outsystems11-mcp`, MIT; see THIRD-PARTY-NOTICES.md at the repository root) and is part of oml now: it ships
in oml's release zip (`bin\studio`) and has oml's version (`../src/Directory.Build.props`, read through
`src/Directory.Build.props` here). The user commands are in `skill/reference/commands.md` (oml studio inside Service
Studio). Class and namespace names (`ServiceStudioBridge`) and the DLL names stay from where it started.

It is a .NET startup hook. `oml studio start` starts Service Studio with `DOTNET_STARTUP_HOOKS` naming the loader
(`ServiceStudioBridge.Hook.dll`, .NET Standard 2.0, which any .NET app can load) for that one process only, never with
`setx`; the loader loads the add-on (`ServiceStudioBridge.dll`, .NET 10) only inside Service Studio's main process, and it
serves MCP on `http://127.0.0.1:48720/mcp` (far from Service Studio's own MCP server, 41820 and up). `oml studio setup`
adds a Start-menu shortcut "Service Studio (oml)" that does the same. Every call goes through Service Studio's own server
connection: its login and services, the ones its *Open from environment* and *Manage Dependencies* dialogs use. It never
sees a password or a session secret.

## Files

| Path | What |
| --- | --- |
| `src/` | The add-on (`ServiceStudioBridge.csproj`): MCP server (`McpServer.cs`), tools (`Tools.cs`), Service Studio access (`Studio*.cs`), the write tools' guard (`Studio.Guard.cs`), the flow layout (`Layout/`, see `LAYOUT.md`) |
| `src/Hook/` | The startup hook loader (`ServiceStudioBridge.Hook.csproj`) |
| `tests/smoke.ps1` | Offline: the hook in a fake process named ServiceStudio, the HTTP and MCP surface, argument checks (regress unit `studio-addin-smoke`) |
| `tests/servicestudio-check.ps1` | Loads the installed Service Studio's assemblies next to the add-on, without starting it: every capability resolves (same unit) |
| `tests/fake-host/` | The fake ServiceStudio.exe (also used by `tests/studio-addin-check.ps1` for `oml studio start`) |
| `tests/bulk-roundtrip.ps1`, `tests/measure.ps1` | Live, read only, against a running Service Studio with oml studio: bulk download and consumers; call times |

`dotnet build src/OmlCli.csproj` builds both projects (project references that oml never loads) and copies them into
`studio\` next to `oml.exe`; `dotnet publish` puts them in the publish folder's `studio\` (release.ps1 checks they are
there, with oml's version). `oml studio start` copies them from there into `%LOCALAPPDATA%\oml-cli\studio\bin\<version>`
before it starts Service Studio, so a running Service Studio never locks oml's own folder. It references no Service
Studio assembly: every member is looked up by name when a tool runs.

## Data folder

`%LOCALAPPDATA%\oml-cli\studio`, or `OML_STUDIO_HOME`: `token` (the bearer token, an ACL granting only the user),
`config.json` (`port`, default 48720; `cacheSeconds`, default 300, 0 keeps nothing; both read at start), `studio.log`,
`downloads` (the default `outputDir`), `bin\<version>`. `OML_STUDIO_DISABLE=1` in Service Studio's environment keeps it
off for that start.

## Tools

| Tool | What it returns |
| --- | --- |
| `status` | `OmlStudio` (oml's version) and Service Studio's, each window's module, environment and user, Capabilities, the prompts it answered, tabs and windows, what it keeps (`Cache`) and call times (`Timings`) |
| `listApplications` | Applications and their modules, with Studio's own ownership flags |
| `listModules` | Modules: kind, application, current version, last upload, and Studio's own ownership flags |
| `getModuleVersions` | A module's version history: number, uploader, time, comment, which one is published |
| `getConsumers` | Modules that reference a module, each with its application; several in one call (`modules`) |
| `getElementConsumers` | Modules that reference one public element, as *Find Usages in all Modules* lists them first; on request each one's usage count, also of a static record, attribute or entity action. Several elements in one call (`elements`), without counts |
| `searchPublicElements` | Public elements, as *Manage Dependencies* searches them |
| `getApplicationDependencies` | An application's dependencies on other applications |
| `getApplicationApi` | What an application exposes (public elements per module, with descriptions), who uses it (`ConsumedBy`), what it uses (`Consumes`: asks its dependencies and the system applications, then those whose ownership Studio could not tell, until a deadline), its details and live URL. The server's GetApplicationConsumedAPI leaves applications out, so both lists are completed from getApplicationDependencies (each other application asked; one deadline for both lists): such a row has `FromDependencies` and an `ElementDetail` instead of `Modules`; a system application, which no dependency lists, is completed from Studio's module consumers (`FromModuleConsumers`); consumers not in the application list are `Listed: false`; module rows of one consumer are merged (`ConsumingModules`); ServiceCenter has `ShownAs` (System). `Notes` for what the elements lack and what was added; a part the server did not answer is named under `Problems` |
| `listChanges` | What was published since a date, newest first (module, application, version, who, when, commit message; `ListCommits`, else each module's latest upload), and the developer operations Service Studio reports |
| `forgetKept` | Drops what it keeps (below) that was fetched before a time: oml calls it after its own publish or LifeTime deploy, which oml studio cannot see |
| `listReferenceable` | The producers a module can reference, with signature hashes |
| `downloadModule` | A module's OML file, published, latest or any version number, and its path |
| `downloadModules` | Many modules' OML files in one call into `<outputDir>\<Application>\<Module>.oml`, fetching only what changed (the manifest `oml-studio.json`, oml studio pull's) |
| `getFlowLayout` | Read only: where every node and comment note of an open module's logic flows sits (`X`, `Y`, kind, name, targets; a note's text, links and estimated size). The model holds no width or height, so those are null |
| `openModule`, `closeModule`, `closeDialog` | Open a module in a tab, close a tab (refuses unsaved changes unless told to discard them), close a dialog whose close answer commits nothing |
| `addDependency`, `layoutFlows`, `convertModule`, `setReferenceTenantIdentifier` | Change a module open in Service Studio, unsaved |
| `uploadModules`, `createApplication`, `updateApplication`, `createModule`, `cloneModule`, `moveModule` | Upload new versions without publishing; create or change applications; create, clone or move modules |

oml calls only the read tools and the downloads. Every result says which environment it came from. When Service Studio
is signed in to several environments, the tools ask for `host` instead of guessing.

## oml never changes an OutSystems application

`listApplications` and `listModules` carry `StudioFlags`: the ownership predicates Service Studio itself applies, as it
names them (`OutSystems.RuntimeCommon.Constants`' `bool(ObjectKey)` methods, local lookups in key sets Studio ships, the
ones its *Open from environment* list uses). Applications: `IsSystemApplication` (the system ones Studio hides),
`IsReadonlyApplication` (the OutSystems-owned ones it greys), `IsHiddenCloudApplication`,
`IsOutSystemsComponentsDistributedViaForge`. Modules: `IsSystemESpace`, `IsSystemComponent`, `IsProtectedESpace`,
`IsProtectedModule`, `IsProtectedExtension`, `IsReadonlyESpace`, `IsContentESpace`, `IsHiddenCloudModule`,
`IsOutSystemsNowComponents`, `IsCloudComponent`. Only the true ones are listed: `[]` is the user's own; `null` means
Studio's predicates couldn't be read (`status`, `Capabilities.Ownership`).

The tools that change a module or an application refuse one whose flags (the module's, or its application's) are not
empty, with oml's own message ("X belongs to Y, an OutSystems application: oml never changes it. ..."): `addDependency`,
`uploadModules` (named modules, or every open one), `convertModule`, `setReferenceTenantIdentifier`, `layoutFlows`
(not with `dryRun`), `updateApplication`, `createModule` (its application), `cloneModule` (the application the clone
goes into: a copy of an OutSystems module in an application of the user's is what the message suggests), `moveModule`
(the module and the target). Independent Modules (key `00000000-0000-0000-0000-006f74686572`) is the user's. Unknown
flags refuse nothing. oml's own list (`src/Data/platform-apps.json`) is the same rule outside Service Studio.

## What it keeps between calls

The module list, the applications, the public elements, a module's versions, a consumer list and an application's
dependencies are fetched once and kept for 5 minutes (`cacheSeconds`): the server takes seconds to send them. A result
says its age in `CacheAgeSeconds` (null: fetched by this call), and oml prints it as `cacheAgeSeconds`; any read tool
takes `refresh: true` (`oml studio ... --refresh`); a tool that changes the server drops what it kept, and `forgetKept`
drops what was fetched before a publish oml made (what was fetched since stays, so a partial answer's next call gets further).
`listReferenceable` is always fetched, `downloadModules` always asks which version is published, and `oml studio pull`
always reads the module list fresh. Nothing of this is written to disk.

## Bulk work

`downloadModules` (applications, modules by name or key, or `all`) downloads four at a time, as Service Studio's own
*Find Usages in all Modules* does (`workers`, up to 8). With `changedOnly` (the default) a module already at the version
asked for, its file there as downloaded, is left alone; a module that moved application has its file moved; a file the
manifest doesn't account for, or that changed since, is never overwritten (`skipped`); an extension or a module never
published is `skipped` with the reason. On a 175-module environment the first run took 96 s for 140 modules (287 MB),
a repeat 28 s for none. `oml studio pull --app/--all` calls it once with the modules that need a download, into a
staging folder it removes, and keeps its own manifest (same file, same format). `getConsumers` with `modules` and
`getElementConsumers` with `elements` answer for several in one call (8 modules: 3.4 s against 18.3 s one by one). A
run still going after about 45 s returns `Status` `Downloading` or `Searching` and a `Job` id: calling again with only
`job` collects it (oml does).

## Safety

- Never saves or publishes a module; no deletes. `closeModule` refuses unsaved changes unless `discardChanges` (only
  when the user says so); `moveModule` refuses an application's last module.
- Acts as the user Service Studio is signed in as, nothing more; never on an OutSystems application (above).
- 127.0.0.1 only, a bearer token only the user can read, requests with an `Origin` header (web pages) or a foreign
  `Host` refused. The only process it starts is `icacls`, once, to set the token's ACL.
- Writes only where it is asked: `downloadModule(s)` write OML files (and the manifest) into the folder given.
- Fails soft: a Service Studio update that renames something makes that tool answer with an error; Service Studio
  still starts. `studio/tests/servicestudio-check.ps1` says which capabilities resolve with the installed build.
- Leaves other apps alone: the loader targets .NET Standard 2.0, returns at once anywhere but Service Studio's main
  process, and `oml studio start` sets the variable for that one process only.

## Versions and updates

The version is oml's. oml compares the running one's (`status` → `OmlStudio`; an add-on from before oml named it
`Bridge`) with its own: an older one still answers, with `studioVersion` and a `next` that says to close Service Studio
and start it again with `oml studio start`; a tool or argument it lacks is worked around (one call per module) or named
(`missingTool`). After a Service Studio update run `pwsh -NoProfile -File studio/tests/servicestudio-check.ps1`.

## Tests

```powershell
pwsh -NoProfile -File studio/tests/smoke.ps1                 # offline, about a minute
pwsh -NoProfile -File studio/tests/servicestudio-check.ps1   # the installed Service Studio, not started
pwsh -NoProfile -File tests/regress.ps1 -Only studio-addin-check,studio-addin-smoke
pwsh -NoProfile -File studio/tests/bulk-roundtrip.ps1        # live, read only: a running Service Studio with oml studio
```

`tests/studio-addin-check.ps1` checks oml's side against a mock (`tests/studio-addin-mock.ps1`) and `oml studio start`
with the fake ServiceStudio.exe, which loads the real add-on.
