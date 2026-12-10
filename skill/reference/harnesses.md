# Harnesses

How the review agent `oml-review` reaches each harness. One agent does the work and loads `oml doc oml-data`, `oml-logic` or `oml-ui` when it needs them; only the independent review is a separate agent. `oml agents install --agent <harness>` writes the file; the person runs it. VERIFIED = in the harness's public docs, read 2026-10-22; TO-VERIFY = not tested with oml yet. Test steps: header of `tests/agents-check.ps1`.

| Harness | File | Model | Effort | Status |
|---|---|---|---|---|
| Claude Code | `.claude/agents/oml-review.md` | `haiku` (alias: newest Haiku, not a pinned 5.5) | `effort` | VERIFIED: file, model, effort; `omitClaudeMd` left out until a load test |
| Copilot (VS Code, CLI) | `.github/agents/oml-review.agent.md` | session's, or profile id | none: the model picker | VERIFIED: file, tools; TO-VERIFY: model display names, so none is written |
| Codex | `.codex/agents/oml-review.toml` | session's, or profile id | `model_reasoning_effort` | TO-VERIFY: no tool list, so read-only review rests on oml hooks |
| Gemini CLI | `.gemini/agents/oml-review.md` | session's, or profile id | none | TO-VERIFY: tools, `max_turns` |
| Qwen Code | `.qwen/agents/oml-review.md` | session's, or profile id | none | TO-VERIFY: file, tools (`edit`, not `replace`) |
| Cursor | `.cursor/agents/oml-review.md` (`--agent cursor`; also reads `.claude/agents`) | `inherit`, or profile id | none | VERIFIED: file, `readonly` |

Copilot's frontmatter has no documented effort key, so none is written. Codex, Gemini CLI, Qwen Code and Cursor run the session's model unless the person sets `agents.models.<harness>.<tier>` to an id as that harness's own model list shows it (oml invents none).

## Tiers

| Tier | Effort | Suggested models (not written) | Role |
|---|---|---|---|
| mid | medium | MAI Code 2, GPT-6.1 Astra, Grok 4.7, Claude Haiku 5.5 | oml-review |
| cheap | low | Claude Haiku 5.5, MAI Code 2 Flash, GPT-6 Luna | none now |

The tiers are a suggestion, not verified. Only Claude Code's `haiku` is wired; the rest run the session's model, or come from `oml config set agents.models.<harness>.<tier> "<id>"` (only the person sets it: `oml config set` refuses it from an agent route, `oml mcp` included) or `--model <tier>=<id>`. `oml-review` should run on another vendor than the model that did the work when the harness offers one: set the `mid` id.

## Spec Kit

oml works next to GitHub Spec Kit through the extension in `speckit/` (in the release zip). Spec Kit keeps the feature flow in `specs/<feature>/`; the extension grounds the plan in the real modules, tags tasks, and checks done. Install: `specify extension add --dev <oml folder>/speckit`. oml's JSON files stay "oml change files" in `specs/<feature>/oml/`.

## Rules

- Subagents cannot start subagents. The main session does the work and calls `oml-review` once on the merged result.
- Tool lists in agent files are not a boundary. oml's gates and `oml hooks install` are: install both.
- A harness that cannot set a model or effort per agent runs the agent with what it gives. Tell the person.
- No custom agents in a harness: review your own result with `oml review` and `oml check`.
- Old lane agent files (`oml-data`, `oml-logic`, `oml-ui`) are retired: `oml agents remove --retired` removes the unedited ones.
