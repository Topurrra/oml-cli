# Harnesses

How the specialist agents (oml-data, oml-logic, oml-ui, oml-review) reach each harness. `oml agents install --agent <harness>` writes the files; the person runs it. Marks: VERIFIED = in the harness's public docs, read 2026-10-22; TO-VERIFY = not tested with oml yet (date of the last manual check: none). Test steps: header of `tests/agents-check.ps1`.

| Harness | File | Model | Effort | Status |
|---|---|---|---|---|
| Claude Code | `.claude/agents/oml-*.md` | `haiku` (alias: newest Haiku, not a pinned 5.5) | `effort` | VERIFIED: file, model, effort; `omitClaudeMd` left out until a load test |
| Copilot (VS Code, CLI) | `.github/agents/oml-*.agent.md` | name list, first available wins | none: the model picker | VERIFIED: file, tools, `model` list; TO-VERIFY: every name and the `(copilot)` suffix |
| Codex | `.codex/agents/oml-*.toml` | session's, or profile id | `model_reasoning_effort` | TO-VERIFY: no tool list, so read-only review rests on oml hooks |
| Gemini CLI | `.gemini/agents/oml-*.md` | session's, or profile id | none | TO-VERIFY: tools, `max_turns` |
| Qwen Code | `.qwen/agents/oml-*.md` | session's, or profile id | none | TO-VERIFY: file, tools (`edit`, not `replace`) |
| Cursor | `.cursor/agents/oml-*.md` (`--agent cursor`; also reads `.claude/agents`) | `inherit`, or profile id | none | VERIFIED: file, `readonly` |

Copilot's frontmatter has no documented effort key, so none is written. Codex, Gemini CLI, Qwen Code and Cursor run the session's model unless the person sets `agents.models.<harness>.<tier>` to an id as that harness's own model list shows it (oml invents none).

## Tiers

| Tier | Effort | Models, first available wins | Roles |
|---|---|---|---|
| cheap | low (medium on retry) | Claude Haiku 5.5, MAI Code 2 Flash, GPT-6 Luna, Gemini Hydrogen | oml-data, oml-ui |
| mid | medium | MAI Code 2, GPT-6.1 Astra, Grok 4.7, Claude Haiku 5.5 | oml-logic, oml-review |
| conductor | n/a | the session model; the strongest one you run | main session, no file |

The tiers are a suggestion, not verified. Outside Copilot only Haiku 5.5 (Claude Code) is wired; the other six models are not mapped. The rest is inherited, or comes from `oml config set agents.models.<harness>.<tier> "<id>"` (only the person sets it: `oml config set` refuses it from an agent route, `oml mcp` included) or `--model <tier>=<id>`. oml-review should run on another vendor than the workers when the harness offers one: set the `mid` id.

## Rules

- Subagents cannot start subagents. The main session is always the conductor; there is no conductor file.
- Tool lists in agent files are not a boundary. oml's gates and `oml hooks install` are: install both.
- A harness that cannot set a model or effort per agent runs the agents with what it gives. Tell the person.
- No custom agents in a harness: the conductor runs the lanes itself, one by one, with the same briefs.
