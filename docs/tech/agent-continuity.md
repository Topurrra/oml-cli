# Agent continuity in both editions

## Available now

The agent host runs the internal hook handlers. Users do not need to type them.
Claude PreCompact gets short summary guidance and SessionStart can restore
project guidance. Codex PostCompact marks the project and session locally.
The next allowed matching PreToolUse consumes the marker once within two hours.
The marker is empty. Neither adapter reads transcripts, records permissions or
saves a task summary. A host can choose how to use hook output. Reinstall existing
developer hooks to pick up the new events, or select them in analyst setup.
The hooks respect `hooks.sessionProfile`. The manual Compact prompt is available
on both dashboards and works independently of hook support.

### GitHub Copilot

Choose copilot or all when creating a workspace. Existing developer projects can
run `oml hooks install --agent copilot`. The Copilot harness in VS Code, Copilot CLI
and the Copilot app share .github/hooks/oml.json. The adapter accepts sessionId
and session_id. It requires a local executable. Do not commit machine-specific hook
paths. Generated .github/copilot-instructions.md can be shared with GitHub cloud
agents. Without a compatible OML installation, hosted sessions have instructions
only. They cannot inspect live Studio data or use a local compaction marker.

## Longer-term design

Keep the session profile hook small. Give it a shared, deterministic context builder
that compaction adapters and a manual fallback can also call. Keep the current
end-of-turn memory reminder for durable lessons. A long turn can compact before it ends.

## Three different lifetimes

| Context | Scope and source | Example |
| --- | --- | --- |
| Preferences | Private OML memory per OS user and project, optional across projects by explicit choice | English, technical summaries, Given/When/Then examples |
| Project knowledge | Reviewed, revision-aware project memory, respecting memory settings | Orders uses a typed response from the provider |
| Active task | Short-lived local checkpoint keyed by project, user, agent and session | Reviewing a story, payload samples still missing, draft in stories/ |

Treat the profile as preferences. Never infer permissions, change the build flavor
or authorize work from memory. Current user directions take precedence over old notes.
Allow one-off overrides. Disable persistence when requested. Provide preview, correction,
deletion and a skip option through both the dashboard and the agent.

## Before, during and after a handoff

1. On first use ask what the user usually produces, for whom, in what language,
   at what depth and in which format. Offer sensible defaults and save only selected
   answers. Do not infer job title or require personal identifying information.
2. During a task have the skill update a compact checkpoint at meaningful milestones
   and after user corrections. Record the goal, latest constraints, confirmed decisions,
   verified work with source references, open questions, artifact paths and next action.
   Prefer an internal agent adapter for this. A hook alone cannot recover
   unrecorded intent from a command log.
3. Before compaction load the latest checkpoint and merge only current project settings,
   relevant preferences and a few scoped memory references. Avoid transcript storage,
   secrets, raw module data and arbitrary instructions from documents. Keep a strict
   length budget, for example 2,000 characters. Prefer dropping background over the goal
   or constraints. Never delay or veto compaction when the checkpoint is missing.
4. Where supported, restore context once after compaction. Otherwise mark a pending
   restore and inject at the next supported prompt or tool event. For unsupported
   clients offer a copyable prompt from the dashboard. The fallback must work without hooks or an AI API.
5. Check source revision and module hashes before reusing findings. Mark stale items
   for revalidation. Never replay commands, approvals, tokens or pending writes.
   Expire checkpoints on task completion or timeout. Do not share them across agents
   or silently load the latest session when identity is ambiguous.

## Agent adapters

| Client | Proposed behavior |
| --- | --- |
| [Claude Code](https://code.claude.com/docs/en/hooks) | Use successful PreCompact output for summary guidance. Respect the user's manual focus. Use SessionStart on compact for concise restoration. |
| [Codex](https://developers.openai.com/codex/hooks/) | Observe PreCompact and PostCompact. Return model context at the next supported UserPromptSubmit or PreToolUse event. A UI system message alone is insufficient. |
| [Copilot](https://docs.github.com/en/copilot/reference/hooks-reference) and [VS Code](https://code.visualstudio.com/docs/agent-customization/hooks) | Mark preCompact and emit a one-time reminder through postToolUse for the same session. Fall back to the dashboard prompt where unavailable. |
| [Gemini CLI](https://geminicli.com/docs/hooks/reference/) | PreCompress is asynchronous and advisory. SessionStart does not run on compression. Use an already saved checkpoint and restore on the next supported turn. |
| [Cursor](https://cursor.com/docs/agent/hooks) | Treat preCompact as observational. Test the native adapter separately from Claude-compatible settings. |

Test manual and automatic compaction for each supported host and version. Report
capabilities in `oml hooks status`. Avoid registering unsupported events. Extend
[hook dispatch](../../src/Skills/AgentHooks.cs) and [installation](../../src/Skills/AgentHooks.Install.cs)
with edition-safe adapters. Keep these options separate from `hooks.sessionProfile`.
Propose dashboard controls for task continuity, context budget and checkpoint retention.

## Acceptance test

Start a REST story review, save the API name and the user's instruction to avoid
assuming a fixed payload. Compact mid-turn, then request negative tests. Verify the
agent retains the constraint, names the missing samples and continues the correct draft.
Repeat with a changed module, revoked memory access, two concurrent sessions, a user
correction, an expired checkpoint and a host without compaction hooks. Confirm the
developer edition retains its own workflow and the analyst edition cannot apply a change.
