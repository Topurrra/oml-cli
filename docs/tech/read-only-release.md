# Analyst edition (preview)

For a walkthrough with sample stories and test cases, see the [analyst guide](../user/analyst.md).

Install OutSystems Service Studio 11 and .NET 10. The analyst and developer
executables both use the name `oml`. Keep them in separate directories and use
the appropriate one in each workspace. The default build remains the developer CLI.

## Try it

From a clone with the repository SDK installed, build the analyst launcher.

```sh
dotnet build src/OmlCli.csproj -c Release -p:OmlReadOnly=true
./src/bin/analyst/Release/net10.0/oml create --ask
```

On Windows use `oml.exe`. Choose a new or empty directory. Open the generated
workspace with the analyst executable on PATH. Open `oml dashboard` to configure
the application prefix and library update interval and copy the first prompt.
Put individual .oml files under modules/ or use an authorized bridge.

```sh
oml studio pull --app Orders --out modules
oml map build orders --in modules
oml map overview --project orders
oml inspect modules/Orders/Orders_CS.oml --own
oml doc library fetch
oml doc --search "REST response" --library
```

The library is optional. Its updates use the same local library as the developer
edition. In the analyst build a library search checks the configured schedule.
For `studio pull --all`, save a prefix first. The explicit `--no-prefix` option
removes that filter. Existing changed files remain local and are reported as skipped.

## Two workflows, one CLI

Keep the existing developer skill in the full edition. Ship one adaptive analyst skill in
the read-only edition for system analysts, solution architects, business analysts, QA and
other project readers. A person can switch between architecture, story review and test
design without changing skills. The executable defines authority. Preferences only affect
presentation and workflow.

The generated instructions cover Claude, Codex, Copilot, Cursor, Gemini and Qwen.
Optional Claude, Codex and Copilot hooks are offered during setup. The other agents can
use the manual compact prompt.

### Analyst onboarding and outputs

`oml create --ask` creates a local analysis workspace. Start with local modules or an authorized pull.
Include `modules/`, `stories/`, `scenarios/`, `test-cases/`, `architecture/`, `reports/`
and `docs/`. Omit implementation templates, application credentials and publish prompts.
Ask the agent to report source freshness and missing modules.

On first use offer a short, skippable interview about the person's work, audience,
preferred language, technical depth and deliverable format. Show the proposed profile
and let the person save, edit or forget it. Use a per-user, per-project preference store
outside the project via `oml memory profile`, `save` (stdin) and `forget`. New analyst projects ignore .oml/memory/ in Git. Copying the folder still copies project memory. Keep project decisions separate.
See [agent continuity](agent-continuity.md) for both editions.

### Story validation

1. Parse the story and identify actors, desired outcome, assumptions and acceptance criteria.
2. Look up affected modules, flows, data, integrations, dependencies and existing behavior.
   Cite module versions and element paths. Mark missing or stale evidence explicitly.
3. Check relevant platform documentation and project conventions. Distinguish observed
   facts, documented constraints, inferences and open questions.
4. Produce a gap list, questions for refinement, revised story, testable acceptance
   criteria, scenarios, test cases and affected areas. Include failure paths, access
   rules and boundary values. Preserve the original story and mark drafts for review.
5. Generate local Jira-ready and Confluence-ready content, diagrams and document exports.
   Keep remote publication outside local generation.

For example, when a REST story allows variable JSON, inspect the consumer and response
Structures. Ask for representative payloads, the discriminator, unknown fields, nulls
and error behavior. Compare stable typed contracts, normalization and custom parsing
against the actual integration before recommending an extension.

## Boundaries

- Studio must be installed. It can stay closed for analysis of local modules.
  Live downloads require a running, authorized Studio bridge. The analyst CLI
  cannot install or start that bridge. Standalone raw OML support is deferred.
- The compiled reader omits the module save path. The launcher checks the reader
  digest and exposes selected inspection, map, search, library, memory and pull
  commands. It does not ship the developer Core, add-in or publishing tools.
  An analyst can still use Studio independently. Assign appropriate OutSystems roles.
- Agents write stories, documentation, Mermaid diagrams and tests as ordinary
  workspace files. The skill supplies the review procedure. There is no deterministic
  user story validator or automatic guarantee that the resulting story is complete.
- `oml mcp` serves one local query tool over stdio. `oml code batch` takes up to
  32 local queries as JSON argument arrays on stdin. These paths reject implementation
  commands. On macOS with Python 3.9+ and /usr/bin/sandbox-exec, `oml code run -`
  or `oml code run -f program.py` runs a Python program with up to 32 local read queries
  through helpers.oml.read and helpers.oml.many. The analyst build has no developer
  connector or approval path. On Windows x64 run `oml code setup-python` once to install the pinned, hash-checked
  embedded Python distribution. The same run commands then use Windows AppContainer
  and a private scratch folder. If the runtime or AppContainer is unavailable use
  `oml code batch`. The analyst launcher never falls back to an unrestricted Python process.
  Run agents only in trusted local workspaces. External programs remain independent.
- Use individual OML files for inspection. The analyst map does not unpack OAPs.
  Application maps and search caches have their own analyst namespace.

## Packaging

```sh
dotnet pack src/OmlCli.csproj -c Release -p:OmlReadOnly=true -o dist
dotnet tool install oml.readonly --add-source ./dist --tool-path ./dist/analyst
dotnet msbuild src/OmlCli.csproj -restore -t:AnalystZip -m:1 -p:OmlReadOnly=true -p:Configuration=Release -p:RuntimeIdentifier=osx-arm64 -p:SelfContained=false -p:UseAppHost=true
```

Substitute `win-x64` or `osx-x64` for the other archive targets.
On a clean branch `./release.ps1 -ReadOnly -RuntimeIdentifier win-x64`
produces a separate ZIP and SHA-256 checksum. Publish only after testing the actual
target OS. These local commands do not upload assets or publish a NuGet package.

Run `python3 tests/analyst-smoke.py <analyst-executable> <developer-executable>`
with Studio installed. It uses a temporary workspace and a golden fixture.
Before a public release exercise the live bridge with the intended account,
confirm incremental pulls and conflict handling, test each agent host and
verify the package on a clean Windows and macOS machine.
