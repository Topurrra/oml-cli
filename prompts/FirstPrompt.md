# FirstPrompt

The first task to give an agent in a new project made by `oml create`: it learns the project and saves what it learns, so
later sessions start with that knowledge. Copy everything below the line into your agent.

---

You are working in an OutSystems 11 project folder made by `oml create`. Read AGENTS.md first and follow it and
skill/rules.md for the whole session. Use oml for everything; never open or edit .oml/.oap files directly.

Goal of this session: learn this project and save what you learn. Download project modules as described below.
Preserve local edits. Never edit a module or run install, publish or references commands.

modules/ holds the project's modules, grouped into applications; find names and counts with the steps below.

Run setup and downloads directly. If Code Mode is unavailable, use direct oml commands for the rest of the
session too. For example, use `oml flow` and `oml check --in modules` in place of the Python examples.

Save tokens when Code Mode is available:
- A step with three or more oml calls is one `oml code` program: write it with your file tool in `.oml/code/<name>.py`
  (never through a shell), run `oml code run --json -f .oml/code/<name>.py`, and return only short lists and names.
- Other commands: several in one tool call, joined the way your shell joins them (`;` in PowerShell and bash, `&` in
  cmd.exe).
- Stop reading when you can answer the questions in step 8.

Steps:

1. Check the setup and what this project asks of you, in one tool call:
   `oml version`, `oml doctor`, `oml config`, `oml skills`, `oml memory list --top 20`
   Follow the project profile from `oml config`. Build on existing memory and LEARNING.md without duplicating facts.

   Check `oml studio status` before mapping. When the bridge is ready and signed in, use `oml studio pull` to
   download the project's applications and their modules into `modules/`.
   - If `project.prefix` is set, run `oml studio pull --all --out modules` from the project root. The CLI filters
     application names by the configured prefix or comma-separated prefixes, ignoring case.
   - If the prefix is missing or blank, ask me for the application prefix and wait for my answer. Then run
     `oml studio apps --filter "<prefix>"` for each prefix. Keep only application names that start with it,
     ignoring case. Pull each match with `oml studio pull --app "<exact application name>" --out modules`.
     Tell me to save the same prefix in `.oml/oml-config.json` under `project.prefix` for future sessions
     with `oml config set project.prefix "<prefix>"`. Leave the config change to me.
   - Never use unfiltered `--all` or `--no-prefix`. If no applications match, ask me to check the prefix.
     Report partial downloads and skipped local edits. Never force an overwrite.
   - If automatic pull is unavailable, tell me why using the actual status or error. Offer both options:
     start Service Studio with `oml studio start`, sign in and retry, or manually download the modules and
     place them in `modules/`, grouped by application. Continue with available local modules and flag any gaps.
     If there are no local modules or packages to inspect, wait for me.
2. See the whole project in one call: `oml map brief`. It gives the applications, modules and layers, the entry points
   (exposed API methods, timers, processes, screens with their actions), which flows write and read each entity, what is
   never read or never written, names defined in several modules, the consumed APIs, and `next`: the commands to run
   next. `oml map brief --module <Name>` narrows it. Only if it reports no map, pick a short project name and run
   `oml map build <project> --in modules`. Modules are `.oml` files (extensions are `.xif` files: `oml extension inspect <file.xif>`, also via `oml.read("extension", "inspect", ...)` in `oml code`); an `.oap` holds several and no module command reads it: `oml create` put its modules in `modules/<App>/` (if missing: `oml app extract modules/<App>.oap modules/<App>`).
3. Learn how it works: pick the 5-10 most important flows from the brief's entry points and `next`, then what they call.
   Read them in one program, `.oml/code/flows.py`:
   ```python
   oml = helpers.oml
   flows = oml.many([["flow", "modules/<App>/<Module>.oml", "<flow path>"], ["map", "data", "<Entity>"]])
   flows   # the last expression is the result; a program that ends in an assignment returns nothing
   ```
   Return one short line per flow (its main nodes in order). A screen has no flow of its own: `flow` on a screen names
   its flows, the one its OnReady or OnInitialize runs first. `oml code --help` lists what each read returns.
4. Only for what the brief does not show (entity attributes, site properties, roles):
   `oml inspect --in modules --recursive --own --only entities,siteProperties,roles`. For dependency problems between
   modules: `oml.write("architecture", "--in", "modules", "--json", "architecture.json", "--force")` (it writes architecture.json and
   architecture.html, so not `oml.read`), then read only `findings` from architecture.json.
5. Read the requirements, if the project has them: look for documents outside modules/ (.docx, .doc, .xlsx, .xls,
   .odt, .rtf, .epub, .csv, .pptx, .ppt, .pdf with text, .html, .eml, .msg, .txt). `oml doc read <file>` gives one as Markdown, whole
   (`--out <file.md>` also writes it to a file); `oml doc --search "<words>" --in <folder>` finds where a topic is.
   Note which document describes which module or flow.
6. Find risks, high severity only, in `.oml/code/risks.py`:
   ```python
   oml = helpers.oml
   c = oml.read("check", "--in", "modules")
   {"summary": c.get("summary"),
    "high": [{k: f.get(k) for k in ("rule", "module", "element", "title")} for f in c.get("findings", []) if f.get("severity") == "high"]}
   ```
   `oml doc warning <rule>` explains a finding (an oml check rule such as query-in-loop, or a validation message id).
7. Save to memory as you go, one fact per record, 20 to 40 records in all:
   `oml memory add "<fact>" --kind fact --module <Module> --elements A,B`
   Use `--kind decision` or `--kind trap` when it fits. Many records can go in one program with
   `oml.write("memory", "add", ...)`. Good records: what each application and module is for, how a request flows through
   the main application, how shared components are used, the important entities and who writes them, anything
   surprising or fragile.
8. Finally, write LEARNING.md in this folder:
   - the application in one paragraph
   - a table of modules: layer, purpose, key elements
   - the main flows step by step
   - external APIs and what they exchange
   - the requirement documents, if any, and which module or flow each describes
   - risks and open questions for me
   Keep it short and factual, citing element names. Delete architecture.json and architecture.html if you made them. Then show me
   `oml memory list --top 40`.

Never put a credential, token or connection string in a memory record. Ask me when something is unclear.
