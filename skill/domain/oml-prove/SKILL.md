---
name: oml-prove
description: Load before writing OMLean formal verification contracts, running oml prove, or comparing two versions of an OutSystems 11 Server Action with oml prove diff. Profile choice, exact JSON schemas, portable ID encoding, and traps.
---
# Formal Proofs (OMLean)

Use `oml prove` to mathematically verify OutSystems 11 Server Actions with Lean 4 (zero axioms, kernel-replayed). Save reusable contracts in `.oml/proofs/` so humans and CI can re-run them free without calling an LLM.

## Choose the right profile

| Profile | Format | Flag | Best for |
| --- | --- | --- | --- |
| `guard` | `omlean-guard-contract-1` | `--guard-contract <file>` | Real actions with Aggregates/SQL/ForEach: prove role, auth, Boolean, or `x >= 0` guards block access before external work (`proceed`) |
| `math` | `omlean-math-contract-1` | `--math-contract <file>` | Bounded decimal math (`+`, `-`, `*`, `/ <const>`, `Min`, `Max`, `If`), caps, discounts, tax formulas |
| `nested` | `omlean-nested-contract-1` | `--nested-contract <file>` | Caller action invoking another Server Action whose summary contract is proved in the same run |
| `v1` | `omlean-contract-1` | `--contract <file> --bindings <file>` | First-event sign-partition proof (`negative` / `zero` / `positive`) with separate bindings file |
| `diff` | *(none)* | `oml prove diff <before.oml> <after.oml> <Action>` | Refactor check without writing a contract (`--scale 2 --rounding half-away [--domains <file>]`) |

## Workflow

1. Discover actions: `oml inspect <mod.oml> --only actions --own`
2. Export exact flow, types, and GlobalKeys: `oml export <mod.oml> <Action> --verify`
3. Write the contract JSON in `.oml/proofs/<Name>.contract.json` (plus `<Name>.bindings.json` only for `v1`). Set `selector.module` to the exact `.oml` filename stem (without `.oml`) so `oml dashboard` auto-links the module.
4. Verify: `oml prove <mod.oml> <Action> <profile-flag> <file> [--scale-rounding auto|warn|fail|off] --json`

Check the **OS process exit code**: `0` proved/equivalent, `1` counterexample/changed, `2` unsupported or rounding-fail, `3` inconclusive/timeout, `4` invalid/usage, `5` tool-error.
*(JSON output does not include an `exitCode` field: `guard`/`math`/`nested`/`diff` use top-level `status`, while `v1` nests it at `outcome.status`.)*
Expect ~20–30 s per proof run due to Lean 4 startup and kernel replay; adjust `--timeout` for larger actions.

## Portable ID rule (`guard` and `v1` only)

Map every OutSystems GlobalKey deterministically with `os.` prefix:
- Keep `[A-Za-z0-9_.]` unchanged.
- Replace: `-` → `-d`, `*` → `-s`, `+` → `-p`, `#` → `-h`, `/` → `-f`, `=` → `-e`.
- Any other character: `-x<utf8-hex>`. If the mapped ID exceeds 128 chars: `os.sha256.<sha256-of-raw-key>`.

`math` and `nested` use **human-readable variable/action/exception names** directly (no `os.*` IDs needed).

## Exact schemas

### 1. `omlean-guard-contract-1`
```json
{
  "format": "omlean-guard-contract-1",
  "id": "unique-contract-id",
  "selector": { "module": "ModuleName", "kind": "ServerAction", "action": "ActionName" },
  "moduleId": "os.<mapped-_moduleKey>",
  "actionId": "os.<mapped-_key>",
  "obligations": [
    {
      "id": "must-raise-without-role",
      "assumptions": [{ "atom": { "kind": "roleCheck", "key": "os.<mapped-calls[].key>" }, "value": false }],
      "expect": { "event": "raise", "exceptionId": "os.<mapped-raise-_refKey>" }
    }
  ]
}
```
- Atoms (`atom.kind`):
  - `roleCheck`: `{ "kind": "roleCheck", "key": "os.<mapped-key-ending-.#CheckRole>" }`
  - `authenticated`: `{ "kind": "authenticated" }` (from `GetUserId() <> NullIdentifier()` / `= NullIdentifier()`)
  - `boolInput`: `{ "kind": "boolInput", "varId": "os.<mapped-input-_key>" }`
  - `decCmp`: `{ "kind": "decCmp", "varId": "os.<mapped-input-_key>", "op": ">=" | ">" | "<=" | "<" | "=" | "<>" }` (compared against `0`)
  - `opaquePred`: `{ "kind": "opaquePred", "id": "<exact-text-after-trim-and-outer-paren-strip>" }` (preserves case and inner spaces, e.g. `"AiIsAdmin()"`, `"Trim(Source.Name) = \"\""`)
- Expectations (`expect.event`):
  - `raise`: `{ "event": "raise", "exceptionId": "os.<mapped-raise-_refKey>" }`
  - `call`: `{ "event": "call", "operationId": "os.<mapped-execute-_refKey>" }`
  - `return`: `{ "event": "return" }`
  - `proceed`: `{ "event": "proceed" }` (reaches Aggregate/SQL/ForEach/external work)

### 2. `omlean-math-contract-1`
```json
{
  "format": "omlean-math-contract-1",
  "id": "unique-math-id",
  "selector": { "module": "ModuleName", "kind": "ServerAction", "action": "ActionName" },
  "scale": 2,
  "rounding": "half-away",
  "domains": [{ "var": "Total", "min": "-1000.00", "max": "1000.00" }],
  "obligations": [
    {
      "id": "neg-raises",
      "assumptions": ["Total < 0"],
      "expect": { "event": "raise", "exception": "InvalidOrder" }
    },
    {
      "id": "nonneg-calls",
      "assumptions": ["Total >= 0"],
      "expect": { "event": "call", "target": "CreateOrder", "checks": ["Source.Total >= 0"] }
    }
  ]
}
```
- `rounding`: `"half-away"` (default, matches OutSystems rounding on negatives) or `"floor"`.
- `expect.event`: `raise` (`exception`), `call` (`target`, optional `checks`), or `return` (`checks`, non-empty).
- Expressions: `+`, `-`, `*`, `/ <nonzero-const>`, `Min(a, b)`, `Max(a, b)`, `If(cond, t, f)`, `and`, `or`, `not`, `=`, `<>`, `<`, `<=`, `>`, `>=`. `Boolean` inputs are bounded `[0, 1]`.

### 3. `omlean-nested-contract-1`
Same as `math`, plus:
```json
"callees": [
  {
    "action": "CalleeActionName",
    "domains": [{ "var": "Amount", "min": "0.00", "max": "1000.00" }],
    "requires": [],
    "cases": [
      { "event": "raise", "when": "Amount < 0", "exception": "InvalidAmount" },
      { "event": "return", "when": "Amount >= 0", "ensures": ["Result >= 0"] }
    ]
  }
]
```
`domains` inside a callee is optional; include it when the callee's summary only holds on a bounded input range.

*(For legacy `v1` `omlean-contract-1` + `omlean-bindings-1` pairs, prefer `math` or `guard` for new contracts; `v1` requires a separate bindings file mapping every declaration ID and field.)*

## Must
- Derive contracts from the **intended business rule**, never blindly copy a buggy condition from the graph.
- Keep raw `.oml` modules out of public repos; commit only `.oml/proofs/*.json`.
- Always check the OS process exit code and verdict (`status`, or `outcome.status` for `v1`). Verify counterexamples (`exit 1`) are genuine bugs (or clearly marked regression checks). Note that `math` counterexample witnesses use human names in `witness.inputs` and `os.*` IDs in `witness.actual.target`/`args`.

## Traps
- In `guard`, `calls[].key` must end with `.#CheckRole` to become a `roleCheck`; other zero-arg calls become `opaquePred`.
- In `math`/`nested`, division is supported only by a non-zero numeric constant, not a variable.
- `scale-rounding`: **`auto` (the default) already fails with `exit 2`** when a `Decimal` input (direct or via local variables like `Tmp = Amount; Rec.Amount = Tmp`) passes a strict `> 0` guard and rounds to `0.00` on save. Use `--scale-rounding warn` to report without blocking, `fail` to also block `>= 0`, or `off` to skip.
- `oml prove diff` accepts external call outputs (like `CreateOrder.Id`) via `_targetOutputs` and ignores renamed local records, but signatures (input/output names and types) must match.
- `id` fields must match `[A-Za-z0-9_.-]+` (no spaces or slashes).
