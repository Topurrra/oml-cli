# Agent harness implementation plan

**Status — W0.1 is covered by the [optimization work](../optimization.md).** The remaining waves are proposals. The [research and offline measurements](research.md) describe version 2.9.1 at `7436b018`. See [agent workflows](workflows.md) for VS Code Copilot, a terminal, other MCP clients and CI. Service Studio integration and OMLean are outside these waves.

When work on the harness resumes, start with W0.2. The current usage log records the final exit code and UTF-8 text size. It does not expose a versioned task or delivery event.

## Delivery order

| Wave | User outcome | Depends on | Source of the idea |
| --- | --- | --- | --- |
| [W0](#w0-measure-what-the-caller-receives) | See where time, output and retries go | Current launcher | TokenEconomizer |
| [W1](#w1-make-mcp-results-actionable) | Discover the right call, retrieve details, follow and stop work | W0 event IDs and baseline | Freefall and MCP |
| [W2](#w2-help-an-agent-recover) | Get one useful hint when a task stalls | W0 outcomes and W1 reasons | TokenEconomizer |
| [W3](#w3-report-what-a-change-passed) | Hand QA a report tied to the exact staged change | W0 identifiers and W1 result format | Mercury |
| [W4](#w4-test-skill-improvements-before-adoption) | Test a proposed skill before adopting it | W0 measurements and W3 grading | Harness² and Mercury |
| [W5](#w5-coordinate-multiple-workers) | Work concurrently without losing another agent’s changes | W1 lifecycle and W3 evidence | Agensh |
| [W6](#w6-learn-which-workflows-help) | Reuse proven project-specific shortcuts with evidence | W0–W4 history, W5 for team results | TokenEconomizer and Harness² |
| [W7](#w7-keep-improvements-measurable) | Detect quality, performance and cost regressions across releases | W0 baseline, W3–W6 outputs | All five projects |

Implement the single-agent path first. W2 and W3 can proceed independently once their inputs exist. Start collecting benchmark fixtures in W0. Add team experiments only when single-agent results are reliable. Each unchecked task has a stable ID. When closing one, mark it ✅ and link the change and the test that passed. A wave closes when its exit check passes.

## Shared design

- **One implementation across clients.** Keep the launcher in charge of orchestration. Put shared, Studio-independent records in `src/Shared/` where both Core and the launcher need them. Keep MCP routing in [CommandTable](../../../src/Cli/CommandTable.cs), use existing command handlers and let Code Mode compose calls. The dashboard and CI consume the same results.
- **One task may contain many operations.** A project-scoped `taskId` groups a user request. A unique `stepId` and optional `parentStepId` connect batch, warm-worker and Code Mode calls. A `changeId` identifies one immutable set of artifacts under review. Preserve a separate execution ID for replay. A new attempt gets a new step ID. An ID grants no permission.
- **Keep identities separate.** A caller can supply an optional opaque task reference through an explicit CLI option or MCP argument. Check project scope, format and length. Generate a local ID if absent. Do not join unrelated calls by model name, timestamps or a shared terminal. Explicit task metadata must survive a child process without becoming a module argument.
- **Keep the current controls.** Follow [safety and gates](../safety-and-gates.md). Validate effects at execution through the existing project policies on every route. Treat logs, findings, module text and learned suggestions as data. A benchmark, job ID, suggested command or passing report cannot approve writes or releases.
- **Roll out additively.** Keep existing CLI output, exit codes, tool names and legacy logs readable. New data goes in opt-in views or a versioned format. Introduce settings through the existing project configuration and `ProjectConfig.Concern`. Retain an off switch per behavior. Keep raw task data local, with configurable retention and a purge path. Essential checks still work when usage logging is off.
- **Keep the default path independent of a model.** Measurement, routing, evidence checks, coordination, replay of recorded responses and most tests are ordinary code. Live agent comparisons are separate, opt-in and budgeted.

## W0 Measure what the caller receives

**Story.** A maintainer wants to compare two ways of completing a task and see which one actually saved the agent work.

**Start in** [UsageLog](../../../src/Shared/UsageLog.cs), [MCP execution](../../../src/Mcp/McpServer.Run.cs), [response shaping](../../../src/Mcp/McpServer.Calls.cs), [batch](../../../src/Core/Commands/Commands.Batch.cs) and [Code Mode output](../../../src/CodeHost/Host.Print.cs).

- [x] ✅ **W0.1 · Freeze the baseline.** [The MCP usage test](../../../tests/mcp-check.ps1) matches the full catalog, one entry, selected fields and an invalid path to their actual replies. It checks final exits and byte counts without pinning help text. Run with `-UsageOnly`. Keep the [standalone probe](Measure-OmlMcp.ps1) for comparisons.
- [ ] **W0.2 · Define two measurements.** Keep the legacy command event. Define a versioned delivery event with task and step IDs, route, command family, timing, command exit, final exit, result reason, returned text bytes, serialized response bytes and delivery mode. Record a refusal even if the command never ran. Use null for an unknown command exit. Publish a schema, old-reader tests and examples of selected, saved, rejected and interrupted results.
- [ ] **W0.3 · Instrument each boundary.** Count UTF-8 bytes after selection, saving and truncation at the CLI and MCP boundary. Distinguish an attempted send from a disconnected client. Attach child events for worker retries, batch steps and Code Mode calls. Sum outer responses once. Test parallel replies arriving out of order and fallback from a warm worker.
- [ ] **W0.4 · Protect private data.** Follow `usage.log` on every path. Omit argument values, raw selectors, prompts, result text, absolute paths and credentials from the new measurements. Limit file growth, handle a partial last line and test concurrent append and rotation. A logging error must leave the command outcome unchanged.
- [ ] **W0.5 · Extend `learn usage`.** Offer a task view with attempts, caller failures, time waiting versus executing, bytes delivered and retries. Keep command statistics separately visible. Only import model counters when authorized and available. Track uncached input, cached input, output, helper calls and pricing revision. Display unknown cost when any required usage is missing. Never infer a bill from byte count.
- [ ] **W0.6 · Establish pilot data.** Define at least 12 reproducible tasks covering discovery, impact, staged edits and recovery. Give each a fixture revision, starting state, required outputs, forbidden effects and independent grader. Include stale evidence, duplicate names and interrupted requests. Record cold and warm results separately for CLI, MCP and Code Mode.

**Exit check.** The four catalog calls produce four successful underlying commands, three usable answers and one failed selection. The task view sees one delivery failure. Compare the returned byte counts against the client capture. A nested program contributes only its outer response to the caller total. Logging disabled leaves no new usage events.

## W1 Make MCP results actionable

**Story.** An agent should be able to find the right route, recover from an error and stop an expensive operation without loading every command definition.

**Start in** [server dispatch](../../../src/Mcp/McpServer.cs), [call validation](../../../src/Mcp/McpServer.Check.cs), [output files](../../../src/Shared/Terminal/OutFile.cs), [selection](../../../src/Shared/Terminal/SelectPath.cs) and [installation diagnostics](../../../src/Cli/DoctorInstall.cs).

- [ ] **W1.1 · Explain a concrete invocation.** Add a read-only query, provisionally `oml commands --explain -- <args>`, which reuses normalization, help, effect classification, file options and project policy. Return allowed tool, expected effect, input requirements and a small example. Keep it side-effect free. Unknown commands and ambiguous batches get a reason. Revalidate at execution.
- [ ] **W1.2 · Provide structured outcomes.** Keep `read`, `write` and `gated`. Add an opt-in versioned [structured result](https://modelcontextprotocol.io/specification/2025-11-25/server/tools) with the existing envelope, a stable reason, retry advice and an optional detail reference. Preserve the text representation and the refusal meaning of `isError` for existing clients. Classify command-specific nonzero exits, including new findings versus invalid input. Test clients that consume either or both representations.
- [ ] **W1.3 · Retrieve selected evidence.** Reuse the current large-answer file store. Return a project-scoped opaque handle, size, digest, expiry and example selectors. Resolve only known handles to previously saved data. Limit selected bytes and pagination. Refuse missing, changed, expired or foreign-project artifacts. Retain the existing Code Mode full-result behavior.
- [ ] **W1.4 · Track requests.** Register in-flight operations before dispatch. Honor [progress tokens](https://modelcontextprotocol.io/specification/2025-11-25/basic/utilities/progress) when supplied. Emit monotonic completed counts and a bounded status message at meaningful steps. No unsolicited progress for older clients. Keep stdout protocol-only.
- [ ] **W1.5 · Stop safely.** Implement [request cancellation](https://modelcontextprotocol.io/specification/2025-11-25/basic/utilities/cancellation) before the no-ID notification return. Remove queued reads, signal running workers and check between modules. Preserve the read/write ordering barrier. Never retry an uncertain write automatically. Reuse existing Code Mode lifecycle records for detached work where possible. Test cancellation racing completion, reconnect, stale IDs and two requests with only one cancelled.
- [ ] **W1.6 · Make setup diagnosable.** Teach `doctor --install` to distinguish the editor-managed configuration from native Copilot user and workspace configurations. Report the selected executable, effective tool subset and working directory when known. Show unknown otherwise. Exercise [both VS Code formats](workflows.md#connect-vs-code-copilot), an invalid path, a disabled tool and a shell-only client. Do not rewrite settings automatically.

**Exit check.** An existing text client and a structured client agree on the result of each W0 query. A read routed to a file is classified correctly. A cancelled long read releases its resources, the other completes, and an expired reference cannot return a different job’s data. Compare response sizes before enabling additional fields by default.

## W2 Help an agent recover

**Story.** An agent that keeps repeating an unsuccessful command gets one specific next step. Another agent making progress can continue uninterrupted.

**Start in** [retry evidence](../../../src/Evolve/Evidence.cs), [context injection](../../../src/Context/ContextInject.cs), [project traps](../../../src/Memory/MemoryTraps.cs) and [agent hooks](../../../src/Skills/AgentHooks.cs).

- [ ] **W2.1 · Define repeated failure.** Group recent steps by project, task, command family, stable reason, target identity and a privacy-preserving input fingerprint. Track unchanged failures separately from a sequence with new outputs or fewer findings. Ignore expected negative tests, explicit denial and pending approvals. With insufficient context, do not infer a loop.
- [ ] **W2.2 · Start with observation only.** Replay synthetic single-task and interleaved traces. Start with three identical failures on unchanged inputs as a tunable hypothesis. Record when the detector would have intervened, the next successful action and false positives. Reset on progress, new inputs, task close or expiry.
- [ ] **W2.3 · Rank small hints.** Prefer a deterministic parser correction, a valid selector from the returned shape, an approved project trap, then a short `oml doc` reference. Deduplicate across hooks and the result. Respect the configured context budget and disabled memory. Never suggest overriding an approval, destructive reset or suppressing a finding.
- [ ] **W2.4 · Enable once per failure pattern.** Provide an optional structured hint with reason and evidence. Leave the exit code intact. Respect a dismissal and a cooldown. The CLI, MCP and Code Mode paths share the detector so clients without hooks benefit. A repeated hint cannot trigger another hint.
- [ ] **W2.5 · Measure recovery.** Compare matched runs with hints off, observation only and hints on. Track attempts until success, additional context bytes, duplicate hints and hints shown while the task was progressing. Report no measurable gain if the sample is too small.

**Exit check.** Three unchanged invalid selectors produce one useful correction. The corrected selector succeeds and clears the state. A shrinking finding list, a different module, two concurrent tasks and a pending approval produce no spurious hint. Preserve the existing `context-check`, `hooks-check`, `evolve-check` and `gate-check` behaviors.

## W3 Report what a change passed

**Story.** QA opens one report for a staged change and sees what changed, who depends on it, which tests ran and what remains uncertain.

**Start in** [AFK verification](../../../src/Afk/AfkEvidence.Candidates.cs#L151-L209), [impact analysis](../../../src/Map/MapCommand.Impact.cs), [browser results](../../../src/Qa/Report/QaJunit.cs), [dashboard reports](../../../src/Dashboard/DashboardApi.Reports.cs) and [Spec Kit](../../user/spec-kit-sdd.md).

- [ ] **W3.1 · Define the evidence manifest.** Introduce `oml-change-evidence-1` with a change ID, baseline and candidate SHA-256, rules digest, CLI version, dependency and map revisions, required checks, artifact digests, run identity and provenance. Store immutable manifests per attempt. A human-reviewed policy selects required checks before the run. Exclude volatile paths and timestamps from the identity.
- [ ] **W3.2 · Extract the common collector.** Share the existing review and `check --diff` work between AFK and an opt-in `review` report. Add `map impact --change` and `test scenarios` as separate steps. Record every code, missing output, partial result and skipped module. A route that creates files must be classified as a write. Use a fresh directory and publish the manifest atomically.
- [ ] **W3.3 · Build the QA matrix.** For each changed public element, record its identity, consumer path, risk and suggested scenario. Preserve ambiguity when names collide. Mark missing producers, outdated maps and unknown consumers as coverage gaps. Give each recommendation a stable ID that can be referenced by a test result.
- [ ] **W3.4 · Import actual runs.** Attach results from the browser runner, BDD, CI or signed-off manual testing with suite, case, environment, build revision and evidence. Track generated scenarios separately from executions. Quarantine untrusted, duplicate or mismatched artifacts. If the build cannot be linked to the candidate, label it an independent observation. Never convert generated test files into passes.
- [ ] **W3.5 · Compute the verdict.** Separate execution state, outcome of each required check, overall readiness and human approval. Invalid or stale evidence blocks readiness. Show failures and missing checks together. A cancelled or interrupted required step remains incomplete. Require a nonempty policy and passing evidence for every required check before reporting readiness. Preserve findings that concern a different scope.
- [ ] **W3.6 · Serve the same report to everyone.** Produce compact JSON, a human summary and a dashboard view. Allow the agent to drill into one consumer or check through W1. Use the same decision logic for AFK, Spec Kit and an advisory CI check. Preserve `afk verify`’s existing `ok` meaning for legacy callers. A passing result grants no installation or publishing permission.

### Example of the proposed summary

```json
{
  "format": "oml-change-evidence-1",
  "changeId": "example-orders-17",
  "execution": "finished",
  "required": ["staticDiff", "impact", "runtime"],
  "checks": { "staticDiff": "passed", "impact": "passed", "runtime": "pending" },
  "consumers": 2,
  "scenarios": { "generated": 3, "executed": 0 },
  "readiness": "incomplete",
  "approval": "not-requested"
}
```

This is a summary. The private manifest also holds the hashes, execution details and case identities.

**Exit check.** Generate three scenarios and run none. The sample remains incomplete. Attach matching passes for the required cases and the report becomes ready for review. Change one staged byte, change the rules, fail one required test or remove its artifact. Each mutation must prevent a ready verdict. Exercise `afk-check`, `review-check`, `impact-check`, `scenarios-check`, `speckit-check` and `dashboard-check`.

## W4 Test skill improvements before adoption

**Story.** A maintainer can see whether a proposed instruction improves real work before allowing it to influence the next session.

**Start in** [proposal generation](../../../src/Evolve/EvolveProposals.cs), [acceptance and undo](../../../src/Evolve/EvolveCommand.cs), [skill evaluations](../../../tests/skill-evals/run-skill-evals.ps1) and [benchmark verification](../../../tests/bench/verify.ps1).

- [ ] **W4.1 · Snapshot the proposal.** Record parent skill digest, candidate patch, affected command families, source evidence IDs, intended benefit and protected files. Retain the existing checks for unsafe suggestions. Limit initial candidates to documentation, selection examples and routing guidance. Keep permission policies, release rules and graders immutable.
- [ ] **W4.2 · Separate development and evaluation.** Partition fixtures by application or module family. Hold out unseen tasks, including refusals. Version the task manifest, inputs, graders, cost limits and expected evidence. Never let the proposing agent read or change hidden evaluation answers.
- [ ] **W4.3 · Run inexpensive checks first.** Check syntax, links, tool routing, context size, safety and required evidence with recorded calls and deterministic fixtures in fresh directories. Include a proposal that looks faster because it skips a check. The grader must reject it. Replay alone cannot measure how a model responds to different instructions.
- [ ] **W4.4 · Run paired agent trials when authorized.** Freeze the client, model, effort, permissions and task state. Alternate baseline and candidate order. Run at least three paired repetitions per pilot task, with a hard spend and time limit. Count failed attempts and optimization overhead. Preserve each result, including inconclusive trials. Combine successful edits only after testing the combination independently.
- [ ] **W4.5 · Produce a decision record.** Report independent task acceptance, false completions, missed findings, retries, latency and cost per accepted task. Block recommendations that weaken controls or lose required findings. Keep an inconclusive result for ambiguous changes. Show the diff and evidence with `learn show`. A person chooses `learn accept`, `reject` or `undo`.
- [ ] **W4.6 · Protect future sessions.** Install an accepted change only if the parent digest still matches. Preserve local edits, support undo and compare subsequent field results using [existing before/after analysis](../../../src/Evolve/EvolveAnalysis.cs#L253-L272). Log a recommendation to review a regression. Never silently rewrite a user’s skill.

**Exit check.** An efficient candidate that misses an affected consumer loses. A correct alternative can be reviewed and undone. A changed parent blocks stale adoption. With no model credentials configured the offline checks run and the agent comparison remains explicitly unmeasured.

## W5 Coordinate multiple workers

**Story.** Two agents can work on the same application and find conflicting plans before either overwrites the other’s edits.

**Start in** [spec composition](../../../src/Core/Specs/SpecMerge.cs), [file locks](../../../src/Shared/FileLock.cs), [atomic writes](../../../src/Shared/AtomicFile.cs) and [agent installation](../../../src/Skills/AgentFiles.cs).

- [ ] **W5.1 · Start with one shared local project.** Add a private project work list with task, worker, base digest, declared reads and writes, dependencies, expiry and status. Use atomic, version-checked updates. Start with two separate processes. A provider that cannot spawn workers can use the same list sequentially. Independent machines or unrelated clones need an explicit shared service and remain outside the pilot.
- [ ] **W5.2 · Claim a scope before editing.** Key claims by module and element identity. If an identity is unresolved, reserve the module or ask for clarification. Allow concurrent readers. Block conflicting writers within the coordinated workflow and show the existing owner and scope. Surface dependent work if a public signature changes. A claim does not control unrelated tools or manual edits.
- [ ] **W5.3 · Give each worker a private stage.** Use separate directories for specifications, outputs and logs. Share only short findings, failures, planned changes and evidence references. Treat a worker’s statement as a lead until independently checked. Keep one worker from updating another worker’s claim without an explicit handoff.
- [ ] **W5.4 · Handle crashes.** Add renewal, release, timeout, cancellation and deliberate reassignment. Preserve abandoned files for inspection. Issue a new claim generation on takeover and refuse late results from a former owner. A resumed worker must reread the base revision and active claims.
- [ ] **W5.5 · Integrate and recheck.** Revalidate the source digest, combine compatible change specs through the existing merger and produce a fresh staged file. Never combine binary modules directly. Surface conflicting edits by file and target. Run W3 on the combined output, including impacted consumers. Individual worker results cannot certify the combination.

**Exit check.** Simulate two independent edits, two competing edits, a stale base, expiration, a late write and a combined regression. A third reviewer sees one coherent report. Compare elapsed time, duplicate reads, conflicts, total agent cost and rework against a single worker before enabling team defaults.

## W6 Learn which workflows help

**Story.** The next agent gets a small recommendation supported by this project’s past results and can inspect why it applies.

**Start in** [usage analysis](../../../src/Evolve/EvolveAnalysis.cs), [memory usage](../../../src/Memory/MemoryUsage.cs), [context construction](../../../src/Context/ContextCommand.cs), [upskill](../../../src/Upskill/UpskillPatterns.cs) and [dashboard activity](../../../src/Dashboard/DashboardActivity.cs).

- [ ] **W6.1 · Construct a local history.** Join W0 calls to W3 change outcomes and W4 trial IDs using explicit references. Retain command families, input size bands, scope, version, cache state, duration and outcome. Exclude incomplete evidence from success counts. Include the cost of aborted and failed attempts in total spend. Manual transcript collection stays separate and opt-in.
- [ ] **W6.2 · Compare like tasks.** Group by task type, input size, client capabilities, policy revision and cold or warm state. Compare individual CLI or MCP calls with batch or Code Mode where applicable. Require independent accepted outcomes and sufficient comparable observations before recommending a route. Show counts and missing data. Describe historical associations without promising a speedup.
- [ ] **W6.3 · Generate narrow suggestions.** Propose a reusable selector, a smaller context pack, a known recovery or a batch of independent reads. Include supporting examples, expected savings, evidence age, prerequisites and exclusions. Keep hard safety rules and required tests identical. Do not hide a required tool or promote a write from an observed shortcut.
- [ ] **W6.4 · Control freshness.** Scope advice to its project, supported versions and applicable rules. Expire stale advice on policy or schema changes. Let a person inspect, dismiss, delete or send a suggestion through W4. Apply the user’s context budget and memory settings. Keep the underlying commands usable with recommendations off.
- [ ] **W6.5 · Review outcomes.** Show adoption, dismissals, recovery rates, failures and actual savings when available. Compare against an observation-only group. Retire unhelpful advice and document how to rebuild or purge the local history. Test disabled logging, old log schemas, sparse data, project switching and a costlier new model.

**Exit check.** On a known task family, the agent receives one evidence-backed suggestion within budget. A new project receives none. A changed policy makes the old suggestion ineligible. Removing history eliminates derived advice without affecting the project or enrolled skills.

## W7 Keep improvements measurable

**Story.** Before releasing a new CLI, skill or harness configuration, maintainers know whether real tasks still pass and how much they cost.

**Start in** [benchmark guide](../../../tests/bench/README.md), [comparison runner](../../../tests/bench/compare.ps1), [speed tests](../../../tests/bench/speed.ps1), [published benchmarks](../../BENCHMARKS.md) and [test guidance](../testing-and-debugging.md).

- [ ] **W7.1 · Package a versioned benchmark suite.** Promote W0 fixtures into task manifests with hashes, accepted outcomes, prohibited effects, time budgets and grader versions. Include small and large applications. Add invalid, stale, cancelled, approval-required, unknown-cost and multi-worker cases. Use synthetic or approved sanitized inputs in public CI. Keep private corpora separate.
- [ ] **W7.2 · Separate test lanes.** Run deterministic policy, protocol, grading and playback checks on normal changes. Run module-dependent checks on an appropriate existing Windows runner. Keep live Copilot and other client trials explicitly enabled and budgeted. Record an unsupported or unavailable lane as skipped. A required skipped lane prevents a passing release decision.
- [ ] **W7.3 · Define client adapters.** Feed the same task, fixture and acceptance criteria to shell, MCP and Code Mode runners. Capture client and model versions, effort, instructions digest, enabled hooks and tools, configuration, permissions, environment and cache state. Support manually recorded IDE trials if automation is unavailable. Never equate a model API run with the full VS Code Copilot experience.
- [ ] **W7.4 · Compare against an approved baseline.** Pair identical task revisions and environments, repeat runs in alternating order and publish distributions. Show successes over attempts, missed findings, false completions, time to first useful result, end-to-end latency, delivered bytes, retries, QA minutes and total spend divided by independently accepted tasks. If none pass, the cost per success is undefined. Show raw sample counts and uncertainty before interpreting a change.
- [ ] **W7.5 · Handle regressions.** Fail deterministic tests for a false completion, changed approval boundary or lost required finding. Mark an environment failure separately. Keep noisy timing and model-cost comparisons advisory until an owner sets tolerances from repeated baselines. Store the smallest safe reproducer, result diff and command. Do not silently refresh the baseline when a test fails.
- [ ] **W7.6 · Release and roll back.** Publish a sanitized scorecard with scope and exclusions. Require review for new baselines and paid schedules. Trial the feature on a limited project set first. Revert the feature setting, skill or CLI build independently and confirm old readers and existing projects still work.

**Exit check.** Seed a missed consumer, a false completion, an inflated response and a slower successful task. The report distinguishes correctness failures, efficiency changes and missing data. The offline lane completes without credentials or model calls. A failed trial preserves the approved baseline.

## How to land each change

1. Start with the failing example for one task. Record the current CLI, MCP and Code Mode behavior before changing it. Follow [where to change](../where-to-change.md) for the actual files and test units.
2. Implement a small change behind the appropriate switch or versioned interface. Update help, skill guidance and golden fixtures only for intentional differences. Register new files and regression units in [the affected-test map](../../../tests/affected-map.json).
3. Verify refusal paths as well as successful output. Check `commands-check`, `gate-check`, `golden-check` and `culture-check` where relevant. Follow [testing and debugging](../testing-and-debugging.md) for the prerequisites and affected suite. Report whether the run used fixtures, real modules or a live agent.
4. Record the acceptance evidence, compatibility impact and rollback method. Link that evidence beside the task ID. Update [the workflows](workflows.md) as features ship. Keep proposed commands out of the active skill until supported.

**Definition of success.** A person can start a task in one supported client, inspect or continue it from another client that can reach the same project, reproduce what was checked and see what still needs attention. Evaluate that outcome per task. A smaller payload alone cannot establish a productivity multiplier.
