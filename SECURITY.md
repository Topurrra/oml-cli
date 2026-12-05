# Security

This page says what leaves your PC when you run oml, command by command. It was written from the code, not from memory. If you find a case it misses, that is a bug in oml or in this page: please report it.

## In short

- oml has **no telemetry** and sends no usage data anywhere. The usage log (`%LOCALAPPDATA%\oml-cli\usage.jsonl`) stays on your PC; `OML_LOG=0` turns it off.
- oml has **no model that runs in the cloud**. The semantic search model (`models/potion-base-8M.omlv`) ships next to `oml.exe` and runs offline. oml calls no AI API and needs no API key.
- Most commands never touch the network: reading, changing, checking and reviewing modules, `map`, `memory`, `learn`, `doc` (except the library fetch below), `find`, `query`, `migrate`, `agents`, `hooks`, `upskill`, `afk`, `menu`, `batch`, `mcp`.
- Everything that does connect is listed below. Anything not listed does not connect.

## What connects, and where

| What | Sends | To | When | Turn it off |
|---|---|---|---|---|
| `oml doc library fetch`, `update`; `oml create` (first project on a machine) | Plain HTTPS requests (no account, no token, a `oml-cli` user agent) | `api.github.com` and `raw.githubusercontent.com`, the public repositories OutSystems/docs-product, docs-support and docs-howtos | Only when run. `create` runs the fetch once per machine | `oml create --no-library`. Offline: `oml doc library fetch --source <name> --from <unzipped repository>` needs no network |
| `oml publish`, `references`, `pull` and the `oml studio` verbs that read Service Studio | Requests to Service Studio's own MCP server | `127.0.0.1` (this PC) only, the port in `outsystems.mcpServer`. A non-local address is refused | When run | `oml config set commands.publish off` (also `references`, `pull`, `studio`) |
| `oml studio start`, `studio pull --all`, `studio apps`, `modules`, `versions`, `consumers`, `deps`, `search`, `oml watch` | Requests to oml's add-on inside Service Studio, on `127.0.0.1` with a token file only your Windows user reads. The add-on reads the OutSystems environment through Service Studio's own connection and login. oml has no login or token of its own for it | `127.0.0.1` for oml; the OutSystems environment that Service Studio is already signed in to, for the add-on | When run, with Service Studio open | `commands.studio off`; `OML_STUDIO_DISABLE=1` in Service Studio's environment keeps the add-on off. `oml watch` is gated by `commands.studio` too |
| `oml browser page`, `look`, `sweep`, `try`, `run`, `record`, `start` | oml starts Edge or Chrome with a profile of its own (`--disable-background-networking`, `--disable-sync`, no extensions) and DevTools on `127.0.0.1`. The browser then visits the URL you gave or `app.devUrl`, like you would. It also reports the failed requests of that page. oml never signs in for you except with the test accounts you stored on this machine | The app URL you give (your DEV server, or any page you name) | When run | `oml config set checks.browser off` (no browser after a publish); `oml config set browser agent` (the agent's own browser is used, oml opens none) |
| `oml browser start --attach` | DevTools calls to a Chrome you started yourself with `--remote-debugging-port`, one new tab; `stop` closes only that tab | `127.0.0.1` only. A host that is not this PC is refused | When run | Do not use `--attach` |
| `oml test data` (`allow`, `create`, `update`, `check`, `cleanup`) | HTTPS calls to the test-data API of your DEV module, with `OML_TESTDATA_KEY` | `OML_TESTDATA_URL`: `https` only, `http` only for localhost; the host must be one you allowed for this project with `oml test data allow` | When run | Do not allow a host (no allowed host: no call) |
| `oml code` (code mode) | Whatever the connectors in `.oml/codemode.json` do. oml's own connector runs `oml` as a child process on this PC. A connector you add can call a command, an MCP server or an HTTP address you name | The addresses you put in that file | When a program calls it | Leave it out of the config; `oml config set code.use off` makes agents chain commands instead. A gated call (install, publish, references) waits for a person at a terminal |
| `oml mcp` | Nothing. It talks over standard input and output with the agent that started it | Not applicable | Not applicable | Not applicable |
| `oml dashboard` | A web server for the page. It listens on `127.0.0.1` only, never on the network. The page's URL holds a random key and every call must send it; the Host and Origin headers are checked (DNS rebinding) | `127.0.0.1` | While the dashboard runs. `oml menu` runs oml commands locally and sends nothing | Close the dashboard |
| `oml upskill` | Nothing leaves the PC. It reads the session history your coding agents kept for this project, on this machine only, and writes redacted examples under `.upskill/` | Not applicable | Only when asked | `oml config set commands.upskill off`: nothing of that history is read |
| `oml afk`, `memory`, `learn`, `agents`, `hooks`, `map`, `review`, `check` | Nothing. `afk report --open` opens a file in your default app | Not applicable | Not applicable | Not applicable |
| `oml doctor` | One local request that asks whether Service Studio's MCP server answers (an MCP initialize, no session token) | `127.0.0.1` | When run | Do not run it |

Not wired in this release: the platform server and LifeTime commands (`oml server`, `oml lifetime`). They exist in the code, but an internal switch is off in the build, and no option, variable or setting reaches them. `outsystems.odcMcpServer` is only a note for agents: oml itself does not call it.

`oml code` can use a Python the oml tool downloads once from `python.org` (a pinned embeddable package, checked against a hash) only when you run its separate `setup-python` step. oml does not run that step by itself.

## What never leaves your PC

- Your modules, specs, staged files, review files, check results and the application map.
- Project memory (`.oml/memory`), the usage log, the agent session history that `upskill` reads, and the test accounts file.
- Passwords, tokens and keys. They are read from environment variables (or Windows user variables) and are kept out of every output. Memory refuses secrets. The only file oml writes a login to is the test accounts file you fill in yourself, on this PC.
- The text of your prompts and the answers of your agent. oml is not in that path.

What your agent (Claude Code, Copilot and the rest) sends to its own model provider is the agent's business and is outside oml. oml's output goes to the agent that called it, so the agent can pass it on. Use the hooks (`oml hooks install`) and the `commands.*`, `autoApprove.*` and `memory.*` settings to limit what it can ask oml to do.

## Reporting a vulnerability

Please open a private GitHub security advisory on this repository (the Security tab, then "Report a vulnerability"). Do not post it in a public issue. Include the version (`oml --version`), what you did and what you saw.
