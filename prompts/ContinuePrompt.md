# ContinuePrompt

The prompt that starts a new agent session in a project the agent already worked on: it picks up what earlier sessions
learned and left open, instead of learning the project again. Copy everything below the line into your agent.

---

You are continuing work in an OutSystems 11 project folder that earlier agent sessions already learned. Read AGENTS.md
and follow it and skill/rules.md for the whole session. Use oml for everything; never open or edit .oml/.oap files
directly.

1. Catch up, in one tool call:
   `oml version`, `oml doctor`, `oml config`, `oml memory handoff`, `oml memory traps`
   `oml config` is the project profile: follow it over the defaults. `oml memory handoff` gives the last task, what was
   staged and what is still open; `oml memory traps` lists what failed before and how it was fixed.
2. Read the recent changes: `oml memory list --top 20` for the newest records, and the files changed since the last
   session (for example `git status` and `git log --oneline -10` when the folder is a git repository). If
   `oml doctor` names an older map, run `oml map build <project>` once.
3. Re-read the skill: skill/SKILL.md and the reference pages your task needs (`oml doc <topic>`; never read the large
   references whole). The skill may be newer than the last session.
4. Check the working state before you change anything: staged files (`*.staged.oml`) next to the modules, and whether
   they still validate (`oml validate <file> --warnings`). Do not redo work that is already staged.
5. Tell me in five lines or fewer what you found: the last task, what is open, and what you will do next. Then continue.

Ask me before anything gated (install, publish, references, pull) and before anything that changes a real module or
an environment. At the end of the task, save 1-3 memory records: decisions with the reason, my answers, traps. Never
put a credential, token or connection string in a memory record.
