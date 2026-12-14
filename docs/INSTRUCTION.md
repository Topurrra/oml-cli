# Working with AI agents and oml

oml lets any AI agent (Claude Code, Codex, Cursor, Copilot, Gemini and others) build, check and test OutSystems 11 apps safely. The agent runs `oml`; you decide what changes and what ships.

> **The one rule to remember:** agents never change your real module or an environment by themselves. They work on a staged copy and ask you before `install` or `publish`. If you allow install without asking (`autoApprove.install`), they change the module directly, after a backup, and only with no new errors.

---

## 1. Set up once (10 minutes)

| Step | Do this |
|---|---|
| Install oml | Unzip the [latest release](https://github.com/Topurrra/oml-cli/releases) and add its `bin` folder to PATH. Check: `oml version` |
| Check your machine | `oml doctor` says what is missing (Service Studio, .NET, browser) and how to fix it. |
| Start a project | `oml create falcon --in <folder of the project's .oap files>` makes a `falcon` folder with memory, the agent's skill, your modules and the application map. Start your agent in that folder. |
| Instructions for the agent | `oml create` writes `AGENTS.md` (read by Codex, Cursor, Copilot, Gemini and most others) and `CLAUDE.md` for Claude Code. |
| Guards (optional) | `oml hooks install` adds them: no reading huge references whole, no editing `.oml` files by hand, no calling the test-data API around oml. They cost no tokens. A memory reminder asks the agent once, at the end of a session that changed something but saved nothing, to keep what the next agent should know. See the table below. |
| Existing folder instead | Copy `skill/` and `AGENTS.md` in, then `oml memory init` (memory), `oml map build <project> --in <folder of .oap files>` (the map), `oml hooks install` (guards). |

**Which agents get the guards**

| Agent | Guards |
|---|---|
| Claude Code | Yes |
| GitHub Copilot in VS Code, the Copilot app and Copilot CLI (with any model, Claude included) | Yes, from the same `.claude` file. If they seem off, turn on agent hooks in Copilot's settings. |
| Cursor | Yes, from the same `.claude` file |
| Codex | Yes, after you trust the project in Codex |
| Gemini CLI | Yes |
| Copilot cloud agent (on github.com), Windsurf, Cline, Kiro | No automatic guard; the agent still follows the same rules from `AGENTS.md`. |

`oml hooks status` shows what is installed. Run `oml hooks install` again after moving oml.

The usage log is on by default and never leaves your computer. `oml learn report` turns it into lessons; `oml config set usage.log off` turns it off.

---

## 2. What you can ask for

### Development
Ask in plain words: *"Add a Customer entity with a list screen"*, *"Make Save validate the email"*. The agent then:

| Step | Command | What it does |
|---|---|---|
| Read | `oml inspect`, `oml describe`, `oml find` | Learns what the module holds before changing it. |
| Change | `oml spec check`, `oml apply` | Writes a change spec and applies it to a **new staged file**. Your module stays as it is. |
| Look | `oml browser page` | After you install and publish to DEV, the agent opens the screen, takes a screenshot and checks it. Before the publish there is no visual check: the agent reports "pending visual check". |
| Report | `oml review`, `oml dashboard --change <file.md>` | `review` shows what changed and its risks, as Markdown or HTML. The dashboard walkthrough shows an agent's change with call stacks and flow diagrams. |
| Install | `oml install` | Only after you say yes. |

### Look at the running app (what a manual tester does)
`oml browser page <url>` opens a running app and lists what the screen shows: buttons, fields, tables, messages, errors and layout problems. `oml browser run <file>` clicks, types and checks like a tester. `oml browser record <url>` writes a test from what **you** click.

### Browser automation (pay once, replay for free)
The agent tests a flow once with `oml browser run`, then saves the passing run: `oml browser run flow.json --save flow.replay.json`. Anyone replays it with `oml browser run flow.replay.json`, with no agent and no tokens. Each step has a time limit, so a slower app fails the test.

### Test scenarios after every task
After a task, the agent offers `oml test scenarios <source.oml> <staged.oml>`. It lists what to test, from the model:
- **BDD** (Given / When / Then) for every public action the task created or changed. `oml test bdd` builds the BDDFramework tests.
- **Browser scripts** for every changed screen: one scenario per path through each button, with a ready `<Screen>.browser.json` to run.

### Seeing the database (dev only)
Agents cannot see what was saved. `oml test data module` builds a small dev-only module that works through your module's **wrapper actions** (Create, Get, Update, Delete of an entity; the developer or the agent adds a missing one, as usual). It has no table of its own, so deleting it later leaves nothing in the database. Then the agent can `create` test data, `update` it, `check` what was saved and `cleanup` exactly what it created, like a BDD test. It calls that API only through oml. Ask your team before publishing it to DEV.

### Mocks for Castlemock (or any mock server)
`oml map mock --all` writes a JSON response for every consumed API and persona, plus a checklist of which request value selects which answer. Mocks are **chained**: the CustomerId one API returns is the one the next API is asked about. Give real dev test data with `--personas personas.json`.

### Understanding a big application
`oml map build falcon --in <folder>` reads every app of a project once. Then ask:

| Question | Command |
|---|---|
| What is in this project? | `oml map overview` |
| Who uses this element? | `oml map uses GetCustomer` |
| What breaks if I change it? | `oml map impact GetCustomer` |
| Who writes and reads this entity? | `oml map data Customer` |
| Where does this API's data go next? | `oml map api CrmApi.GetClient` |

`oml architecture --in <folder>` draws the modules and their layers; `oml check --in <folder>` finds rule problems across them.

### Memory and learning
The agent saves decisions, your answers and traps with `oml memory`, so the next session does not ask again. `oml learn report` shows where agents lose time; `oml learn propose` suggests fixes that **you** accept or reject.

### Releases and environments
`oml pull`, `oml publish` and `oml references` work through Service Studio. All of them need your clear yes.

---

## 3. Tips for good results

- **Name the module and the outcome:** *"In Orders.oml, add a Cancel button on OrderDetail that asks for confirmation."*
- **One task at a time.** Ask for the review at the end and read it.
- **Answer the agent's questions.** It asks before anything risky; it does not guess.
- **Find a command fast:** `oml --help` (by area), `oml <command> --help`, `oml doc --search "<words>"`.
- **Use the dashboard if you prefer a browser:** `oml dashboard` (reports are read only; buttons show the command to run; the Settings page saves project settings).
- **Check the result yourself** with the commands below, whichever model the agent uses.

---

## 4. Check things yourself

oml answers in JSON, for agents. Add `--human` to any command for a readable view (`oml check modules\Orders.oml --human`), or run `oml config set output.format human` to always get it. Add `--ask` to be asked for what is missing (`oml create --ask`). `oml menu` shows everything readable.

| Question | Run this |
|---|---|
| Which oml runs, and which version? | `oml version` and `where.exe oml` (the first path wins; remove older copies from PATH) |
| Is my machine set up? | `oml doctor --text` |
| Are the guards and the memory reminder installed here? | `oml hooks status` (run `oml hooks install` again after moving oml) |
| Was the agent slow, or oml? | `oml learn usage --hours 12 --pretty`: per session, `omlSeconds` (oml working) and `betweenCommandsSeconds` (the agent thinking, or you away), and the slowest commands |
| Which commands fail again and again? | `oml learn usage --pretty` (`topFailures` per command) |
| What has the agent remembered? | `oml memory list` (newest first), `oml memory recall "<words>"` |
| Is the memory store healthy? | `oml memory doctor --module <file.oml>` (also checks that the elements it names still exist) |
| What changed in the staged module? | `oml review <source.oml> <staged.oml> --md review.md` |
| Is the staged module safe to install? | `oml validate <staged.oml> --warnings`, then `oml install <staged.oml> <target.oml>` yourself (a backup is kept) |
| Does the app still work? | `oml browser run <file.json>` (a saved test; no agent needed) |

Every command prints JSON; add `--pretty` to read it yourself.

---

## 5. What agents will never do

The production rules are in [skill/rules.md](../skill/rules.md). In short:
- **No data loss:** never delete entities or attributes, retype or rename attributes, or rebuild an entity; ask before other deletes, data-risk changes and data-changing SQL; report public signature changes as breaking; never weaken security.
- **No `.oml` file edits by hand:** only through `oml apply`, to a new staged file.
- **No install or publish without your yes.**

`oml apply` enforces the main rules itself and tells you the manual step when it refuses.
