# PromptAfterUpdate

After you update oml, run `oml skill refresh` in each project first: the project's `skill/` and `AGENTS.md` become this
oml's (an edit you made to them is replaced; files only the project has stay). Then give your agent the prompt below
once. It learns what is new and saves it, so later sessions use it without reading the whole command reference. Each
version has its own section, newest first; the agent reads only the sections newer than the version it used before.
Copy everything below the line into your agent.

---

oml was updated. Do not change any module in this session.

1. Run `oml version`. Then find which oml versions this project already learned, in one `oml code` program:
   `return sorted({r["text"].split(":")[0] for r in helpers.oml.read("memory", "list", "--kind", "fact", "--top", "200").get("records", []) if r.get("text", "").startswith("oml 2.")})`
   (each saved note starts with `oml <version>:`).
   Read only the sections below for newer versions, up to the installed one.
2. For each new command in those sections, run its `--help` once.
3. Save each "Note" line of those sections twice, in one `oml code` program (write it in `.oml/code/oml-update.py`):
   - in the project's oml memory: `helpers.oml.write("memory", "add", "<note>", "--kind", "fact", "--tags", "oml-update,<version>")`
     for each note, where `<note>` is the text after "Note: " (it starts with `oml <version>:`);
   - in your own memory too, if your tool keeps one.
4. Tell me in five lines or fewer what is new and when you will use it.

## 2.2.2

- Note: oml 2.2.2: oml never cuts what it returns: every list, description, expression and SQL statement comes back
  whole, in `oml code` too (a program's result and what it prints). Only a limit you ask for (`--top`, `--limit`,
  `--max-chars`) leaves something out, and it says what. Never assume a result was cut.
- Note: oml 2.2.2: `oml map brief` shows a whole project in one call (entry points, screens and their actions, who
  writes and reads each entity, names in several modules, `next` commands); `--module <Name>` narrows it. Start there
  before reading flows. `flow` on a screen names its flows, the OnReady/OnInitialize handler first.
- Note: oml 2.2.2: `oml doc warning <rule>` explains an `oml check` rule (query-in-loop) as well as a validation id.
- Note: oml 2.2.2: `oml tidy <module.oml> <staged.oml> [--flows A*,B]` redraws flows in the developers' style with no
  spec file. Use it when the user asks to clean or beautify flows. It replaces the drawing of the flows it names. Review,
  then install.
- Note: oml 2.2.2: edits keep the developer's drawing. New nodes take the place of the statement after them; only the
  rows below move. New flows and `oml tidy` are drawn whole, the same way every time. A Switch of 3 or more cases is a
  fan in a loop, a comb when each case ends in an End.
- Note: oml 2.2.2: `oml doc read <file>` turns a requirement document into Markdown (.docx, .doc, .xlsx, .xls, .xlsb,
  .odt, .ods, .rtf, .epub, .csv, .pptx). PDF and .ppt fail with "unsupported". The text comes back whole; `--out
  <file.md>` also writes it to a file.
- Note: oml 2.2.2: `oml doc --search "<words>" --in <folder>` also searches the documents in the folder, not only .md
  files.
- Note: oml 2.2.2: `oml code` programs may end with `return value`; helpers take the command as separate arguments or as
  one list; a value inside a program may be up to 64 MB. `--arg n=40` is a number; use `--arg-text` to keep text.
- Note: oml 2.2.2: `oml.many()` takes commands without the tool, `[["map", "uses", "X"], ["inspect", "A.oml"]]`.
  `inspect A.oml` returns the sections at the top; `inspect --in <folder>` returns `{"modules": [{"file", ...}]}`.
  `oml code instructions` lists what each main read returns.
- Note: oml 2.2.2: `oml spec check` without `--module` now catches a wrong output name (`GetOrder` gives `Record`), an
  assignment to a call's output, and list or record literals (`[1, 2]`, `{...}`) that Service Studio refuses. Run it with
  `--module <source.oml>` to also see the warnings apply would report.
- Note: oml 2.2.2: an Excel To Record List node's records are the node's own name: For Each over `Parse`, then
  `Parse.Current.<Column>`. There is no `.Result`.
- Note: oml 2.2.2: a block instance's input is set with `setArgs` by its name, never `set` on `Argument[n]`. After a
  delete or insert in one spec, later widget paths may have moved: write them as the module is then.
- Note: oml 2.2.2: an `.oap` holds several modules; no module command reads it. Run
  `oml app extract modules/<App>.oap modules/<App>` once and work on the `.oml` files there (`oml create --in <App>.oap`
  already did it). A command given an `.oap` says the exact extract command.
- Note: oml 2.2.2: every oml command prints JSON, also in a console (`version`, `doctor`, `check` too), and never asks a
  question. Never add `--human` or `--ask`, and never run a bare `oml` or `oml menu`: those are for people.
- Note: oml 2.2.2: follow each command's `next`. When the project profile turns `autoApprove.install` (or publish,
  references) on, that is the user's yes in advance: run the step without asking and report it. `oml config` starts with
  a short summary of what runs without asking.
- Note: oml 2.2.2: `oml studio` reads the whole environment through Service Studio's own sign-in, once the user started
  Service Studio with `oml studio start`: `studio apps`, `studio modules --app <App>`, `studio versions <Module>`,
  `studio consumers A,B [--element X,Y]`, `studio search "<text>"`, `studio deps <App>`. `oml studio pull --all --out
  modules` downloads every application into `modules/<App>/`, and only what changed on the next run: ask the user first.
  When bare `oml studio` says it is not ready, ask the user to run `oml studio start`; never start or close Service
  Studio yourself.
- Note: oml 2.2.2: OutSystems' own applications (System Components, Service Center, Users, LifeTime, OutSystems UI,
  Charts, Templates, ...) are read only. apply and tidy in place, install, publish, references, lifetime tag and deploy
  refuse their modules (exit 2). Read them freely; put a copy of what you need in the user's own application or a new
  one. Independent Modules is the user's.
- Note: oml 2.2.2: a command the project turned off (`commands.*`, now also `commands.server` for `oml server` and
  `review --server`, off by default) is refused however it is called, `--no-profile` too. Tell the user the step to do in Service Studio,
  LifeTime or the environment. Never turn a `commands.*` setting on or edit `.oml/oml-config.json` yourself: only the
  user does that.
