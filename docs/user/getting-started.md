[Back to User Guide](README.md)

# Getting Started (First 10 Minutes)

New to the command line? You do not need to memorize commands to use **oml**. This guide walks you through your first setup, creating a project, pulling your OutSystems 11 modules from Service Studio, and making your first safe change with an AI coding agent.

---

## 1. Before You Start (2 minutes)

You need **Windows** and **Service Studio 11** installed on your PC.

1. Install **oml** (pick one):
   - **With .NET:** open PowerShell and run:
     ```powershell
     dotnet tool install --global oml
     ```
   - **From a release zip:** download `oml-<version>-win-x64.zip` from Releases, unzip it, and add the `bin` folder to your Windows `PATH`.
2. Open **PowerShell** (or **Windows Terminal**) and run these two commands:
   ```powershell
   oml version
   oml doctor --install
   ```
   - `oml version` confirms `oml` is ready to run.
   - `oml doctor --install` checks your environment (Service Studio 11, .NET 10 runtime, Python for `oml code`, and the Service Studio add-on) and installs or repairs any missing pieces automatically.

---

## 2. Create Your First Project (`oml create --ask`)

Instead of setting up folders by hand or remembering flags, let `oml` guide you step by step.

Go to the folder where you keep your work (for example `C:\Projects`) and run:

```powershell
oml create --ask
```

`oml` will ask a few simple questions:
- **Project name:** a short name for the new folder (for example `orders`).
- **Modules folder or source `.oml` path:** where your exported `.oml` files live today, or leave empty if you plan to pull them from Service Studio in Step 3.
- **Author name:** your name, used when `oml` creates specs and project records.
- **AI coding tool:** which assistant you use (Claude Code, Cursor, GitHub Copilot, Codex, Gemini CLI, etc.) so `oml` sets up the matching project files.
- **GitHub Spec Kit (optional):** whether to add Spec-Driven Development templates for structured planning and verification.

When it finishes, your new folder looks like this:

```text
orders/
  modules/          <- your real .oml modules and .xif extensions live here
  staged/           <- temporary copies where changes are built and checked safely
  specs/            <- JSON change specs
  skill/            <- compact OutSystems instructions for your AI agent
  prompts/          <- ready-to-copy starter prompts for your AI agent
  oml-config.json   <- per-project settings
```

> **Quick 1-line alternative:** Once you are comfortable, you can create the same project in one line:
> ```powershell
> oml create orders --in C:\Exports --author "Your Name"
> ```

---

## 3. Bring Your Modules In from Service Studio

If you already exported `.oml` files manually from Service Studio, simply copy them into your project's `modules\` folder.

To pull modules and extensions directly from your environment:

1. Run this once to add a **"Service Studio (oml)"** shortcut to your Windows Start menu (or launch it directly with `oml studio start`):
   ```powershell
   oml studio setup
   ```
2. Open **Service Studio (oml)** from the Start menu and sign in to your environment as usual.
3. In PowerShell, move into your project folder and pull one application or your whole environment:
   ```powershell
   cd orders

   # Pull one application (modules + extensions)
   oml studio pull --app "Orders" --out modules

   # Or pull every application in the environment
   oml studio pull --all --out modules
   ```

Both `.oml` modules and `.xif` extensions are saved neatly into `modules\<AppName>\`. OutSystems' own system applications (System Components, OutSystems UI, Users, etc.) are skipped automatically during `--all` so you only get your own apps. When you run `oml studio pull` again later, it only downloads what changed.

---

## 4. Prefer Clicking Over Typing? Use the Dashboard or Menu

You never have to remember commands or flags if you prefer a visual interface:

- **Local Web Dashboard (`oml dashboard`):**
  ```powershell
  oml dashboard
  ```
  Opens a local web page in your browser where you can browse modules, inspect changes and diffs, adjust `oml-config.json` settings, and copy ready-made AI prompts with one click.

- **Interactive Terminal Menu (`oml menu`):**
  ```powershell
  oml menu
  ```
  Opens a simple arrow-key menu right inside PowerShell. Every time you pick an action, it prints the exact `oml` command it runs so you learn the commands naturally over time.

See [Dashboard & Interactive Menu](dashboard-and-menu.md) for a walkthrough of both tools.

---

## 5. Start Working with Your AI Agent (Ready Prompts)

Open your AI coding tool (Claude Code, Cursor, Copilot, Codex, Gemini CLI, etc.) inside your project folder (`orders`).

To get the best results without writing long instructions from scratch, use the **Ready Prompts**:
- Open `oml dashboard` -> **Work with agents** -> **Ready prompts** (or open the files directly in `prompts/`):
  - **Day 1 (first session):** copy **`prompts/FirstPrompt.md`** — teaches the agent your project layout, builds the architecture map, and checks the environment.
  - **Every next session:** copy **`prompts/ContinuePrompt.md`** — resumes cleanly using your saved project memory and architecture map.
  - **After upgrading `oml`:** copy **`prompts/PromptAfterUpdate.md`** — refreshes the project's `skill/` files and settings.

When you give your agent a feature or fix to build, include four things:
1. **Which module** to change (e.g., `modules\Orders\Orders_CS.oml`).
2. **What to add or change** (e.g., an attribute, entity, or server action).
3. **Which existing elements to reuse** (`Module.Element` names from other modules).
4. **What not to touch** (for example, "do not publish yet" or "keep existing public actions unchanged").

---

## 6. Review and Safely Install Changes

`oml` is built with a safety net so your real `.oml` files are never damaged:

1. **Staged first:** When an agent (or you) runs `oml apply`, changes are written to a copy inside `staged\`, never directly over `modules\`.
2. **Review in plain English:** Before accepting a change, inspect what changed:
   ```powershell
   oml review modules\Orders\Orders_CS.oml staged\Orders_CS.oml --out review.html
   ```
   Or open the diff directly inside `oml dashboard`.
3. **Install when ready:** When the review looks right, install the staged file over your module:
   ```powershell
   oml install staged\Orders_CS.oml modules\Orders\Orders_CS.oml
   ```
   `oml install` checks that the staged module has **zero validation errors** and saves an automatic backup before replacing the file.

> **Production database protection:** `oml` automatically refuses destructive database edits—such as deleting an existing entity or attribute, changing an attribute's data type, or renaming an attribute—and prints the exact manual step to do in Service Studio instead.

---

## 7. Everyday Cheat Sheet

| Command | What it does |
|---|---|
| `oml doctor --install` | Checks your PC setup and installs any missing pieces. |
| `oml create --ask` | Creates a new project folder step by step. |
| `oml studio setup` | Adds the **Service Studio (oml)** Start-menu shortcut (run once). |
| `oml studio pull --all --out modules` | Downloads all your `.oml` and `.xif` files (and only changes next time). |
| `oml dashboard` | Opens the local web UI for browsing modules, settings, diffs, and prompts. |
| `oml menu` | Opens the arrow-key terminal menu and shows every command it runs. |
| `oml inspect <file> --human` | Shows a readable summary of a module's entities, actions, and screens. |
| `oml review <old> <new> --out review.html` | Builds a plain-English HTML diff of your changes. |
| `oml install <staged> <target>` | Validates and safely replaces the module, keeping a backup. |

---

## 8. Where to Go Next

- [How oml Works](how-oml-works.md) — deeper look at the `inspect -> apply -> review -> install` loop.
- [Dashboard & Interactive Menu](dashboard-and-menu.md) — visual walkthrough of the web UI and terminal menu.
- [Saving Tokens with AI Agents](saving-tokens.md) — flags and tools that keep AI usage fast and inexpensive.
- [Studio, Safety Rules & Migration](studio-safety-and-migration.md) — environment checks, production safety rules, and Traditional Web -> Reactive migration.
