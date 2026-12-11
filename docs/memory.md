# Project Memory (`oml memory`)

[Back to User Guide](README.md)

`oml memory` (powered by **OmlMemory**) gives your project a local, persistent memory store so developers and AI agents do not repeat the same mistakes or re-discover the same module quirks.

## What to Store

- **Architecture decisions:** Why a core service is split a certain way.
- **Traps & gotchas:** Known Service Studio or module quirks, naming conventions, or legacy table constraints.
- **Project facts:** Which modules own which entities, or which external APIs are mocked in dev.

## Common Commands

```powershell
# Add a memory entry
oml memory add "Orders_CS owns Order and OrderItem; never add UI screens here" --tag architecture

# Search / recall relevant memories before starting a task
oml memory recall "Orders_CS screens"

# Browse stored memories
oml memory browse --human

# Check memory store health
oml memory doctor

# View known traps
oml memory traps
```

## How It Works Under the Hood

- Uses a write-ahead log (WAL) store with an entity graph and hybrid search index (`OmlMemory`).
- Everything is stored locally on disk — nothing is uploaded or shared outside your workspace unless you commit your project's memory files intentionally.
- Run `oml memory dream` to consolidate and import session notes into structured memory.

## Next Steps

- [Offline Search & Document Parser](search-and-parser.md)
- [Code Mode](code-mode.md)
