# oml User Guide

Welcome to **oml** — the command-line tool, MCP server, and local dashboard for reading, changing, checking, and migrating OutSystems 11 modules safely.

These guides are written for developers, tech leads, and team members using `oml` day-to-day. If you are looking for internal architecture and how to modify `oml` itself, see [docs/tech/README.md](../tech/README.md).

## Reading Map

| Guide | What you will learn |
|---|---|
| [Getting Started (First 10 Minutes)](getting-started.md) | Step-by-step first-time setup: `oml doctor --install`, `oml create --ask`, pulling from Service Studio, ready AI prompts, and safe installs. |
| [How oml Works](how-oml-works.md) | The core workflow (`inspect` -> `apply` -> `review` -> `install`), why `oml` uses staged files, and a 5-minute quick start. |
| [Saving Tokens with AI Agents](saving-tokens.md) | How to keep AI costs low using `--only`, `--own`, `--select`, `describe`, `oml context`, `oml code`, and the browser cache. |
| [Dashboard & Interactive Menu](dashboard-and-menu.md) | Using `oml dashboard` (local web UI) and `oml menu` (terminal menu) without memorizing CLI flags. |
| [When to Use CLI vs. MCP vs. Code Mode](mcp-vs-cli.md) | Choosing between `oml` CLI, `oml mcp`, `oml code`, and Service Studio's own MCP server. |
| [Offline Search & Document Parser](search-and-parser.md) | Using `oml doc` to parse PDF/Word/Excel/PowerPoint files and search OutSystems docs or project notes offline. |
| [Project Memory](memory.md) | Using `oml memory` to remember project decisions, traps, and facts across sessions. |
| [Code Mode](code-mode.md) | Running multi-step Python programs with `oml code`, `parallel([...])`, and human approval gates. |
| [Studio, Safety Rules & Migration](studio-safety-and-migration.md) | Whole-environment `oml studio` reads/downloads, production safety rules, `oml migrate` (Traditional Web -> Reactive), and `oml browser` E2E tests. |
| [Spec-Driven Development with GitHub Spec Kit](spec-kit-sdd.md) | Using the `speckit/` extension to ground plans in real `.oml` modules, tag tasks, apply staged changes, and verify done. |

## Quick Links

- **Full command reference:** [skill/reference/commands.md](../../skill/reference/commands.md)
- **Change spec keys:** [skill/reference/spec.md](../../skill/reference/spec.md)
- **Production safety rules:** [skill/rules.md](../../skill/rules.md)
- **Security & what leaves your PC:** [SECURITY.md](../../SECURITY.md)
- **Engineering & maintainer docs:** [docs/tech/README.md](../tech/README.md)
