# Workspace workflow

Use Raikiri for every task in this workspace, including read-only investigation, implementation and verification. Follow each repository's instructions too.

- From the repository root run `raikiri init .` on first use. Index only public documentation with `raikiri ingest README.md`.
- Use `raikiri parse README.md --raw`, `raikiri search "topic"`, `raikiri memory recall "topic"` and `raikiri run 'return fs.read("global.json")["content"]' --raw` on each task. Batch related reads in CodeMode.
- Use the shell for bootstrapping Raikiri and operations its sandbox cannot perform, including native builds and tests. Inspect the results with Raikiri.
- Keep raikiri.json, .raikiri/, private modules, captures and credentials out of commits. Never index private inputs.
