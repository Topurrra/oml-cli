# Getting started

[Back to the guide](README.md)

Using the read-only edition? Follow the [analyst guide](analyst.md) for setup, dashboard prompts and examples. The steps below use the developer edition.

Create a project from an exported module and inspect it without editing the export. The examples use PowerShell and an application called Orders.

## 1. Create the project

Go to the folder where you keep your work and run:

```powershell
oml create orders --in C:\Exports\Orders.oml
Set-Location orders
```

`--in` takes a folder, an `.oap` package or an `.oml` file. You can repeat it. Leave it out if you will download the modules later (see [Service Studio](service-studio.md)). To be asked for each value instead of typing flags, run `oml create --ask`.

### Check the new folders

oml prints JSON that lists each setup step as `done` or `skipped`, and the folders it made:

| Folder or file | What it holds |
|---|---|
| `modules/` | Your `.oap` and `.oml` files, as saved. Keep these as your originals. |
| `staged/` | Staged copies of changes. |
| `changes/` | Change specs (JSON) and change walkthroughs. |
| `browser/` | Browser test scripts and saved replays. |
| `mocks/`, `scenarios/` | Mock responses and test plans. |
| `skill/`, `AGENTS.md`, `CLAUDE.md` | Instructions for AI agents. |
| `.oml/` | Project memory, the settings file `oml-config.json`, the application map. |
| `PROJECT.md` | A short note on all of the above. |

In the wizard, choose one agent, all agents or none. You can keep the instructions and skip the optional hooks. On the command line, use `--agent codex` for Codex instructions alone or add `--hooks codex` for its hooks too.

Useful options: `--author "<name>"` (the name Service Studio shows on changes), `--hooks <agent>` (install agent guards), `--speckit <agent>` (see [spec-driven development](spec-kit-sdd.md)), `--no-library` (skip the OutSystems docs), `--no-doctor`.

## 2. Check the setup

```powershell
oml doctor --text
```

Resolve setup warnings before inspecting a module. See [Troubleshooting](troubleshooting.md) for common fixes.

## 3. Read your first module

```powershell
oml inspect modules\Orders.oml --own --human
```

See [Read a module](read-a-module.md) for the rest.

## 4. Work with an AI agent (optional)

Start your coding agent (Claude Code, Codex, Cursor, Copilot, Gemini CLI and others) in the project folder. Check that your agent loads the project instructions from the file for your agent.

Ready-made prompts are in the `prompts` folder of the oml install, and on the dashboard under Agents, then Ready prompts:

- `prompts/FirstPrompt.md` for the first session.
- `prompts/ContinuePrompt.md` for every later session.
- `prompts/PromptAfterUpdate.md` after you upgrade oml.

Give a task with four parts: the module file, what to build or change, which existing elements to reuse (`Module.Element`), and what not to touch. More in [INSTRUCTION.md](../INSTRUCTION.md).

## 5. Optional graphical and terminal interfaces

```powershell
oml dashboard
oml menu
```

See [Dashboard and menu](dashboard-and-menu.md).

## Keep an existing project up to date

Open the project in the dashboard and find **Project skill and hook updates**. The default, **Auto**, updates unchanged project instructions and installed hooks on first use after an upgrade. Choose **Notify** to review changes first or **Off** to refresh manually. These settings leave your modules, drafts and memory alone.

Use **Refresh project** to apply safe changes now. If a file has local edits or oml cannot verify its original contents, it keeps the file and lists it for review. Compare those files with a fresh workspace before merging changes. Start a new agent session so it reads the updated instructions.

From a terminal, preview changes with `oml project refresh --dry-run` and apply them with `oml project refresh`.

## Troubleshooting

- `oml create` says a step was skipped: the `fix` field of that step is the command to run.
- The folder exists and has files: `oml create` never writes into it. Pick another name or `--dir`. To bring an old project up to date with this oml, run `oml project refresh` inside it (`--dry-run` lists the changes first).
- Anything else: [Troubleshooting](troubleshooting.md).

Continue with [Read a module](read-a-module.md).
