# Proposed read-only distribution

Build a separate `oml-readonly-<version>-<rid>.zip` from the same commit as the full CLI.
The only command that may contact OutSystems is `oml studio pull`. Offline inspection
and generation of reports, architecture diagrams, maps and documentation still work.
This proposal does not change the current release.
See the [macOS plan](macos.md) for Apple silicon and Intel qualification.

## What the artifact can do

| Operation | Decision |
| --- | --- |
| Inspect, query, compare, analyze and export existing local modules | Allow reviewed read paths |
| Generate reports, diagrams, indexes, logs and caches | Allow local outputs with destination checks |
| Pull one module, an application or all applications | Allow through an already running, authorized Studio bridge |
| Apply, stage, install, migrate, create or rewrite modules, refresh references, publish, deploy or merge | Exclude, including dry-run paths that share write handlers |
| Start, install or update the bridge, open or close tabs, edit sessions, watch and all other Studio commands | Exclude |
| Arbitrary commands, plugins, hooks, executable scripts and forwarding to another CLI | Exclude |

A user with no bridge can analyze files offline. An administrator provisions the bridge separately.
If it is unavailable, report that prerequisite and stop. Never prompt to install it.

## Build and enforcement

1. Add a proposed `-ReadOnly` switch to `release.ps1` that selects a dedicated launcher and
   a reader-only Core project. Use explicit compile lists and separate build, intermediate and
   staging directories. Split mixed reader/writer classes before including them. Keep the full
   Core, Studio add-in, startup hook, installers and update scripts out of the archive.
2. Generate dispatch, help, completions and agent tool descriptions from one reviewed allowlist
   of command **and subcommand** pairs and safe options. Reject unknown paths before project
   configuration, hooks, process launch or network access. Include the flavor in version JSON.
   No flag, environment variable or project setting can select the full build at runtime.
3. In the first release omit MCP, warm servers, CodeMode, interactive menus and dashboard
   actions unless their direct and nested entry points use the same restricted dispatcher.
   Never connect to a full edition worker or load a sibling Core DLL. Bind the packaged
   reader by identity and hash. Exclude generic HTTP and Studio RPC dispatch.
4. Give pull its own typed client for handshake, required metadata, listModules,
   listApplications, downloadModule, downloadModules and downloadApplication for extensions.
   Audit each call against the bridge. Skip cache invalidation and unrelated probes.
   Restrict downloads to validated staging paths. Reject traversal and link escapes.
   A bridge with only these capabilities and a read-only account provide independent protection.
5. Keep pull as the only writer of downloaded OML/XIF files. Preserve local edits, including
   files with publish receipts from a full installation. Use a separate state directory.
   Route other output through a shared writer that checks the actual destination, restricts
   output types and rejects protected files, symlinks, junctions and hard-link aliases.
   Write fresh temporary files and rename instead of truncating existing files.

## Release checks

- Build full then read-only and reverse the order. Compare both archives with expected
  file lists and inspect assembly references and command registrations for forbidden handlers.
- Run the shipped ZIP against a recording bridge. Assert only the pull calls above occur,
  including on retries and failures. Verify a second pull is incremental and local edits survive.
- Run each excluded verb and alias with JSON, project overrides and nested entry points.
  Require a stable nonzero exit, zero Studio calls and unchanged input files.
- Generate an architecture diagram and a report from a synthetic module offline. Check the
  output and compare source hashes. Repeat with output paths targeting the source, a link to
  it and an existing package. All three attempts must fail without changing the original.
- Run the normal full-edition tests independently. Sign and checksum the two archives separately.
