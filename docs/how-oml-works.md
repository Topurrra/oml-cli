# How oml Works

[Back to User Guide](README.md)

`oml` works directly on `.oml` module files using the typed Model API from your installed **Service Studio 11**. It never edits raw OML XML by hand, and it never overwrites your source module without a validation check and backup.

## The Core Workflow

Every safe change follows four steps:

1. **Read (`inspect` / `describe` / `find`)** — Inspect what is inside a module without opening Service Studio.
2. **Stage (`apply`)** — Apply a JSON change spec to produce a *staged* `.oml` file. Your original `.oml` file is untouched.
3. **Review (`review` / `check`)** — Compare the original and staged modules in a readable HTML diff or run architecture/quality checks.
4. **Install (`install`)** — Replace the target `.oml` only if the staged file has zero validation errors, while saving a backup copy.

```powershell
# 1. Create a project workspace from an exported module
oml create orders --in C:\Exports\Orders.oml
cd orders

# 2. Read only what the module owns (entities, actions, screens)
oml inspect modules\Orders.oml --own --only entities,actions,screens

# 3. Apply a JSON change spec into a staged copy
oml apply modules\Orders.oml specs\change.json staged\Orders.oml

# 4. Review the diff in your browser
oml review modules\Orders.oml staged\Orders.oml --out review.html

# 5. Install (creates a backup automatically)
oml install staged\Orders.oml modules\Orders.oml
```

## Two Parts of oml

- **Launcher (`oml.exe`):** Handles fast, Service Studio-free commands (`doc`, `memory`, `map`, `browser`, `menu`, `dashboard`, `code`, `mcp` routing). Starts in ~85 ms.
- **Model Engine (`OmlCli.Core`) + Warm Pool:** Loads Service Studio's Model API only when a command reads or changes `.oml` files. `WarmPool` keeps background workers warm so repeated model commands take ~0.1 seconds instead of 2–5 seconds.

## Output Formats

- **Default (JSON):** Compact JSON designed for AI agents and scripts.
- **Human-readable (`--human`):** Clean tables and summaries for terminal reading.
- **Interactive UI:** Run `oml menu` for a guided terminal menu or `oml dashboard` for a local web interface.

## Next Steps

- [Saving Tokens with AI Agents](saving-tokens.md)
- [Dashboard & Interactive Menu](dashboard-and-menu.md)
- [When to Use CLI vs. MCP vs. Code Mode](mcp-vs-cli.md)
