# Where to improve oml-cli as an agent harness

**Recommendation** — Start with what the caller actually receives. Give each staged change a report that answers three questions. Which checks ran on these exact files? What still needs a person? What is the cheapest useful next step?

This review covers [oml-cli 2.9.1 at 7436b018](https://github.com/Topurrra/oml-cli/tree/7436b0184df9fe8a54b7bb6c1063e56889318dab), five public repositories and the MCP revision negotiated by that build. It excludes changes to Service Studio integration and OMLean. All proposed flags, structures and targets below are design suggestions.

## 1. A reproducible issue

The measurements below describe the original build. The [P0 changes](../optimization.md) correct the usage log on `optimization`. Use the historical commit to reproduce the discrepancy.

I built a temporary copy of the launcher with its Core and Studio project references and Studio copy targets removed. The C# command table, MCP server, selector and usage logging code were unchanged. The build had zero warnings and errors. `oml commands --check` reported 51 top-level commands and no catalog inconsistencies. The launcher handles 19, Core handles 25 and seven have both routes. Subcommands and options can change routing.

A real stdio connection negotiated MCP `2025-11-25`. The tool list was 4,106 bytes including the JSON-RPC response. I sent four `read` calls in one process against the built-in catalog. All were local, with isolated app data and no model calls.

| Command arguments | Returned text bytes | JSON-RPC bytes | Exit seen by caller | Logged bytes | Logged exit |
| --- | ---: | ---: | ---: | ---: | ---: |
| `commands` | 26,883 | 28,136 | 0 | 26,853 | 0 |
| `commands --select 'commands[?name=check]'` | 684 | 803 | 0 | 26,853 | 0 |
| `commands --select 'commands[?name=check].{name,mcp}'` | 63 | 168 | 0 | 26,853 | 0 |
| `commands --select bogus.path` | 108 | 209 | 2 | 26,853 | 0 |

**Why it matters.** The last call failed for the caller. `oml learn usage` counted four commands and zero failures. On the first three calls the agent asked for progressively less information. The underlying command printed the same data each time. The current log measures that earlier step accurately, but cannot show the value of selection or tell a learning system when a selector failed.

The full catalog contains about 427 times as many text bytes as the two-field reply. This compares different amounts of information. It establishes no equivalent speedup, bill reduction or model accuracy gain. The 32 KB automatic file fallback did not trigger in this test.

**Source trace.** [InProcess](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Mcp/McpServer.Run.cs#L17-L24) records stdout and exit. [Answer](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Mcp/McpServer.Calls.cs#L54-L62) subsequently selects or saves the response. [Result](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Mcp/McpServer.cs#L196-L209) serializes the envelope as text. The [MCP regression suite](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/tests/mcp-check.ps1#L1-L6) intentionally distinguishes command exit from tool refusal. An invalid selector returned `isError=false` and `exit=2`. A separate wrong-tool request returned `isError=true` and identified `write`. Existing clients may depend on this distinction.

### Reproduce on Windows

Save [Measure-OmlMcp.ps1](Measure-OmlMcp.ps1) next to this file. With PowerShell 7.4 or later, substitute the path to the build you intend to assess.

```powershell
pwsh -NoProfile -File ./Measure-OmlMcp.ps1 -Oml 'C:\Tools\oml\oml.exe'
```

The probe runs in a fresh temporary directory and leaves its own usage log there for inspection. It counts the UTF-8 bytes of `content[0].text` and each JSON-RPC response excluding its line ending. It also reads the isolated log with `learn usage`. It expects the 2.9.1 text envelope. If usage logging is disabled, the log comparison will be empty. I tested the script on the isolated launcher. I did not benchmark module operations, run the five outside projects or use live model sessions.

## 2. What is already strong

| Area | Existing capability | Most useful extension |
| --- | --- | --- |
| CLI | [CommandTable](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Cli/CommandTable.cs#L514-L550) checks inventory and usage. [Config presets](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Project/ProjectConfig.Profile.cs) set project policy. Compact JSON, human output, selectors, output files and batch execution already exist. | Ask for the effective route, required inputs and output shape of one concrete invocation without executing it. |
| MCP | [Three tools](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Mcp/McpServer.cs#L156-L194) share the command table. Warm reads can overlap. In-process writes wait for earlier reads. Batch steps are checked. [Large replies](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Mcp/McpServer.Run.cs#L143-L198) can be saved locally. | Add typed outcomes, bounded retrieval of saved results, progress and cancellation. Preserve the small tool surface. |
| Code Mode | [Parallel programs, approvals and execution IDs](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/docs/user/code-mode.md), detached runs, state, limits and [recorded replay](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/CodeHost/Host.Commands.cs#L226-L247) already exist. | Connect each execution to its user task. Report whether the resulting artifact met that task’s requirements. |
| Knowledge and learning | [Budgeted context and optional error hints](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Context/ContextInject.cs#L11-L20), project memory, hooks, `upskill`, [proposal generation](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Evolve/EvolveProposals.cs#L12-L16), [before/after analysis](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Evolve/EvolveAnalysis.cs#L253-L272) and undo. | Detect a stalled task during the run. Replay candidate advice on unseen examples before acceptance. |
| QA and collaboration | Staged copies, [combining several specifications](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Core/Specs/SpecMerge.cs#L5-L18), review, impact maps, [Spec Kit checks](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/docs/user/spec-kit-sdd.md), [AFK reports](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Afk/AfkCommand.cs#L11-L20), generated scenarios and [browser replay](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/docs/user/running-app-and-tests.md). | Combine verified facts under one change ID, retain evidence status per check and warn about overlapping edits before merge. |

**A particularly valuable distinction for QA.** [AFK verification](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Afk/AfkEvidence.Candidates.cs#L170-L209) runs review, compares findings and generates test scenarios. Its `ok` condition uses the review, error list and introduced findings. Scenario generation has its own code and notes. A generated browser test still needs execution. Likewise, replaying a Code Mode program against recorded calls establishes repeatability of that program, while a fresh check on the current staged file answers a different question.

## 3. What to borrow

### Microsoft TokenEconomizer — account for a whole task

[TokenEconomizer](https://github.com/microsoft/TokenEconomizer) learns recurring repository facts, narrows the tools presented to an agent and intervenes in repeated failure patterns. Its [cost ledger](https://github.com/microsoft/TokenEconomizer/blob/main/tokeneconomizer/ledger.py) counts the optimizer’s own spend. Its [adapters](https://github.com/microsoft/TokenEconomizer/blob/main/docs/ARCHITECTURE.md) separate session formats from the optimization logic.

**Port first.** Add one optional task ID across CLI, MCP, batch and Code Mode. Extend [UsageLog](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Shared/UsageLog.cs#L10-L20) with a separate delivery event. Record command exit, caller exit, raw and returned bytes, delivery mode, elapsed time, step ID and parent step. Count only the final agent-facing return in the agent budget. A Code Mode program that processes 100 results internally and returns a short summary must not be charged for all 100 as model input. If a harness provides actual cached, uncached and generated tokens, keep those separate from byte estimates. Respect `usage.log off`. Exclude raw arguments, module contents and credentials.

**Use the feedback.** Extend [existing retry analysis](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Evolve/Evidence.cs#L153-L183) with one live hint after repeated matching failures on unchanged inputs. Show a usable selector, a missing argument or the relevant trap. Reset on new evidence, changed files or progress. Start in observation mode and measure false alarms. Keep all three MCP tools available. Prune irrelevant documentation for the task instead.

### Cosmic Stack Mercury Agent — define what counts as finished

[Mercury](https://github.com/cosmicstack-labs/mercury-agent) is a general agent runtime. Its [completion logic](https://github.com/cosmicstack-labs/mercury-agent/blob/main/src/core/completion-verdict.ts) identifies why execution ended. Its [evaluation runner](https://github.com/cosmicstack-labs/mercury-agent/blob/main/src/eval/runner.ts) drives the real agent loop with scripted providers and recorded tool responses.

**Port the evidence check.** Extend `oml review` with an optional change report shared by AFK, Spec Kit, the dashboard and CI. Record original and staged file digests, relevant dependencies, map freshness, rules, tool version and command evidence. Keep completion, check outcomes and user approval separate. Bind a test result to its actual build or environment revision. If that link is missing, retain the result as an independent observation.

**Example** — An agent modifies a public Server Action. The report says “No new static findings. Two consumers affected. Three scenarios generated. Zero executed. Runtime checks pending.” QA can immediately choose what to test. If a required check is missing, the overall outcome stays incomplete. Changing the staged file invalidates its previous result. The report cannot install or publish anything.

### Google Research Harness² — test skill changes before adoption

[Harness²](https://github.com/google-research/harness2) runs variants of the instructions, tools and other components surrounding a fixed model. It compares behavior, combines improvements and retains lessons across tasks. The [recursion implementation](https://github.com/google-research/harness2/blob/main/harness2/core/recursion.py) and [experiment guide](https://github.com/google-research/harness2/blob/main/docs/EXPERIMENTS.md) are useful references for testing variants and isolating runs.

**Port the experiment design.** Insert a comparison between `oml learn propose` and `oml learn accept`. Test the current skill and a candidate on identical tasks. Change one item first, such as guidance on when to use `map impact --change`. Freeze the model, fixtures, limits and grader. Hold out whole applications so related modules cannot leak the answer. Preserve human review, undo and immutable approval rules.

Build on the [existing benchmark tasks](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/tests/bench/README.md) and [skill evaluations](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/tests/skill-evals/run-skill-evals.ps1#L1-L15). Offline fixtures can validate policy, routing and evidence collection. Evaluating whether a model follows changed instructions requires actual paired agent runs. Keep those opt-in with a budget. Grade the resulting artifacts independently of the agent’s narrative.

### Freefall — let the caller inspect and stop a task

[Freefall](https://github.com/walidboulanouar/freefall) operates a computer through a planner and controlled executor. Its [MCP interface](https://github.com/walidboulanouar/freefall/blob/main/src/freefall/mcp/__init__.py) separates starting work, observing status and stopping it. The [reconnect tests](https://github.com/walidboulanouar/freefall/blob/main/tests/test_task_ids_across_sessions.py) check that an old task ID never identifies new work.

**Port the lifecycle.** Reuse Code Mode’s execution IDs where possible. For a long multi-module review, show completed, pending and failed modules. One stalled worker should have a bounded wait. Cancel queued work promptly and check cancellation between safe steps. When a write may already have happened, inspect its state before retrying. If state is uncertain, ask for reconciliation. Never imply that stopping undoes a finished operation.

[Current MCP dispatch](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Mcp/McpServer.cs#L105-L153) returns early for notifications without IDs. Implement [MCP progress](https://modelcontextprotocol.io/specification/2025-11-25/basic/utilities/progress) when requested and [cancellation](https://modelcontextprotocol.io/specification/2025-11-25/basic/utilities/cancellation) for ordinary in-flight calls. Test two parallel requests, cancel one, reconnect and confirm the other result is still correct. Start with read-only operations. There is little reason to bring desktop control, voice or screen streaming into this project.

### Microsoft Agensh — coordinate work before merging specifications

[Agensh](https://github.com/microsoft/Agensh) lets workers coordinate asynchronously through a shared workspace, messages and a [board for findings and temporary claims](https://github.com/microsoft/Agensh/blob/main/core/board-service/README.md). The [skills layer](https://github.com/microsoft/Agensh/blob/main/skills/README.md) reacts to events. Its workers can report evidence, but the board itself does not execute their verification commands.

**Port a small local version.** Let an agent declare a module, stable element identity, base revision, intended edits and expiration. Show overlapping changes and dependencies before workers spend time editing. Allow parallel reads. Keep separate staging files, combine compatible specifications through the existing merger, then validate the combined artifact again. After a worker crash, expire its claim without discarding its output. Never accept an agent’s claim of success as a substitute for actual checks.

Start with two workers editing different actions and then the same action. Add a third only if throughput improves. Measure duplicate work, wasted edits and merge failures. A local project file with locking or a small transactional store is enough to test this idea. Defer a distributed service until the local design has demonstrated value.

## 4. An OML-specific feature worth building

**Give QA a change report they can interrogate.** A common question is “If I change this public action, who needs to retest what, and why?” Much of the answer is available across separate commands today.

1. Collect the review, `check --diff` and map impact for the exact pair of versions. Report skipped modules, stale maps and unresolved consumers.
2. Rank affected public actions, integrations and screens by dependency path. For each recommended test, show the changed element and the path that justified it.
3. Return a short summary plus a private reference to full evidence. Let the caller ask for only one consumer, one rule or one path. Resolve references only within the owning project and expire them when inputs change.
4. Link actual browser, BDD or CI outcomes to the suggested tests. Distinguish generated, executed, passed, failed, skipped and stale. Keep manual and exploratory checks visible.

Reuse the three MCP tools. Generate targeted help from [the command table and option-dependent routing rules](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/src/Cli/CommandTable.cs#L201-L244). A caller could ask which tool a concrete command requires before trying it. Where supported, return a versioned [MCP structured result](https://modelcontextprotocol.io/specification/2025-11-25/server/tools) alongside compatible text. Include the underlying exit, the final outcome, a stable reason and a suggested recovery. A check finding new issues, a malformed selector and an approval request require different responses. Test client compatibility and measure whether clients present both copies to the model.

## 5. Suggested order and decision criteria

| Order | Smallest useful change | How to decide whether to keep it |
| --- | --- | --- |
| 1 | Record both command and delivered outcomes. Add the four catalog probes to regression tests. | The caller report shows one failed selection out of four. The underlying command report still shows four successful runs. No double-counted calls. |
| 2 | Share the staged-change report across `review` and `afk verify`. | A changed file, missing required test, unresolved required dependency or interrupted worker cannot produce a complete verdict. A QA reviewer can find the next unexecuted test. |
| 3 | Add one targeted error hint, typed recovery data and on-demand evidence lookup. | Compare retries and bytes on matched tasks. Retain all expected findings, actionable diagnostics and approvals. |
| 4 | Compare proposed skills on a fixed task set. | Repeated held-out runs show equal or higher task success and lower cost per accepted task. Reject any regression in required safety checks. |
| 5 | Expose progress and cancellation on long MCP reads. Then trial two-worker claims. | Stopping one request leaves the others intact. A stale ID never returns another job. Team throughput improves after accounting for coordination and rework. |

**Pilot scorecard.** Start with a dozen real tasks grouped into discovery, impact analysis, staged changes and failure recovery. Include a deliberately bad selector, a stale map, same-name operations in different modules, missing test evidence and an interrupted run. For model comparisons, repeat both variants on the same cases in fresh workspaces and alternate their order. Keep a separate final set. Small pilots establish direction. The [existing benchmark notes](https://github.com/Topurrra/oml-cli/blob/7436b0184df9fe8a54b7bb6c1063e56889318dab/docs/BENCHMARKS.md#summary) are helpful context, and a repeated local baseline is needed before claiming a multiplier.

Track the percentage of tasks independently accepted, wrong or incomplete results marked successful, cost per accepted task including failed attempts, median and tail latency, returned bytes, repeated failures, missing coverage and QA review time. Record actual model cost only where usage is available. Keep first-run and warm figures separate. Set the first reliability target at **zero false completions on the test set**. Pick efficiency targets after measuring the baseline.
