# Config and gates

[Back to the guide](README.md)

Check which commands your project allows, what an agent can do automatically and which actions need your approval.

## Inspect settings and preview a preset

```powershell
oml config show --human
oml config presets
oml config preset careful --dry-run
```

- Settings live in `.oml/oml-config.json` of the project. Each project has its own. `oml config show` lists every setting with its value, where the value comes from (`default` or `project`), its choices and what it does.
- `oml config set <key> <value>` changes one setting and checks it. The dashboard has the same list under Settings, saving each change at once.
- `oml config preset <name>` sets several related settings. `--dry-run` lists the changes first. `oml config presets` lists them.

| Preset | Meaning |
|---|---|
| `careful` | The defaults. `apply` writes a staged copy. Agents ask before install, publish, references, deletes and data deletion. |
| `solo` | One developer on their own DEV. `apply` changes the module itself after a backup. Install needs no question. Still asks before publish, references, deletes and data deletion. |
| `devfast` | `solo`, plus publish and reference refresh without asking. Still asks before deletes and data deletion. |
| `readonly` | Agents read and suggest only. Install, publish and references are off. |

## Settings you will use

| Setting | What it does |
|---|---|
| `author` | The name Service Studio shows on what oml creates. |
| `ui.targets`, `ui.themes` | Screen sizes and themes agents design and test for. |
| `testing.browser` | `oml`, `agent` or `off`: who looks at the running app. |
| `output.format` | `human` makes every command print the readable view. |
| `usage.log` | `off` stops the local usage log. |
| `performance.warm` | On by default: model commands run in warm workers. |
| `docs.folders` | Folders of notes that `oml doc --search` includes. |
| `code.use`, `map.use`, `memory.write`, `memory.reminder` | Whether agents use code mode, the map and memory. |

`oml config example` prints every setting with a comment.

## Actions that need approval

Agents are told to ask first for each of these. The `autoApprove.*` settings answer yes in advance:

| Setting | What it skips the question for |
|---|---|
| `autoApprove.apply` | `apply`. On by default, because `apply` writes a staged copy. |
| `autoApprove.install` | `install`, and lets `apply` change the module itself after a backup. Off by default. |
| `autoApprove.publish`, `autoApprove.references` | `publish` and Refresh All. Off by default. |
| `autoApprove.deletes` | Deleting existing elements other than entities and attributes. Off by default. |
| `autoApprove.dataDeletion` | Test-data cleanup. Off by default. |

**Only a person at a terminal can turn one of these on.** If an agent tries, oml refuses with "only a person at a terminal does that" and prints the command for you to run.

## Switching a command off

`commands.install`, `commands.publish`, `commands.references`, `commands.pull`, `commands.studio`, `commands.migrate`, `commands.agents` and `commands.upskill` can each be turned off:

```powershell
oml config set commands.publish off
```

A command that is off is refused on every route: the command line, `oml mcp`, `oml batch`, the dashboard and the warm workers. Only a person can turn it on again.

## What is always refused

No setting changes these. See [Change a module](change-a-module.md#what-oml-refuses) and [rules.md](../../skill/rules.md):

- Deleting an entity or attribute, changing an attribute's type, renaming an attribute, recreating or copying an entity.
- Changing OutSystems' own applications.
- A gated command in `oml mcp` or `oml code` without a person's approval.

## Troubleshooting

- "would loosen a safety setting": run that `oml config set` yourself in a terminal.
- A command says it is turned off: its `commands.*` setting is off. Ask whoever set it, or turn it on yourself.
- The setting you want does not exist: `oml config show` lists the real keys.
- More: [Troubleshooting](troubleshooting.md).

Continue with [Troubleshooting](troubleshooting.md).
