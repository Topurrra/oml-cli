# Learn a project: oml vs the OutSystems MCP

The task: an agent learns an OutSystems 11 application it has never seen and saves what it learns. Nothing is changed.
Same application, same model, same effort, one fresh session per side. Run on 2026-11-30 with Claude Haiku 5.5 (medium
effort), Service Studio 11.55.98, the OUIAI application (5 modules: OUIAI, AI_Chat, AI_Core, MCP_API, MCP_Core).

## oml side

A folder made by `oml create <project> --in <App>.oap`. The prompt is [FirstPrompt.md](../../../prompts/FirstPrompt.md), everything
below its line, unchanged.

## OutSystems MCP side

A clone of [OutSystems/outsystems11-mcp](https://github.com/OutSystems/outsystems11-mcp) (the run used commit 5ded562),
with its skill `servicestudio-mcp-oml` available to the agent and Service Studio's MCP server registered
(`http://127.0.0.1:41820/mcp`). Service Studio started the normal way (not with `oml studio start`), the same modules
open, Edit > MCP Server > Start MCP Server; the person approves the access prompt when the agent asks. oml is not
reachable from this side (not on PATH, no oml MCP server). The prompt, below its line:

---

You are working with OutSystems 11 modules that are open in Service Studio, through Service Studio's MCP server
(`servicestudio`). Read AGENTS.md in this folder first, then `servicestudio-mcp-oml/SKILL.md` fully, and follow them for
the whole session; read the `servicestudio-mcp-oml/reference/*.md` file that fits a step when you get to it. Use only the
`servicestudio` MCP tools, the skill and its examples, and your own file tools. Do not use oml or any other OutSystems tool,
and never open .oml or .oap files directly.

Goal of this session: learn this project and save what you learn. Do not change any module: no `omlMerge`, `omlReset`,
`omlRefreshReferences` or `omlPublish`, and no `applyModelApiCode` that saves. The skill's probes that throw before
saving are allowed, with the edit sessions they need; give the Beta notice the skill asks for.

The modules open in Service Studio make up one or more applications (typically one main application plus shared
components). Do not assume names or counts; find them with the steps below.

Save tokens: use the skill's one-probe inventory instead of one getter per element, and stop reading when you can answer
the questions in step 7.

Steps:

1. Check the setup, as AGENTS.md says: the MCP contract from the server's instructions, then `createSessionToken` once
   (tell me to approve it in Service Studio first), then `listOpenModules` (`listApps` on contract 1). If no module is
   open or the server does not answer, stop and tell me.
2. See the whole project: run the inventory probe (`servicestudio-mcp-oml/examples/ProbeModuleInventory.cs`) on each open
   module, in its own edit session. From it, work out the applications, modules and layers, the entry points (exposed API
   methods, timers, processes, screens with their actions), which actions write and read each entity, and what the
   modules expose to each other.
3. Learn how it works: pick the 5-10 most important flows from the entry points, then what they call. Read them with the
   skill's read tools (`getServerAction`, `getScreen`, and the others it names). Keep one short line per flow (its main
   nodes in order).
4. Only for what the inventory does not show: entity attributes, site properties and roles (`getDataModel` on a small
   module, or a narrower probe on a large one).
5. Read the requirements, if the project has them: the documents in `docs-req/`, with your own tools. Note which
   document describes which module or flow.
6. Find risks, high severity only: `getValidationMessages` on each module, and what the flows you read show (queries in
   loops, missing permission checks, and the like).
7. Save what you learn, one fact per line, 20 to 40 lines in all, in FACTS.md in this folder (what each application and
   module is for, how a request flows through the main application, how shared components are used, the important
   entities and who writes them, anything surprising or fragile). Then write LEARNING.md in this folder:
   - the application in one paragraph
   - a table of modules: layer, purpose, key elements
   - the main flows step by step
   - external APIs and what they exchange
   - the requirement documents, if any, and which module or flow each describes
   - risks and open questions for me
   Keep it short and factual, citing element names. End every edit session you started. Then show me FACTS.md.

Ask me when something is unclear instead of guessing.
